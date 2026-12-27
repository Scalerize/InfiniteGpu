"""Prove the public input domain from typed export objects, never guard strings."""

from __future__ import annotations

from dataclasses import asdict, dataclass

import sympy
import torch

from . import branch_guards, shape_operators
from .contract import Request, require


@dataclass(frozen=True)
class Check:
    assertions: int
    singleton: str | None = None
    edits: tuple[shape_operators.Squeeze, ...] = ()

    def apply(self) -> None:
        # Record the observed program first. Only the ONNX translation sees
        # this normalization of ATen's permissive axis semantics.
        modules = set()
        for edit in self.edits:
            edit.apply()
            modules.add(edit.node.graph.owning_module)
        for module in modules:
            module.recompile()


def _check(condition) -> None:
    require(bool(condition), "unsupported_guard")


def _expression(value):
    if isinstance(value, (tuple, list)):
        return tuple(_expression(item) for item in value)
    if isinstance(value, (torch.SymInt, torch.SymBool)):
        return value.node.expr
    return value


def _variables(captured, request: Request, ports: list[dict]) -> tuple[dict, set[str]]:
    inputs = [p.arg.name for p in captured.graph_signature.input_specs if p.kind.name == "USER_INPUT"]
    placeholders = {node.name: node.meta.get("val") for node in captured.graph.nodes if node.op == "placeholder"}
    _check(len(inputs) == len(ports))
    variables = {}
    for port, key in zip(ports, inputs, strict=True):
        tensor = placeholders[key]
        _check(isinstance(tensor, torch.Tensor) and len(port["shape"]) == tensor.ndim)
        for actual, declared in zip(tensor.shape, port["shape"], strict=True):
            physical = _expression(actual)
            if type(declared) is int:
                _check(physical == declared)
                continue
            _check(isinstance(physical, sympy.Expr) and variables.setdefault(declared, physical) == physical)
    # A validated affine relation may share a root. An accidental equality
    # introduced while tracing two independent example axes may not.
    roots, split = {}, set()
    for symbol, expr in variables.items():
        relation = request.relations.get(symbol)
        if relation is None:
            _check(isinstance(expr, sympy.Symbol) and expr not in roots)
            roots[expr] = symbol
        else:
            _check(relation.base in variables and relation.apply(variables[relation.base]) == expr)
        domain = request.dimensions[symbol]
        bounds = captured.range_constraints.get(expr)
        _check(bounds is not None and bounds.upper >= domain.maximum)
        if bounds.lower > domain.minimum:
            root = relation.base if relation else symbol
            _check(request.dimensions[root].minimum == 1
                   and bounds.lower <= (relation.apply(2) if relation else 2))
            split.add(root)
    _check(variables.keys() == request.dimensions.keys())
    return roots, split


def _metadata(node) -> None:
    # ONNXScript omits this check. Evaluate each supplied field using the same
    # typed fake tensor metadata that the exported operator consumes.
    schema = node.target._schema
    values = {spec.name: value for spec, value in zip(schema.arguments, node.args)}
    values.update(node.kwargs)
    tensor = values.pop(schema.arguments[0].name).meta.get("val")
    _check(isinstance(tensor, torch.Tensor))
    for key, expected in values.items():
        if expected is None:
            continue
        _check(key in ("size", "stride", "dtype", "device", "layout"))
        actual = getattr(tensor, key)
        if key in ("size", "stride"):
            actual = actual()
        _check(_expression(actual) == _expression(expected))


def checked_assertions(captured, operators: shape_operators.Requirements | None = None) -> int:
    count = 0
    for module in captured.graph_module.modules():
        if not isinstance(module, torch.fx.GraphModule):
            continue
        for node in module.graph.nodes:
            if node.op != "call_function":
                continue
            if node.target == torch.ops.aten._assert_tensor_metadata.default:
                _metadata(node)
                count += 1
            else:
                name = getattr(getattr(node.target, "_schema", None), "name", None)
                name = name or getattr(node.target, "__name__", "")
                _check("assert" not in name and "constrain_range" not in name)
                if operators is not None:
                    operators.inspect(node)
    require(count <= 100_000, "limit_exceeded")
    return count


def verify(captured, request: Request, inputs: list[dict], predicates: list) -> Check:
    roots, split = _variables(captured, request, inputs) if request.dimensions else ({}, set())
    operators = shape_operators.Requirements()
    count = checked_assertions(captured, operators) + len(predicates) + operators.assertions
    require(count <= 100_000, "limit_exceeded")
    split = branch_guards.check(predicates, roots, request.dimensions, split, operators)
    return Check(count, next(iter(split), None), tuple(operators.edits))


def evidence(request: Request, inputs: list[dict], count: int, singleton: dict | None) -> dict:
    # Called after generation removes its private decoder inputs and before
    # supervised training adds the objective's synthetic target.
    axes = [{"input": port["name"], "axis": index, "symbol": symbol, **request.dimensions[symbol].value()}
            for port in inputs if port["role"] == "input"
            for index, symbol in enumerate(port["shape"]) if type(symbol) is str]
    if not axes:
        return {}
    require(len(axes) <= 2048, "limit_exceeded")
    witness = {"version": 1, "axes": axes, "checkedAssertions": count}
    if request.relations:
        witness["relations"] = {key: asdict(value) for key, value in request.relations.items()}
    if singleton:
        witness["singleton"] = singleton
    require(count <= 100_000, "limit_exceeded")
    return {"guards": witness}
