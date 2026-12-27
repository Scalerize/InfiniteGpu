"""One public tensor contract for Python and ONNX differentiation."""

from __future__ import annotations

from collections.abc import Iterable

from .contract import MAX_TENSORS, require, unique


def parameter_inputs(parameters: Iterable[tuple[str, dict]]) -> list[dict]:
    return [{"name": f"parameter{i}", "role": "parameter", "parameter": key,
             "default": True, **metadata} for i, (key, metadata) in enumerate(parameters)]


def gradient_outputs(parameters: Iterable[str], inputs: Iterable[str]) -> list[dict]:
    return ([{"name": f"gradient{i}", "role": "gradient", "parameter": key}
             for i, key in enumerate(parameters)] +
            [{"name": f"inputGradient{i}", "role": "gradient", "input": key}
             for i, key in enumerate(inputs)])


def check_ports(inputs: list[dict], outputs: list[dict], maximum: int = MAX_TENSORS) -> None:
    unique([item["name"] for item in inputs + outputs])
    require(len(inputs) <= maximum and len(outputs) <= maximum, "limit_exceeded")
