"""Observe and bound shape predicates evaluated by Python during torch.export.

PyTorch 2.10 normally assumes that symbolic sizes are at least two during
specialization, even when the final ExportedProgram exposes VR[1, ...].
A Python branch on size one can therefore disappear without a guard node.
"""

from __future__ import annotations

import sys
from contextlib import contextmanager

import sympy
import torch

from .contract import BridgeError, require


@contextmanager
def observe(dynamic: bool, strict: bool):
    predicates = []
    if not dynamic:
        yield predicates
        return

    # CPython 3.12 local events target only the branch evaluators in the pinned
    # interpreter. There is no monkey-patching of Dynamo or model functions.
    # A worker handles one capture and restores the monitoring slot on exit.
    from torch._dynamo.variables.tensor import SymNodeVariable
    from torch.fx.experimental.symbolic_shapes import guard_bool
    monitor = getattr(sys, "monitoring", None)
    require(monitor is not None, "unsupported_guard")
    tool = next((i for i in (4, 3) if monitor.get_tool(i) is None), None)
    require(tool is not None, "unsupported_guard")
    functions = ((SymNodeVariable.evaluate_expr, guard_bool) if strict else
                 (torch.SymBool.__bool__, torch.SymInt.__bool__, torch.SymFloat.__bool__))
    codes = tuple(getattr(f, "__code__", None) for f in functions)
    require(all(codes), "unsupported_guard")
    overflow = False

    def returned(code, _instruction, value):
        nonlocal overflow
        frame = sys._getframe(1)
        numeric_truth = False
        if strict and code is guard_bool.__code__:
            # Dynamo handles "if n:" via guard_bool(n != 0), separately
            # from an explicit SymBool comparison. Keep n before the result
            # can be specialized by the conventional size-two assumption.
            caller = frame.f_back
            if caller.f_globals.get("__name__") != "torch._dynamo.symbolic_convert":
                return
            receiver = caller.f_locals["value"]
            numeric_truth = True
        elif strict:
            receiver = frame.f_locals["self"]
        else:
            # Only installed library forwards can take this fallback. ATen
            # stride decisions are internal to the exported primitive.
            module = frame.f_back.f_globals.get("__name__", "")
            if not module.startswith(("transformers.", "diffusers.", "engine.")):
                return
            receiver = frame.f_locals["self"]
            numeric_truth = not isinstance(receiver, torch.SymBool)
        if len(predicates) >= 4096:
            overflow = True
            return
        scalar = receiver.sym_num if strict else receiver
        node = scalar.node
        expr = sympy.Ne(node.expr, 0) if numeric_truth else node.expr
        predicates.append((node.shape_env, expr, value))

    monitor.use_tool_id(tool, "InfiniteGPU capture")
    try:
        monitor.register_callback(tool, monitor.events.PY_RETURN, returned)
        for code in codes:
            monitor.set_local_events(tool, code, monitor.events.PY_RETURN)
        yield predicates
        require(not overflow, "limit_exceeded")
    finally:
        for code in codes:
            monitor.set_local_events(tool, code, 0)
        monitor.register_callback(tool, monitor.events.PY_RETURN, None)
        monitor.free_tool_id(tool)


def _proved(expr, ranges: dict, expected) -> bool:
    from torch.utils._sympy.value_ranges import bound_sympy

    if not expr.free_symbols.issubset(ranges):
        return False
    try:
        bound = bound_sympy(expr, ranges)
        return bool(bound.lower == expected and bound.upper == expected)
    except (ValueError, AssertionError, RuntimeError, NotImplementedError, KeyError, TypeError):
        return False


def check(predicates: list, roots: dict, dimensions: dict, split: set[str], operators) -> set[str]:
    """Return axes that need a separate singleton profile, or fail closed."""
    from torch.utils._sympy.value_ranges import ValueRanges

    ranges = {expr: ValueRanges(dimensions[symbol].minimum, dimensions[symbol].maximum)
              for expr, symbol in roots.items()}
    conditions = {(expr, True) for expr in operators.non_unit}
    for env, expr, expected in predicates:
        # Apply the final equality constraints (aliases and affine inputs).
        # Never parse the human-readable guards or pass text to SymPy.
        conditions.add((env.replace(expr), expected))
    for expr, expected in conditions:
        if _proved(expr, ranges, expected):
            continue
        candidates = set()
        for key in expr.free_symbols:
            if key not in ranges or ranges[key].lower != 1:
                continue
            restricted = {**ranges, key: ValueRanges(2, ranges[key].upper)}
            if _proved(expr, restricted, expected):
                candidates.add(roots[key])
        if len(candidates) != 1:
            raise BridgeError("unsupported_guard")
        split.update(candidates)
    require(len(split) <= 1, "unsupported_guard")
    # Validate selection on the exact domain of this branch. A separate
    # singleton branch, when required, is captured and checked independently.
    for key, symbol in roots.items():
        if symbol in split:
            ranges[key] = ValueRanges(2, ranges[key].upper)
    for expr in operators.valid:
        require(expr is sympy.true or _proved(expr, ranges, True), "unsupported_guard")
    return split
