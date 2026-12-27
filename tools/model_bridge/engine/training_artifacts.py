"""Package an existing joint ONNX graph for the InfiniteGPU ORT training worker.

The loss and derivatives remain the exact outputs of their original producer.
The CPU training package adds resettable gradient buffers and a stateless SGD
optimizer. No second autodiff pass or user-defined operator is involved.
"""

from __future__ import annotations

import hashlib
from pathlib import Path

import onnx
from onnx import TensorProto as T, helper

from .contract import BridgeError, Limits, MIB, hashed, require
from .onnx_lowering import StandardOps, values
from .training_runtime import training_runtime


def _mean_loss(graph, loss: str) -> str:
    producers = {output: node for node in graph.node for output in node.output if output}
    # Torch may reshape an all-axis reduction from [1,...,1] to a scalar.
    # A scalar reshape or identity preserves all elements and the loss value.
    while True:
        node = producers[loss]
        if node.op_type not in ("Identity", "Reshape", "Squeeze"):
            break
        loss = node.input[0]
    attrs = {a.name: helper.get_attribute_value(a) for a in node.attribute}
    require(node.output[0] == loss, "invalid_training")
    if node.op_type == "SoftmaxCrossEntropyLoss":
        require(len(node.input) == 2 and "ignore_index" not in attrs
                and attrs.get("reduction", b"mean") == b"mean", "invalid_training")
        return loss
    require(node.op_type == "ReduceMean" and len(node.input) == 1 and "axes" not in attrs,
            "invalid_training")
    if not attrs.get("keepdims", 1):
        return loss
    # Keep any consumers of the shaped reduction in the derivative graph.
    # Expose an equivalent rank-0 mean directly for TrainingModelGuard.
    ops = StandardOps(graph)
    scalar = ops.emit("ReduceMean", node.input[0], keepdims=0)
    graph.node.extend(ops.nodes)
    return scalar


def _prune(graph, trainable: set[str]) -> None:
    needed = {value.name for value in graph.output}
    kept = []
    for node in reversed(graph.node):
        if any(out in needed for out in node.output):
            kept.append(node)
            needed.update(name for name in node.input if name)
    require(all(v.name in needed for v in graph.input), "invalid_training")
    constants = [v for v in graph.initializer if v.name in needed and v.name not in trainable]
    data_ports = [v for v in graph.input if v.name not in trainable]
    state_ports = [v for v in graph.input if v.name in trainable]
    del graph.node[:]
    graph.node.extend(reversed(kept))
    del graph.initializer[:]
    graph.initializer.extend(constants)
    del graph.input[:]
    graph.input.extend(data_ports + state_ports)
    del graph.value_info[:]


def _prepare(model, manifest: dict):
    graph = model.graph
    require(model.ir_version <= 10 and len(model.opset_import) == 1 and not model.opset_import[0].domain
            and 13 <= model.opset_import[0].version <= 21
            and bool(manifest.get("externalWeights")) == bool(manifest.get("_frozen")),
            "unsupported_graph")
    for node in graph.node:
        require(not node.domain and node.op_type not in ("Loop", "Scan", "Dropout", "BatchNormalization",
                                                        "Multinomial", "Bernoulli")
                and not node.op_type.startswith("Random") and not any(
                    a.type in (onnx.AttributeProto.GRAPH, onnx.AttributeProto.GRAPHS)
                    for a in node.attribute), "unsupported_graph")
    params = [v for v in manifest["inputs"] if v["role"] == "parameter"]
    user_inputs = [v for v in manifest["inputs"] if v["role"] == "input"]
    # A broadcast coefficient can be a scalar. Only the inputs carrying the
    # declared batch axis must be sliced when training on different ranks.
    require(params and any(v["shape"] for v in user_inputs)
            and all(v["dtype"] == "float32" for v in params), "invalid_training")
    (loss,) = (v for v in manifest["outputs"] if v["role"] == "loss")
    require(loss["shape"] == [] and loss["dtype"] in ("float32", "float64"), "invalid_training")
    source = _mean_loss(graph, loss["name"])
    outputs = {v.name: v for v in graph.output}
    weights = {v.name: v for v in graph.initializer}
    gradients = {v["parameter"]: v for v in manifest["outputs"]
                 if v["role"] == "gradient" and "parameter" in v}
    names = values(graph)
    require("lazy_reset_grad" not in names, "invalid_training")
    selected = [helper.make_tensor_value_info(source, outputs[loss["name"]].type.tensor_type.elem_type, [])]
    trainable, mapping = [], []
    for param in params:
        name = param["name"]
        grad = gradients[param["parameter"]]
        key = name + "_grad"
        require(grad["shape"] == param["shape"] and grad["dtype"] == "float32"
                and weights[name].data_type == T.FLOAT and not any(
                    key + suffix in names for suffix in ("", ".accumulation.buffer", ".accumulation.out")),
                "invalid_training")
        trainable.append(weights[name])
        graph.node.append(helper.make_node("Identity", [grad["name"]], [key]))
        selected.append(helper.make_tensor_value_info(key, T.FLOAT, param["shape"]))
        mapping.append({"name": name, "parameter": param["parameter"], "gradient": grad["name"]})
    del graph.output[:]
    graph.output.extend(selected)
    _prune(graph, {value.name for value in trainable})
    return trainable, mapping, user_inputs


def _save(model, path: Path, limits: Limits) -> dict:
    require(model.ByteSize() <= limits.output_mib * MIB and len(model.graph.node) <= 65536
            and len(model.graph.input) <= 65536,
            "limit_exceeded")
    require(all(t.data_location == T.DEFAULT and not t.external_data for t in model.graph.initializer),
            "invalid_training")
    onnx.checker.check_model(model)
    with path.open("xb") as file:
        file.write(model.SerializeToString(deterministic=True))
    return _record(path)


def _record(path: Path) -> dict:
    size = path.stat().st_size
    require(size > 0, "invalid_result")
    return {"file": path.name, "bytes": size, "sha256": hashed(path)}


def _create(result: Path, manifest: dict, limits: Limits) -> dict:
    training_runtime()
    from onnxruntime.training import onnxblock
    from onnxruntime.training.onnxblock._training_graph_utils import build_gradient_accumulation_graph

    model = onnx.load(result / "model.onnx", load_external_data=False)
    params, mapping, inputs = _prepare(model, manifest)
    frozen = manifest.pop("_frozen", None)
    if frozen:
        from .frozen_training import detach
        detach(model, manifest, frozen, params[0].name)
    model.opset_import.add(domain="com.microsoft", version=1)
    build_gradient_accumulation_graph(model, {t.name for t in params})
    training = _save(model, result / "training.onnx", limits)
    # Use Microsoft's own SGD builder. The installed ONNX package can default
    # to an IR newer than ORT 1.19 even for this one-node sequence graph.
    state = (params, [])
    with onnxblock.empty_base(opset_version=model.opset_import[0].version):
        sgd = onnxblock.optim.SGD()
        sgd(state)
        optimizer = sgd.to_model_proto()
    optimizer.ir_version = model.ir_version
    (node,) = optimizer.graph.node
    require(node.domain == "com.microsoft" and node.op_type == "SGDOptimizerV2"
            and len(node.input) == 3 and not node.attribute, "unsupported_graph")
    # ORT 1.19's schema infers [] but its CPU kernel emits [1]. Normalize
    # only the completion signal. Squeeze without axes also accepts a scalar
    # if the kernel later conforms to the schema. Weights remain untouched.
    (completed,) = optimizer.graph.output
    require(len(node.output) == 1 and completed.name == node.output[0]
            and completed.type.tensor_type.elem_type == T.BOOL,
            "unsupported_graph")
    node.output[0] = "ig_internal_step"
    optimizer.graph.node.append(helper.make_node("Squeeze", [node.output[0]], [completed.name]))
    completed.CopyFrom(helper.make_tensor_value_info(completed.name, T.BOOL, []))
    opt = _save(optimizer, result / "optimizer.onnx", limits)
    checkpoint = result / "initial.ckpt"
    onnxblock.save_checkpoint(state, checkpoint)
    pair = bytes.fromhex(training["sha256"]) + bytes.fromhex(opt["sha256"])
    return {
        "kind": "sgd", "training": training, "optimizer": opt, "checkpoint": _record(checkpoint),
        "graphSha256": hashlib.sha256(pair).hexdigest(),
        "parameters": mapping, "inputs": inputs, "loss": model.graph.output[0].name,
        **({"frozen": frozen} if frozen else {}),
    }


def package_sgd(result: Path, manifest: dict, limits: Limits) -> dict:
    try:
        return _create(result, manifest, limits)
    except (BridgeError, MemoryError, ImportError, PermissionError):
        raise
    except Exception as error:
        raise BridgeError("unsupported_graph") from error
