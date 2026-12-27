"""One bounded retry of an official ATen translation that rejected this overload."""

from __future__ import annotations

import functools
import inspect
import operator
import traceback
from pathlib import Path

import torch

from . import export_guards
from .contract import require

MAX_SOURCE_NODES = 12_000
_SHAPE_OPS = frozenset((operator.getitem, operator.add, operator.sub, operator.mul, operator.floordiv,
                        operator.mod, operator.neg, operator.eq, operator.ne, operator.lt, operator.le,
                        operator.gt, operator.ge))


def _failed_operator(error):
    """Use only the typed node in the pinned translator, never exception text."""
    from torch.onnx._internal.exporter import _core, _errors, _registration

    selected = None
    for _ in range(8):
        if error is None:
            return selected
        if type(error) not in (_errors.ConversionError, _errors.DispatchError, _errors.GraphConstructionError,
                              NotImplementedError, AssertionError, ValueError, TypeError):
            return None
        for frame, _line in traceback.walk_tb(error.__traceback__):
            if frame.f_code is not _core._translate_fx_graph.__code__:
                continue
            node, registry = frame.f_locals.get("node"), frame.f_locals.get("registry")
            if type(node) is not torch.fx.Node or type(registry) is not _registration.ONNXRegistry:
                return None
            op = node.target
            if (not isinstance(op, torch._ops.OpOverload) or not op._schema.name.startswith("aten::")
                    or selected is not None and op is not selected):
                return None
            entries = registry.get_decomps(op)
            if not entries or any(item.is_custom for item in entries):
                return None
            selected = op
        error = error.__cause__
    return None


def _safe_graph(captured) -> bool:
    if captured.graph_signature.buffers_to_mutate or captured.graph_signature.user_inputs_to_mutate:
        return False
    for node in captured.graph.nodes:
        if node.op in ("placeholder", "output"):
            continue
        if node.op != "call_function":
            return False
        op = node.target
        if op in _SHAPE_OPS:
            continue
        if (not isinstance(op, torch._ops.OpOverload) or not op._schema.name.startswith("aten::")
                or op._schema.is_mutable or node.is_impure()
                or any("nondeterministic" in str(tag) for tag in op.tags)):
            return False
    return True


def _recipe(op):
    if op._schema.is_mutable or any(a.alias_info for a in (*op._schema.arguments, *op._schema.returns)):
        return None
    try:
        # CustomDecompTable implements __getitem__, not the built-in dict.get.
        recipe = torch.export.default_decompositions()[op]
    except KeyError:
        return None
    function = recipe
    if isinstance(function, functools.partial):
        if function.args or function.keywords != {"kernel": op}:
            return None
        function = function.func
    if not inspect.isfunction(function) or not function.__module__.startswith("torch."):
        return None
    package = Path(torch.__file__).resolve().parent
    if not Path(function.__code__.co_filename).resolve().is_relative_to(package):
        return None
    return recipe


def _signature(captured):
    values = {node.name: node.meta.get("val") for node in captured.graph.nodes}
    graph = captured.graph_signature

    def port(record):
        value = values.get(record.arg.name)
        require(isinstance(value, torch.Tensor), "unsupported_graph")
        axes = tuple(d.node.expr if isinstance(d, torch.SymInt) else d for d in value.shape)
        return record.kind, record.target, value.dtype, value.device, axes

    return ([(item.arg.name, item.persistent, port(item)) for item in graph.input_specs],
            [port(item) for item in graph.output_specs])


def _same_tensors(original: dict, candidate: dict) -> bool:
    return original.keys() == candidate.keys() and all(value is candidate[key] for key, value in original.items())


def retry(captured, failure, request, inputs):
    """The failed translator must correspond to an actual original FX overload."""
    count = len(captured.graph.nodes)
    if not 0 < count <= MAX_SOURCE_NODES:
        return None
    operation = _failed_operator(failure)
    if operation is None or not any(n.target is operation for n in captured.graph.nodes) or not _safe_graph(captured):
        return None
    recipe = _recipe(operation)
    if recipe is None:
        return None

    signature = _signature(captured)
    from torch.fx.experimental import _config
    with _config.patch(backed_size_oblivious=True):
        candidate = captured.run_decompositions({operation: recipe})
    lowered = len(candidate.graph.nodes)
    require(0 < lowered <= min(100_000, 8 * count + 64), "limit_exceeded")
    if (any(n.target is operation for n in candidate.graph.nodes) or not _safe_graph(candidate)
            or signature != _signature(candidate) or captured.range_constraints != candidate.range_constraints
            or not _same_tensors(captured.state_dict, candidate.state_dict)
            or not _same_tensors(captured.constants, candidate.constants)):
        return None
    check = export_guards.verify(candidate, request, inputs, [])
    require(check.singleton is None, "unsupported_guard")
    check.apply()
    return candidate, {
        "version": 1, "method": "torch-export", "sourceNodes": count, "loweredNodes": lowered,
        "operators": [str(operation)],
    }, check.assertions
