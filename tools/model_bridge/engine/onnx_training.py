"""Differentiate a self-contained inference model using the CPU ORT builder.

Read the protobuf in memory. In particular, never ask ONNX or ORT to resolve
locations carried by a model. Only the trusted, pinned runtime may build
gradient kernels. None of its private operators leave this process.
"""

from __future__ import annotations

import hashlib
from dataclasses import asdict
from pathlib import Path

import onnx
from onnx import AttributeProto as Attr, TensorProto as Tensor, helper

from .contract import (
    BridgeError, Limits, MAX_RANK, MAX_TENSORS, MAX_TRAINABLE, MIB, Request, Training, VALUE_NAME,
    byte_count, read_limited, require,
)
from .onnx_graph import DTYPES, normalize, shape, write_graph
from .onnx_lowering import StandardOps, values
from .ports import check_ports, gradient_outputs, parameter_inputs
from .training_runtime import training_runtime, session_options
from .weights import Weight

FLOATS = (Tensor.FLOAT, Tensor.FLOAT16, Tensor.BFLOAT16, Tensor.DOUBLE)


def _inline_tensor(tensor) -> None:
    require(tensor.data_location == Tensor.DEFAULT and not tensor.external_data
            and not tensor.HasField("segment"), "unsafe_source")
    require(tensor.data_type in DTYPES, "unsupported_graph")
    byte_count(DTYPES[tensor.data_type], list(tensor.dims))


def _checked_model(model):
    # Do not pass an unverified protobuf to shape inference, conversion or ORT.
    graph = model.graph
    require(4 <= model.ir_version <= 10 and not model.functions and not model.training_info
            and not graph.sparse_initializer and not graph.quantization_annotation, "unsupported_graph")
    require(len(model.opset_import) == 1 and model.opset_import[0].domain == ""
            and 11 <= model.opset_import[0].version <= 21, "unsupported_graph")
    require(len(graph.node) <= 100_000 and len(graph.initializer) <= 100_000, "limit_exceeded")
    for tensor in graph.initializer:
        _inline_tensor(tensor)
    for node in graph.node:
        require(not node.domain and not node.overload, "unsafe_source")
        for attr in node.attribute:
            require(attr.type not in (Attr.GRAPH, Attr.GRAPHS, Attr.SPARSE_TENSOR, Attr.SPARSE_TENSORS),
                    "unsupported_graph")
            if attr.HasField("t"):
                _inline_tensor(attr.t)
            for tensor in attr.tensors:
                _inline_tensor(tensor)
    onnx.checker.check_model(model, full_check=True)
    if model.opset_import[0].version < 18:
        model = onnx.version_converter.convert_version(model, 18)
        onnx.checker.check_model(model, full_check=True)
    return onnx.shape_inference.infer_shapes(model, strict_mode=True)


def _port(value, role: str) -> dict:
    kind = value.type.tensor_type.elem_type
    require(kind in DTYPES and VALUE_NAME.fullmatch(value.name), "invalid_signature")
    dimensions = shape(value)
    require(len(dimensions) <= MAX_RANK, "invalid_signature")
    for dimension, raw in zip(dimensions, value.type.tensor_type.shape.dim, strict=True):
        if type(dimension) is str:
            # Give anonymous dimensions an identity that survives graph rewrites.
            raw.dim_param = dimension
    return {"name": value.name, "dtype": DTYPES[kind], "shape": dimensions, "role": role}


def _objective(graph, training: Training) -> None:
    outputs = {value.name: value for value in graph.output}
    objective = training.objective
    if not objective:
        require(training.loss in outputs and outputs[training.loss].type.tensor_type.elem_type in FLOATS
                and shape(outputs[training.loss]) == [], "invalid_training")
        return
    require(objective.output in outputs, "invalid_training")
    prediction = outputs[objective.output]
    dtype = prediction.type.tensor_type.elem_type
    require(dtype in FLOATS, "invalid_training")
    new_values = {training.loss, objective.target}
    require(len(new_values) == 2 and not new_values.intersection(values(graph)), "invalid_training")
    dimensions = _port(prediction, "output")["shape"]
    ops = StandardOps(graph, new_values)
    if objective.kind == "mse":
        target_dtype, target_shape = dtype, dimensions
        diff = ops.emit("Sub", objective.output, objective.target)
        ops.emit("ReduceMean", ops.emit("Mul", diff, diff), out=training.loss, keepdims=0)
    else:
        require(len(dimensions) == 2, "invalid_training")
        target_dtype, target_shape = Tensor.INT64, dimensions[:1]
        ops.nodes.append(helper.make_node("SoftmaxCrossEntropyLoss", [objective.output, objective.target],
                                          [training.loss, ops.fresh()], reduction="mean"))
    graph.input.append(helper.make_tensor_value_info(objective.target, target_dtype, target_shape))
    graph.output.append(helper.make_tensor_value_info(training.loss, dtype, []))
    graph.node.extend(ops.nodes)


def _prepare(graph, training: Training, external: dict[str, Weight] | None = None):
    external = external or {}
    _objective(graph, training)
    # These standard forward operators expose optional intermediates required
    # by the ORT gradient builder. They are internal, never extra user outputs.
    auxiliaries = StandardOps(graph)
    for node in graph.node:
        count = {"LayerNormalization": 3, "SoftmaxCrossEntropyLoss": 2}.get(node.op_type)
        if count:
            while len(node.output) < count:
                node.output.append(auxiliaries.fresh())
            for index in range(1, count):
                if not node.output[index]:
                    node.output[index] = auxiliaries.fresh()
    state = {tensor.name: tensor for tensor in graph.initializer}
    requested = training.parameters
    require(requested and set(requested) <= state.keys(), "invalid_training")
    # Freeze all unselected initializers, including legacy overridable inputs.
    # Keep frozen tensors as ordinary typed inputs throughout differentiation.
    # The untrusted ONNX import path can never opt into external bindings.
    frozen = {port.name: port for port in graph.input if port.name in external}
    require(frozen.keys() == external.keys() and state.keys().isdisjoint(frozen), "invalid_weights")
    for key, weight in external.items():
        port = frozen[key]
        require(key == weight.name and tuple(shape(port)) == weight.shape
                and DTYPES.get(port.type.tensor_type.elem_type) == weight.dtype, "invalid_weights")
    data = {p.name: p for p in graph.input if p.name not in state and p.name not in external}
    require(set(training.inputs) <= data.keys(), "invalid_training")
    require(all(data[n].type.tensor_type.elem_type in FLOATS for n in training.inputs), "invalid_training")
    require(all(state[p].data_type in FLOATS for p in requested), "invalid_training")
    require(not {p + "_grad" for p in (*requested, *training.inputs, training.loss)}.intersection(values(graph)),
            "invalid_training")
    defaults = [state[p] for p in requested]
    descriptors = parameter_inputs((p, {"dtype": DTYPES[state[p].data_type], "shape": list(state[p].dims)})
                                  for p in requested)
    inputs = descriptors + [_port(i, "input") for i in data.values()]
    gradients = gradient_outputs(requested, training.inputs)
    outputs = [_port(p, "loss" if p.name == training.loss else "output") for p in graph.output] + gradients
    check_ports(inputs, outputs, MAX_TENSORS + MAX_TRAINABLE + 1 if external else MAX_TENSORS)
    parameters = [{"name": t.name, "shape": list(t.dims), "dtype": DTYPES[t.data_type],
                   "aliases": [], "requiresGrad": True} for t in defaults]
    digest = hashlib.sha256()
    for tensor in sorted(state.values(), key=lambda t: t.name):
        digest.update(hashlib.sha256(tensor.SerializeToString(deterministic=True)).digest())
    constants = [t for key, t in state.items() if key not in requested]
    del graph.initializer[:]
    graph.initializer.extend(constants)
    del graph.input[:]
    graph.input.extend(helper.make_tensor_value_info(t.name, t.data_type, list(t.dims)) for t in defaults)
    graph.input.extend(data.values())
    graph.input.extend(frozen[key] for key in external)
    return inputs, outputs, defaults, parameters, digest.hexdigest()


def _build(model, training: Training):
    runtime = training_runtime()
    from onnxruntime.capi._pybind_state import GradientGraphBuilder

    model = onnx.shape_inference.infer_shapes(model, strict_mode=True)
    onnx.checker.check_model(model, full_check=True)
    options = session_options(runtime)
    targets = (*training.parameters, *training.inputs)
    builder = GradientGraphBuilder(model.SerializeToString(), {training.loss}, set(targets), training.loss, options)
    builder.build()
    derived = onnx.load_model_from_string(builder.get_model())
    # Builder order is not specified. Never infer gradient identity from it.
    for ports, expected in (
        (derived.graph.input, [p.name for p in model.graph.input]),
        (derived.graph.output, [p.name for p in model.graph.output] + [n + "_grad" for n in targets]),
    ):
        by_name = {v.name: v for v in ports}
        require(by_name.keys() == set(expected) and len(ports) == len(expected), "invalid_training")
        del ports[:]
        ports.extend(by_name[name] for name in expected)
    opset = model.opset_import[0].version
    require(any(not v.domain and v.version == opset for v in derived.opset_import)
            and 4 <= derived.ir_version <= 11, "unsupported_graph")
    del derived.opset_import[:]
    derived.opset_import.add(domain="", version=opset)
    StandardOps(derived.graph, forward=model.graph).lower(derived.graph)
    return derived


def _write(model, training: Training, limits: Limits, result: Path, external: dict[str, Weight]) -> dict:
    model = _checked_model(model)
    inputs, outputs, defaults, parameters, state_sha = _prepare(model.graph, training, external)
    derived = _build(model, training)
    normalize(derived, inputs, outputs, external)
    if external:
        from .frozen_state import localize_casts
        localize_casts(derived.graph, external)
    for port, tensor in zip(inputs[:len(defaults)], defaults, strict=True):
        tensor.name = port["name"]
        derived.graph.initializer.append(tensor)
    for gradient in (item for item in outputs if item["role"] == "gradient"):
        reference = next(item for item in inputs if (
            item.get("parameter") == gradient["parameter"] if "parameter" in gradient
            else item["name"] == gradient["input"]))
        require(gradient["shape"] == reference["shape"] and gradient["dtype"] == reference["dtype"],
                "shape_mismatch")
    return {
        "stateSha256": state_sha,
        "inputs": inputs, "outputs": outputs, "parameters": parameters, "buffers": [], "dimensions": {},
        "capture": {"method": "onnxruntime.GradientGraphBuilder", "constraints": [],
                    "objective": asdict(training.objective) if training.objective else {"loss": training.loss}},
        **write_graph(derived, result, limits, external),
    }


def derive_graph(model, training: Training, limits: Limits, result: Path, *,
                 external: dict[str, Weight] | None = None) -> dict:
    try:
        require(bool(external) == bool(training.frozen), "invalid_training")
        return _write(model, training, limits, result, external or {})
    except (BridgeError, MemoryError, ImportError, PermissionError):
        raise
    except Exception as error:
        raise BridgeError("unsupported_graph") from error


def differentiate(request: Request, limits: Limits, result: Path) -> dict:
    require(request.training and request.source.kind == "onnx", "invalid_training")
    blob = read_limited(request.source.path, min(limits.input_mib, limits.state_mib) * MIB)
    digest = hashlib.sha256(blob).hexdigest()
    try:
        # Loading from bytes never resolves untrusted external locations.
        model = onnx.load_model_from_string(blob)
    except MemoryError:
        raise
    except Exception as error:
        raise BridgeError("unsupported_graph") from error
    del blob
    manifest = derive_graph(model, request.training, limits, result)
    manifest["source"] = {
        "kind": "onnx", "className": "ModelProto", "sha256": digest,
        "stateSha256": manifest.pop("stateSha256"), "revision": request.source.revision,
        "configOnly": False, "headerBytes": 0,
    }
    return manifest
