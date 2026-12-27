"""Preserve a single size-one code path with a standard ONNX If."""

from __future__ import annotations

from dataclasses import replace

from onnx import helper

from .contract import MIB, require
from .onnx_graph import normalize
from .sources import Program

MAX_BRANCH_NODES = 12_000


def specialize(program: Program, symbol: str) -> tuple[Program, dict]:
    """Bind the one axis and every dependent axis without inventing input data."""
    request = program.request
    require(not request.training and not program.pipeline and not program.processor, "unsupported_guard")
    fixed = {symbol: 1}
    fixed.update({key: rule.apply(1) for key, rule in request.relations.items() if rule.base == symbol})
    specs, values, evidence = [], [], None
    for spec, tensor in zip(request.inputs, program.arguments, strict=True):
        shape = list(spec.shape)
        for index, key in enumerate(shape):
            if key == symbol and not evidence:
                evidence = {"input": spec.name, "axis": index, "symbol": symbol}
            if key in fixed:
                shape[index] = fixed[key]
                tensor = tensor.narrow(index, 0, fixed[key])
        specs.append(replace(spec, shape=tuple(shape)))
        values.append(tensor.contiguous())
    require(evidence, "unsupported_guard")
    signature = replace(request, inputs=tuple(specs),
                        dimensions={k: v for k, v in request.dimensions.items() if k not in fixed},
                        relations={k: v for k, v in request.relations.items() if k not in fixed})
    return replace(program, arguments=tuple(values), request=signature), evidence


def check_cost(model) -> None:
    require(len(model.graph.node) <= 65_536 and model.ByteSize() <= 32 * MIB, "limit_exceeded")


def _outputs(inputs, single_inputs, outputs, single_outputs):
    mapping = {}
    for left, right in zip(inputs, single_inputs, strict=True):
        require((left["name"], left["dtype"]) == (right["name"], right["dtype"]), "unsupported_guard")
        for a, b in zip(left["shape"], right["shape"], strict=True):
            require(mapping.setdefault(a, b) == b, "unsupported_guard")
    for left, right in zip(outputs, single_outputs, strict=True):
        expected = [mapping.get(x, x) for x in left["shape"]]
        require(right == {**left, "shape": expected}, "unsupported_guard")


def join(model, single, info: dict, bindings: dict, other_bindings: dict,
         inputs: list, other_inputs: list, outputs: list, other_outputs: list) -> None:
    """Both graphs were normalized against their own typed public signatures.

    Lift equal weights into the common enclosing lexical scope. Normalize once
    more after composition to give all branch-local names unique SSA identities.
    """
    check_cost(single)
    _outputs(inputs, other_inputs, outputs, other_outputs)
    graph, alternate = model.graph, single.graph
    require(model.ir_version == single.ir_version and model.opset_import == single.opset_import
            and [t.name for t in graph.input] == [t.name for t in alternate.input]
            and list(bindings.values()) == list(other_bindings.values())
            and {w.name: w for w in graph.initializer} == {w.name: w for w in alternate.initializer},
            "unsupported_guard")
    require(len(graph.node) + len(alternate.node) + len(outputs) + 6 <= 65_536, "limit_exceeded")
    reserved = {v.name for v in (*graph.input, *graph.initializer, *graph.output)}

    def identifier(suffix):
        name = f"ig_profile_{suffix}"
        while name in reserved:
            name += "_"
        reserved.add(name)
        return name

    shape, axis, size, one, condition = map(identifier, ("shape", "axis", "size", "one", "condition"))
    parent = helper.make_graph([], "shape_dispatch", graph.input, graph.output, initializer=graph.initializer)
    for branch in (graph, alternate):
        del branch.input[:]
        del branch.initializer[:]
    parent.node.extend((
        helper.make_node("Shape", [info["input"]], [shape]),
        helper.make_node("Constant", [], [axis], value_int=info["axis"]),
        helper.make_node("Gather", [shape, axis], [size], axis=0),
        helper.make_node("Constant", [], [one], value_int=1),
        helper.make_node("Equal", [size, one], [condition]),
        helper.make_node("If", [condition], [t.name for t in parent.output],
                         then_branch=alternate, else_branch=graph),
    ))
    model.graph.CopyFrom(parent)
    normalize(model, inputs, outputs, {w.name: w for w in bindings.values()})
