"""Resolve data-only LoRA layouts against the selected local base.

An absent PEFT config does not determine the scale, the base or the order of
fused projection rows. Those decisions are explicit and part of the digest.
"""

from __future__ import annotations

import math
import struct
from dataclasses import dataclass

import torch
from torch import nn

from .contract import KEY, require, unique
from .weights import AdapterState, Weight

# Both factors of a projection must follow the same naming convention.
_DIALECTS = (
    (".lora_A.weight", ".lora_B.weight"),
    (".lora.down.weight", ".lora.up.weight"),
    (".lora_down.weight", ".lora_up.weight"),
)
_SCALARS = {"float16": "<e", "bfloat16": "<f", "float32": "<f", "float64": "<d"}
_MAX_TARGETS = 8192


def key(value: str) -> str:
    require(type(value) is str and KEY.fullmatch(value) and all(value.split(".")), "invalid_adapter")
    return value


def positive(value, integer=False):
    valid = type(value) is int if integer else type(value) in (float, int)
    require(valid and 0 < value <= (2**31 - 1 if integer else 3.4e38), "invalid_adapter")
    return value


@dataclass(frozen=True)
class Rows:
    shape: tuple[int, ...]
    transpose: tuple[int, ...]
    chunks: tuple[int, ...]
    start: int
    count: int

    def apply(self, matrix: torch.Tensor) -> torch.Tensor:
        if self.shape:
            n, rank = matrix.shape
            matrix = matrix.reshape(*self.shape, rank).permute(*self.transpose, len(self.shape)).reshape(n, rank)
        if self.chunks:
            parts = matrix.chunk(len(self.chunks), dim=0)
            matrix = torch.cat([parts[i] for i in self.chunks], dim=0)
        return matrix.narrow(0, self.start, self.count)

    def value(self) -> dict:
        return {"reshape": list(self.shape), "transpose": list(self.transpose),
                "chunks": list(self.chunks), "start": self.start, "count": self.count}


class ProjectedLinear(nn.Module):
    """Keep one physical B matrix and project its rows inside the exported graph."""

    def __init__(self, source: nn.Linear, rows: Rows):
        super().__init__()
        self.source = source
        self.rows = rows

    def forward(self, inputs: torch.Tensor) -> torch.Tensor:
        return nn.functional.linear(inputs, self.rows.apply(self.source.weight))


@dataclass(frozen=True)
class Pair:
    module: str
    a: Weight
    b: Weight
    rank: int
    alpha: float
    rows: Rows | None = None


def _scalar(state: AdapterState, tensor: Weight, value) -> float:
    # The host reads only these small verified ranges. With a complete local
    # adapter check the actual scalar as well, before binding any parameters.
    value = positive(value)
    require(tensor.dtype in _SCALARS and tensor.shape in ((), (1,)), "invalid_adapter")
    rounded = torch.tensor(float(value), dtype=getattr(torch, tensor.dtype), device="cpu").item()
    require(rounded == value, "invalid_adapter")
    if not state.source.external:
        with (state.source.path / tensor.file).open("rb") as stream:
            stream.seek(tensor.offset)
            raw = stream.read(tensor.bytes)
        require(len(raw) == tensor.bytes, "invalid_adapter")
        if tensor.dtype == "bfloat16":
            raw = b"\0\0" + raw
        require(struct.unpack(_SCALARS[tensor.dtype], raw)[0] == value, "invalid_adapter")
    return value


def _permutation(raw, length: int) -> tuple[int, ...]:
    require(type(raw) is list and len(raw) == length and all(type(i) is int for i in raw)
            and sorted(raw) == list(range(length)), "invalid_adapter")
    return tuple(raw)


def _destinations(spec: dict, b: Weight, modules: dict[str, nn.Module]) -> list[tuple[str, Rows | None]]:
    targets = spec.get("targets")
    require(type(targets) is list and 1 <= len(targets) <= 64
            and all(key(name) in modules for name in targets), "invalid_adapter")
    if len(targets) == 1 and not (spec.keys() & {"reshape", "transpose", "chunks"}):
        return [(targets[0], None)]
    require(len(b.shape) == 2, "invalid_adapter")
    height = b.shape[0]
    shape = order = chunks = ()
    if "reshape" in spec or "transpose" in spec:
        axes = spec.get("reshape")
        require(type(axes) is list and 1 <= len(axes) <= 8 and
                all(type(s) is int and 0 < s <= height for s in axes) and math.prod(axes) == height,
                "invalid_adapter")
        shape = tuple(axes)
        order = _permutation(spec.get("transpose"), len(shape))
    if "chunks" in spec:
        raw = spec["chunks"]
        require(type(raw) is list and 1 <= len(raw) <= 64 and height % len(raw) == 0, "invalid_adapter")
        chunks = _permutation(raw, len(raw))
    result = []
    offset = 0
    for target in targets:
        layer = modules[target]
        require(isinstance(layer, nn.Linear) and layer.out_features > 0, "invalid_adapter")
        result.append((target, Rows(shape, order, chunks, offset, layer.out_features)))
        offset += layer.out_features
    require(offset == height, "invalid_adapter")
    return result


def _parts(state: AdapterState, prefix: str) -> dict[str, dict[str, Weight]]:
    items = {}
    styles = {}
    for name, value in state.weights.items():
        require(name.startswith(prefix), "invalid_adapter")
        raw = name[len(prefix):]
        if raw.endswith(".alpha"):
            path, side = key(raw[:-6]), "alpha"
        else:
            match = next(((kind, raw[:-len(suffix)], "AB"[i])
                          for kind, style in enumerate(_DIALECTS)
                          for i, suffix in enumerate(style) if raw.endswith(suffix)), None)
            require(match is not None, "invalid_adapter")
            kind, path, side = match
            require(styles.setdefault(key(path), kind) == kind, "invalid_adapter")
        pair = items.setdefault(path, {})
        require(side not in pair, "invalid_adapter")
        pair[side] = value
    require(0 < len(items) <= _MAX_TARGETS and all(v.keys() >= {"A", "B"} for v in items.values()),
            "invalid_adapter")
    return items


def raw_pairs(state: AdapterState, modules: dict[str, nn.Module]) -> list[Pair]:
    config = state.config
    require(config.keys() <= {"version", "format", "prefix", "scaling", "alpha", "scalars", "projections"}
            and type(config.get("version")) is int and config["version"] == 1
            and config.get("format") == "lora", "invalid_adapter")
    prefix = config.get("prefix")
    require(type(prefix) is str and (not prefix or prefix.endswith(".") and key(prefix[:-1])), "invalid_adapter")
    parts = _parts(state, prefix)
    projections = config.get("projections", [])
    require(type(projections) is list and len(projections) <= len(parts), "invalid_adapter")
    plans = {}
    for spec in projections:
        require(type(spec) is dict and spec.keys() <= {"source", "targets", "reshape", "transpose", "chunks"},
                "invalid_adapter")
        path = key(spec.get("source"))
        require(path in parts and path not in plans, "invalid_adapter")
        plans[path] = spec

    mode = config.get("scaling")
    scalars = config.get("scalars", {})
    require(mode in ("baked", "alphaOverRank") and type(scalars) is dict and
            scalars.keys() == {pair["alpha"].name for pair in parts.values() if "alpha" in pair}, "invalid_adapter")
    require(("scalars" in config) == bool(scalars), "invalid_adapter")
    if mode == "baked":
        require(not scalars and "alpha" not in config, "invalid_adapter")
    else:
        require(("alpha" in config) == (len(scalars) < len(parts)), "invalid_adapter")
        if "alpha" in config:
            positive(config["alpha"])

    result = []
    for path, pair in parts.items():
        a, b = pair["A"], pair["B"]
        require(len(a.shape) >= 2 and len(b.shape) >= 2, "invalid_adapter")
        rank = positive(a.shape[0], integer=True)
        if "alpha" in pair:
            tensor = pair["alpha"]
            alpha = _scalar(state, tensor, scalars[tensor.name])
        else:
            alpha = rank if mode == "baked" else config["alpha"]
        destinations = _destinations(plans.get(path, {"targets": [path]}), b, modules)
        require(len(result) + len(destinations) <= _MAX_TARGETS, "invalid_adapter")
        result.extend(Pair(name, a, b, rank, alpha, rows) for name, rows in destinations)
    unique([item.module for item in result], "invalid_adapter")
    return sorted(result, key=lambda item: item.module)
