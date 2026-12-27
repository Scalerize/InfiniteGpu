"""Bind flat, typed ports to Python containers without accepting constructors or expressions."""

from __future__ import annotations

from dataclasses import dataclass

from .contract import NAME, MAX_DIM, Dimension, fields, number, require

MAX_NODES = 256
MAX_DEPTH = 8


@dataclass(frozen=True)
class Relation:
    base: str
    scale: int
    offset: int

    def apply(self, n):
        value = n if self.scale == 1 else n * self.scale
        return value + self.offset if self.offset else value


def relations(payload: dict, dimensions: dict[str, Dimension], declared: dict) -> dict[str, Relation]:
    require(type(payload) is dict and payload and payload.keys() < dimensions.keys(), "invalid_signature")
    result = {}
    for key, raw in payload.items():
        fields(raw, "base scale offset", "base scale offset")
        base = raw["base"]
        require(type(base) is str and base in dimensions and base not in payload, "invalid_signature")
        scale = number(raw["scale"], 1, 65536)
        offset = number(raw["offset"], -MAX_DIM, MAX_DIM)
        rule = Relation(base, scale, offset)
        origin, derived = dimensions[base], dimensions[key]
        example = rule.apply(origin.example)
        require(derived.minimum == rule.apply(origin.minimum)
                and derived.maximum == rule.apply(origin.maximum)
                and ("example" not in declared[key] or derived.example == example), "invalid_signature")
        dimensions[key] = Dimension(derived.minimum, derived.maximum, example)
        result[key] = rule
    return result


def bind_relations(rules: dict[str, Relation], dimensions: dict[str, Dimension], actual: dict[str, int]) -> None:
    """Bind the base first, even if a different leaf provided the only concrete example."""
    for key, rule in rules.items():
        if key in actual:
            size, remainder = divmod(actual[key] - rule.offset, rule.scale)
            base = dimensions[rule.base]
            require(not remainder and base.minimum <= size <= base.maximum
                    and actual.setdefault(rule.base, size) == size, "shape_mismatch")
    for key, rule in rules.items():
        if rule.base in actual:
            actual[key] = rule.apply(actual[rule.base])


def _mapping(value):
    require(type(value) is dict and value and all(type(k) is str and NAME.fullmatch(k) for k in value),
            "invalid_signature")
    return value


def tree(payload, inputs, constants, positional) -> dict | list:
    """A bounded plain tree consumes each input exactly once."""
    free = {item.name for item in inputs}
    remaining = MAX_NODES

    def visit(value, depth, cache=False):
        nonlocal remaining
        remaining -= 1
        require(remaining >= 0 and depth <= MAX_DEPTH, "limit_exceeded")
        if type(value) is str:
            require(value in free, "invalid_signature")
            free.remove(value)
            return
        require(type(value) is dict and len(value) == 1, "invalid_signature")
        if cache and "cache" in value:
            from .cache_contract import leaves
            children = leaves(value["cache"])
        elif "dict" in value:
            children = _mapping(value["dict"]).values()
        else:
            require("list" in value or "tuple" in value, "invalid_signature")
            children = value.get("list", value.get("tuple"))
            require(type(children) is list and children, "invalid_signature")
        for child in children:
            visit(child, depth + 1)

    if positional:
        require(type(payload) is list and payload, "invalid_signature")
        for value in payload:
            visit(value, 1)
    else:
        require(_mapping(payload).keys().isdisjoint(constants), "invalid_signature")
        for key, value in payload.items():
            visit(value, 1, cache=key == "past_key_values")
    require(not free, "invalid_signature")
    return payload


def _build(node, values):
    if isinstance(node, str):
        return values[node]
    if "dict" in node:
        return {key: _build(item, values) for key, item in node["dict"].items()}
    if "list" in node:
        return [_build(item, values) for item in node["list"]]
    if "cache" in node:
        return tuple((values[k], values[v]) for k, v in node["cache"]["layers"])
    return tuple(_build(item, values) for item in node["tuple"])


def arguments(program, values):
    if isinstance(program, list):
        return tuple(_build(item, values) for item in program), {}
    return (), {key: _build(item, values) for key, item in program.items()}
