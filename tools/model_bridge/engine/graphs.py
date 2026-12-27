"""FX graph evidence and dynamic execution without trace specialization."""

from __future__ import annotations

import operator
import re
from typing import Any

import torch

from .contract import require
from .derivatives import Differentiation
from .sources import Program
from .tensors import metadata


def _target(node) -> str:
    if node.op == "call_method" and isinstance(node.target, str):
        return "method." + node.target
    if node.op != "call_function":
        return node.op
    if isinstance(node.target, torch._ops.OpOverload):
        return str(node.target)
    if node.target is operator.getitem:
        return "operator.getitem"
    return getattr(node.target, "__name__", "opaque")


def _spec(value: Any):
    if isinstance(value, torch.Tensor):
        return metadata(value)
    if isinstance(value, (tuple, list)):
        return [_spec(item) for item in value]
    if isinstance(value, torch.SymInt):
        return {"symbol": str(value)}
    return None


def describe(module: torch.fx.GraphModule) -> list[dict]:
    nodes = []
    for node in module.graph.nodes:
        key = _target(node)
        require(len(nodes) < 100_000, "limit_exceeded")
        nodes.append({
            "id": node.name,
            "kind": node.op,
            "op": key if re.fullmatch(r"[a-zA-Z0-9._:]{1,256}", key) else "opaque",
            "inputs": [value.name for value in node.all_input_nodes],
            "type": _spec(node.meta.get("val", node.meta.get("example_value"))),
        })
    return nodes


def execute(program: Program, training: Differentiation | None, segments: bool) -> tuple[tuple, list[dict]]:
    observed = []

    def record(module: torch.fx.GraphModule, _inputs):
        require(len(observed) < 128, "limit_exceeded")
        observed.append({"nodes": describe(module), "reuse": "this-invocation-only"})
        # The Python control path and Dynamo's guards remain authoritative. No
        # segment alone is an export of the complete original program.
        return module.forward

    invoke = torch.compile(program.module, backend=record, fullgraph=False, dynamic=True) if segments else program.module
    with torch.set_grad_enabled(training is not None):
        values = invoke(*program.arguments)
        if training:
            values += training.evaluate(program.arguments, values)
    return values, observed
