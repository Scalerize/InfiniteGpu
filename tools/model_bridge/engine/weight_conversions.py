"""Trace installed structural weight conversions on meta tensors.

A logical parameter is only a typed port for the captured model. Only its
physical sources can become external ONNX initializers.
"""

from __future__ import annotations

from copy import deepcopy
from dataclasses import dataclass
from typing import Callable

import onnx
import torch

from .contract import BridgeError, require
from .onnx_graph import TYPES, shape
from .weights import Weight


@dataclass(frozen=True)
class Conversion:
    sources: tuple[Weight, ...]
    targets: tuple[str, ...]
    operations: tuple[str, ...]
    program: torch.fx.GraphModule

    def report(self) -> dict:
        return {"sources": [s.name for s in self.sources], "targets": list(self.targets),
                "operations": list(self.operations)}


@dataclass(frozen=True)
class LogicalWeight:
    name: str
    shape: tuple[int, ...]
    dtype: str
    bytes: int
    conversion: Conversion


Binding = Weight | LogicalWeight


def _meta(weight: Weight):
    return torch.empty(weight.shape, device="meta", dtype=getattr(torch, weight.dtype))


def _ordered(rule, collected):
    """Match Transformers' pattern order, including numeric module indices."""
    from transformers.core_model_loading import Chunk, Concatenate, MergeModulelist, Transpose, WeightConverter

    allowed = (Chunk, Concatenate, MergeModulelist, Transpose)
    require(type(rule) is WeightConverter and all(type(op) in allowed for op in rule.operations)
            and rule.quantization_operation is None and rule.distributed_operation is None, "invalid_weights")
    require(len(set(rule.source_patterns)) == len(rule.source_patterns)
            and set(rule.source_patterns) == collected.keys(), "invalid_weights")
    stack = any(type(op) is MergeModulelist for op in rule.operations)
    ordered = []
    count = None
    for pattern in rule.source_patterns:
        items = collected[pattern]
        if stack:
            # The library wildcard also accepts arbitrary text. Only a
            # complete, zero-based ModuleList is safe to stack by position.
            require(pattern.count(".*.") == 1 and (count is None or count == len(items)), "invalid_weights")
            count = len(items)
        else:
            require(len(items) == 1, "invalid_weights")
        for index, (renamed, weight) in enumerate(items):
            # A dot in the library regex can match more than a literal dot.
            # Reject noncanonical paths and wildcards spanning extra modules.
            match = rule.compiled_sources.search(renamed)
            expected = pattern.replace(".*.", f".{index}.") if stack else pattern
            require(match and match.group() == expected, "invalid_weights")
            ordered.append((pattern, weight))
    require(ordered and len({w.dtype for _, w in ordered}) == 1, "invalid_weights")
    return ordered


def trace_conversion(model, key: str, rule, collected, state: dict, scope: str = "") -> dict[str, Binding]:
    """Record the exact installed rule once. No payload or repository code is needed."""
    from torch.fx.experimental.proxy_tensor import make_fx

    ordered = _ordered(rule, collected)
    sources = tuple(w for _, w in ordered)
    args = tuple(map(_meta, sources))
    dtype = sources[0].dtype
    descriptors = {}
    unchanged = False

    def convert(*tensors):
        nonlocal unchanged
        step = deepcopy(rule)
        for (pattern, weight), tensor in zip(ordered, tensors, strict=True):
            step.add_tensor(key, weight.name, pattern, tensor)
        results = step.convert(key, model=model, config=model.config)
        require(key in results and len(results) == len(rule.target_patterns), "invalid_weights")
        for name, result in results.items():
            require(name in state and isinstance(result, torch.Tensor) and result.device.type == "meta"
                    and tuple(result.shape) == tuple(state[name].shape)
                    and result.dtype == args[0].dtype and result.numel() > 0, "invalid_weights")
            descriptors[name] = (tuple(result.shape), result.numel() * result.element_size())
        require(sum(size for _, size in descriptors.values()) == sum(w.bytes for w in sources), "invalid_weights")
        # A check_dims transpose can accept a key already in canonical order.
        # Do not report a conversion that the installed rule skipped.
        unchanged = len(tensors) == len(results) == 1 and results[key] is tensors[0]
        return tuple(results.values())

    try:
        program = make_fx(convert)(*args)
    except BridgeError:
        raise
    except Exception as error:
        raise BridgeError("invalid_weights") from error
    if unchanged:
        return {key: sources[0]}
    require(all(node.op == "output" or (node.op in ("placeholder", "call_function") and node.users)
                for node in program.graph.nodes), "invalid_weights")
    operations = tuple(type(op).__name__ for op in rule.operations)
    conversion = Conversion(sources, tuple(scope + name for name in descriptors), operations, program)
    return {name: LogicalWeight(scope + name, dims, dtype, size, conversion)
            for name, (dims, size) in descriptors.items()}


def _template_key(group: Conversion) -> tuple:
    # A transformer often repeats one projection layout across dozens of
    # layers. Reuse an export only for the same stateless FX code, callable
    # targets, literal arguments, source types and shapes. No values are bound.
    calls = tuple(node.target for node in group.program.graph.nodes if node.op == "call_function")
    return group.program.code, calls, tuple((w.dtype, w.shape) for w in group.sources)


def _check_ports(ports, weights) -> None:
    require(len(ports) == len(weights), "invalid_weights")
    for port, weight in zip(ports, weights, strict=True):
        require(tuple(shape(port)) == weight.shape and port.type.tensor_type.elem_type == TYPES[weight.dtype],
                "invalid_weights")


def _defined(graph) -> set[str]:
    names = {p.name for p in (*graph.input, *graph.initializer)}
    names.update(name for node in graph.node for name in node.output if name)
    return names


def insert_conversions(body: onnx.ModelProto, bindings: dict[str, Binding],
                       lower: Callable) -> tuple[dict[str, Weight], list[dict]]:
    """Replace logical ports with a single portable graph of physical inputs."""
    physical = {k: v for k, v in bindings.items() if isinstance(v, Weight)}
    if len(physical) == len(bindings):
        return physical, []
    logical = {}
    groups = {}
    for port, weight in bindings.items():
        if isinstance(weight, LogicalWeight):
            require(weight.name not in logical, "invalid_weights")
            logical[weight.name] = port
            groups[id(weight.conversion)] = weight.conversion
    conversions = list(groups.values())
    sources = [weight for group in conversions for weight in group.sources]
    targets = [name for group in conversions for name in group.targets]
    require(len(set(targets)) == len(targets) and set(targets) == logical.keys(), "invalid_weights")
    all_sources = [*physical.values(), *sources]
    require(len({w.name for w in all_sources}) == len(all_sources), "invalid_weights")

    graph = body.graph
    reserved = _defined(graph)
    # Keep original graph input order and append the physical inputs in
    # precisely the same order used to restore external_data afterwards.
    internal = set(logical.values())
    inputs = [p for p in graph.input if p.name not in internal]
    require(len(inputs) + len(logical) == len(graph.input), "invalid_weights")
    templates, nodes = {}, []
    for index, group in enumerate(conversions):
        key = _template_key(group)
        if key not in templates:
            with torch.no_grad():
                captured = torch.export.export(group.program, tuple(map(_meta, group.sources)), strict=False)
            prefix = lower(captured)
            require(prefix.opset_import == body.opset_import and prefix.ir_version == body.ir_version,
                    "unsupported_graph")
            templates[key] = prefix
        before = onnx.compose.add_prefix(templates[key], f"__ig_conversion_{index}_").graph
        _check_ports(before.input, group.sources)
        _check_ports(before.output, [bindings[logical[name]] for name in group.targets])
        require(_defined(before).isdisjoint(reserved), "unsupported_graph")
        inputs.extend(before.input)
        graph.initializer.extend(before.initializer)
        physical.update({p.name: w for p, w in zip(before.input, group.sources, strict=True)})
        nodes.extend(before.node)
        for port, name in zip(before.output, group.targets, strict=True):
            nodes.append(onnx.helper.make_node("Identity", [port.name], [logical[name]]))
    del graph.input[:]
    graph.input.extend(inputs)
    original = list(graph.node)
    del graph.node[:]
    graph.node.extend(nodes)
    graph.node.extend(original)
    return physical, [c.report() for c in conversions]
