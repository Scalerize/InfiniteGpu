"""Certify a library's unused projections before lowering an inference graph."""

from __future__ import annotations

from .contract import require


def prove_unread(captured, pending: frozenset[str], training: bool) -> dict | None:
    if not pending:
        return None
    require(not training and 0 < len(pending) <= 128, "invalid_weights")
    module = captured.graph_module
    # FX retains inputs, outputs, stateful operators and their full dependency
    # closure. A missing parameter must survive only as an unused placeholder.
    if module.graph.eliminate_dead_code():
        module.graph.lint()
        module.recompile()
    inputs = captured.graph_signature.inputs_to_parameters
    by_name = {}
    for node in module.graph.nodes:
        parameter = inputs.get(node.name)
        if parameter is None:
            continue
        name = parameter.removeprefix("inner.")
        if name in pending:
            require(node.op == "placeholder" and not node.users and name not in by_name, "invalid_weights")
            by_name[name] = node.name
    require(by_name.keys() == pending, "invalid_weights")
    return {"version": 1, "method": "fx-liveness",
            "parameters": [{"name": key, "node": by_name[key]} for key in sorted(by_name)]}
