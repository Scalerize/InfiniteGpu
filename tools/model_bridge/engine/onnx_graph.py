"""Shared ONNX port naming, shape checks and serialization for both capture paths."""

from __future__ import annotations

import re
from collections import Counter
from pathlib import Path

import onnx
from onnx import TensorProto, helper

from .contract import BridgeError, Limits, MIB, hashed, require
from .weights import Weight

DTYPES = {
    TensorProto.FLOAT: "float32", TensorProto.FLOAT16: "float16", TensorProto.BFLOAT16: "bfloat16",
    TensorProto.DOUBLE: "float64", TensorProto.INT8: "int8", TensorProto.INT16: "int16",
    TensorProto.INT32: "int32", TensorProto.INT64: "int64", TensorProto.UINT8: "uint8",
    TensorProto.UINT16: "uint16", TensorProto.UINT32: "uint32", TensorProto.UINT64: "uint64",
    TensorProto.BOOL: "bool", TensorProto.FLOAT8E4M3FN: "float8_e4m3fn", TensorProto.FLOAT8E5M2: "float8_e5m2",
}
TYPES = {v: k for k, v in DTYPES.items()}


def shape(port) -> list:
    tensor = port.type.tensor_type
    require(tensor.HasField("shape"), "unsupported_graph")
    return [d.dim_value if d.HasField("dim_value") else d.dim_param or f"{port.name}_dim{i}"
            for i, d in enumerate(tensor.shape.dim)]


def _symbols(graph, inputs: list[dict], external: dict[str, Weight]) -> dict[str, str]:
    ports = [p for p in graph.input if p.name not in external]
    require(len(ports) == len(inputs), "invalid_signature")
    result = {}
    for value, expected in zip(ports, inputs, strict=True):
        actual_shape = shape(value)
        require(len(actual_shape) == len(expected["shape"])
                and DTYPES.get(value.type.tensor_type.elem_type) == expected["dtype"], "shape_mismatch")
        for actual, dimension in zip(actual_shape, expected["shape"], strict=True):
            if type(dimension) is int:
                require(actual == dimension, "shape_mismatch")
            else:
                require(type(actual) is str and result.setdefault(actual, dimension) == dimension,
                        "shape_mismatch")
    return result


def _clean(value) -> None:
    if hasattr(value, "metadata_props"):
        del value.metadata_props[:]
    if hasattr(value, "doc_string"):
        value.doc_string = ""


def normalize(model, inputs: list[dict], outputs: list[dict], external: dict[str, Weight],
              state_names: dict[str, str] | None = None) -> None:
    graph = model.graph
    require(len(graph.output) == len(outputs), "invalid_signature")
    symbols = _symbols(graph, inputs, external)
    required = {item["name"] for item in inputs + outputs}
    require(not required.intersection(w.name for w in external.values()), "invalid_weights")
    required.update(w.name for w in external.values())
    reserved = {w.name for w in graph.initializer}
    counter = 0

    def fresh() -> str:
        nonlocal counter
        while True:
            counter += 1
            candidate = f"igv_{counter}"
            if candidate not in required:
                return candidate

    def rewrite(g, ambient: dict[str, str], top: bool) -> None:
        _clean(g)
        require(not g.sparse_initializer and not g.quantization_annotation, "unsupported_graph")
        names = ambient.copy()
        requested = iter(inputs)
        for port in g.input:
            if top:
                key = external[port.name].name if port.name in external else next(requested)["name"]
            else:
                key = fresh()
            names[port.name] = key
        for weight in g.initializer:
            _clean(weight)
            key = weight.name
            require(weight.data_location == TensorProto.DEFAULT and not weight.external_data, "unsupported_graph")
            # A PyTorch Ports wrapper adds a synthetic 'inner.' prefix. Keep
            # the author's name when there is no conflicting ONNX symbol.
            if top and state_names and key in state_names:
                plain = state_names[key]
                if plain not in required and plain not in reserved:
                    key = plain
            # Preserve the connection from a named parameter to its ONNX initializer.
            if key in required or key.startswith("igv_") or not top:
                key = fresh()
            names[weight.name] = key
            weight.name = key
        for index, node in enumerate(g.node):
            require(node.domain in ("", "ai.onnx"), "unsupported_graph")
            _clean(node)
            node.domain = ""
            node.name = f"operator_{index}"
            for i, key in enumerate(node.input):
                if key:
                    require(key in names, "unsupported_graph")
                    node.input[i] = names[key]
            for attribute in node.attribute:
                _clean(attribute)
                if attribute.type == onnx.AttributeProto.GRAPH:
                    rewrite(attribute.g, names, False)
                elif attribute.type == onnx.AttributeProto.GRAPHS:
                    for nested in attribute.graphs:
                        rewrite(nested, names, False)
            for i, key in enumerate(node.output):
                if key:
                    names[key] = node.output[i] = fresh()
        for value in (*g.input, *g.output, *g.value_info):
            _clean(value)
            require(value.name in names, "unsupported_graph")
            value.name = names[value.name]
            for dim in value.type.tensor_type.shape.dim:
                if dim.HasField("dim_param"):
                    # Preserve declared names for derived axes such as 2*s0+1.
                    expression = dim.dim_param
                    dim.dim_param = symbols.get(expression) or re.sub(
                        r"\b[A-Za-z_]\w*\b", lambda m: symbols.get(m[0], m[0]), expression)
        if top:
            for index, (port, record) in enumerate(zip(g.output, outputs, strict=True)):
                # Distinct output ports are valid even if they return the same
                # input or the very same tensor. Preserve this identity exactly.
                if port.name != record["name"]:
                    g.node.append(helper.make_node("Identity", [port.name], [record["name"]], name=f"output_{index}"))
                    port.name = record["name"]
                dtype = DTYPES.get(port.type.tensor_type.elem_type)
                require(dtype is not None, "unsupported_graph")
                record.update(dtype=dtype, shape=shape(port))
                if record["role"] == "loss":
                    require(record["shape"] == [], "invalid_training")

    _clean(model)
    rewrite(graph, {}, True)


def _external(graph, bindings: dict[str, Weight]) -> list[dict]:
    records = []
    for weight in bindings.values():
        tensor = graph.initializer.add(
            name=weight.name, data_type=TYPES[weight.dtype], dims=weight.shape, data_location=TensorProto.EXTERNAL,
        )
        for key, value in (("location", weight.file), ("offset", weight.offset), ("length", weight.bytes)):
            tensor.external_data.add(key=key, value=str(value))
        records.append(weight.value())
    if records:
        keep = len(graph.input) - len(records)
        require([item.name for item in graph.input[keep:]] == [v["name"] for v in records], "invalid_weights")
        del graph.input[keep:]
    return records


def write_graph(model, result: Path, limits: Limits, bindings: dict[str, Weight]) -> dict:
    try:
        # No external payload (or fake memory backing it) is needed here.
        onnx.checker.check_model(model, full_check=True)
    except Exception as error:
        raise BridgeError("unsupported_graph") from error
    external = _external(model.graph, bindings)
    require(model.ByteSize() <= limits.output_mib * MIB, "limit_exceeded")
    path = result / "model.onnx"
    with path.open("xb") as file:
        file.write(model.SerializeToString(deterministic=True))
    operators = Counter(n.op_type for n in model.graph.node)
    return {
        "graph": {
            "file": path.name, "sha256": hashed(path), "bytes": path.stat().st_size,
            "opset": model.opset_import[0].version, "irVersion": model.ir_version, "operators": dict(sorted(operators.items())),
        },
        "externalWeights": external,
    }
