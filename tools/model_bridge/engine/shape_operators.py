"""Prove implicit ATen shape preconditions before choosing ONNX operators."""

from __future__ import annotations

from dataclasses import dataclass, field

import sympy
import torch

from .contract import require

_ATEN = torch.ops.aten
_SQUEEZE = {overload for op in (_ATEN.squeeze, _ATEN.squeeze_copy)
            for overload in (op.default, op.dim, op.dims)}
_SELECT = {_ATEN.select.int, _ATEN.select_copy.int}


def _integer(value):
    if isinstance(value, torch.fx.Node):
        value = value.meta.get("val")
    if type(value) is int:
        return sympy.Integer(value)
    require(isinstance(value, torch.SymInt), "unsupported_guard")
    return value.node.expr


def _shape(node) -> tuple:
    require(isinstance(node, torch.fx.Node), "unsupported_guard")
    tensor = node.meta.get("val")
    require(isinstance(tensor, torch.Tensor), "unsupported_guard")
    return tuple(map(_integer, tensor.shape))


def _dim(value, rank: int) -> int:
    require(type(value) is int and -rank <= value < rank, "unsupported_guard")
    return value % rank


def _arguments(node) -> tuple:
    # These overloads have no defaults. Match their installed schemas even
    # when the caller supplied a dimension or an index by keyword.
    parameters = node.target._schema.arguments
    remaining = [a.name for a in parameters[len(node.args):]]
    require(len(node.args) <= len(parameters) and node.kwargs.keys() == set(remaining), "unsupported_guard")
    return node.args + tuple(node.kwargs[key] for key in remaining)


@dataclass(frozen=True)
class Squeeze:
    node: torch.fx.Node
    axes: tuple[int, ...]

    def apply(self) -> None:
        # The ONNX operator requires every explicit axis to have extent 1.
        # PyTorch ignores all other extents. A copy must still be a copy.
        node = self.node
        copy = node.target._schema.name == "aten::squeeze_copy"
        op = _ATEN.squeeze_copy if copy else _ATEN.squeeze
        value = _arguments(node)[0]
        if self.axes:
            target = op.dim if len(self.axes) == 1 else op.dims
            args = (value, self.axes[0] if len(self.axes) == 1 else self.axes)
        else:
            target = _ATEN.clone.default if copy else _ATEN.alias.default
            args = (value,)
        node.target, node.args, node.kwargs = target, args, {}


@dataclass
class Requirements:
    # A size-one alternative can repair a different squeeze rank only when
    # every final public output agrees. A genuine out-of-range index cannot.
    non_unit: set = field(default_factory=set)
    valid: set = field(default_factory=set)
    edits: list[Squeeze] = field(default_factory=list)
    assertions: int = 0

    def inspect(self, node: torch.fx.Node) -> None:
        if node.target in _SELECT:
            value, dimension, index = _arguments(node)
            shape = _shape(value)
            index, size = _integer(index), shape[_dim(dimension, len(shape))]
            # Both comparisons apply even to an index computed from shape.
            self.valid.update((sympy.Ge(size + index, 0), sympy.Gt(size - index, 0)))
            self.assertions += 2
        elif node.target in _SQUEEZE:
            self._squeeze(node)

    def _squeeze(self, node: torch.fx.Node) -> None:
        args = _arguments(node)
        shape = _shape(args[0])
        if len(args) == 1:
            raw = tuple(range(len(shape)))
        else:
            dim = args[1]
            raw = tuple(dim) if isinstance(dim, (tuple, list)) else (dim,)
        axes = tuple(_dim(i, len(shape) or 1) for i in raw)
        require(len(set(axes)) == len(axes), "unsupported_guard")
        removed = tuple(i for i in axes if shape and shape[i] == 1)
        require(_shape(node) == tuple(n for i, n in enumerate(shape) if i not in removed),
                "unsupported_guard")
        for i in axes:
            if shape and shape[i].free_symbols:
                self.non_unit.add(sympy.Ne(shape[i], 1))
        self.assertions += len(axes)
        if len(args) > 1 and len(axes) != len(removed):
            self.edits.append(Squeeze(node, removed))
