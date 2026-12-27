"""Tiny inference-to-training fixtures with independent NumPy derivatives."""

from __future__ import annotations

import json
import sys
from pathlib import Path

import numpy as np
import onnx
from onnx import TensorProto as T, helper as h, numpy_helper

W = np.array([[1., -.3], [-2., .7], [.5, .1]], dtype=np.float32)
B = np.array([.15, -.5], dtype=np.float32)
X = np.array([[.2, 1., -1.], [-1., .5, 2.], [1., 0., 0.], [0., .5, -2.]], dtype=np.float32)
TARGET = np.array([[.7, .1], [-.2, .5], [.9, -.8], [-.8, .2]], dtype=np.float32)
LABELS = np.array([0, 0, 1, 0], dtype=np.int64)
CASES = {"onnx-gradients": "mse", "onnx-classification": "crossEntropy", "onnx-scalar": "scalar"}


def model(kind: str) -> onnx.ModelProto:
    x = h.make_tensor_value_info("x", T.FLOAT, ["batch", 3])
    output = "logits" if kind == "crossEntropy" else "prediction"
    nodes = [h.make_node("MatMul", ["x", "W"], ["product"]),
             h.make_node("Add", ["product", "b"], ["affine"]),
             h.make_node("Identity" if kind == "crossEntropy" else "Tanh", ["affine"], [output])]
    outputs = [h.make_tensor_value_info(output, T.FLOAT, ["batch", 2])]
    if kind == "scalar":
        nodes.append(h.make_node("ReduceMean", [output], ["objective"], keepdims=0))
        outputs.append(h.make_tensor_value_info("objective", T.FLOAT, []))
    graph = h.make_graph(nodes, "tiny", [x], outputs,
                         initializer=[numpy_helper.from_array(W, "W"), numpy_helper.from_array(B, "b")])
    return h.make_model(graph, ir_version=10, opset_imports=[h.make_opsetid("", 18)])


def request(kind: str) -> dict:
    training = {"parameters": ["W", "b"], "inputs": ["x"]}
    if kind == "scalar":
        training["loss"] = "objective"
    elif kind == "crossEntropy":
        training["objective"] = {"kind": kind, "output": "logits", "target": "labels"}
    else:
        training["objective"] = {"kind": "mse", "output": "prediction", "target": "target"}
    return {"version": 1, "source": {"kind": "onnx", "path": "model.onnx"}, "training": training}


def inputs(kind: str, rows: int = 4) -> dict:
    idx = np.arange(rows) % X.shape[0]
    feed = {"x": X[idx]}
    if kind == "crossEntropy":
        feed["labels"] = LABELS[idx]
    elif kind == "mse":
        feed["target"] = TARGET[idx]
    return feed


def reference(kind: str, feed: dict) -> dict:
    weight, bias = feed.get("parameter0", W), feed.get("parameter1", B)
    affine = feed["x"] @ weight + bias
    if kind == "crossEntropy":
        exp = np.exp(affine - np.max(affine, axis=-1, keepdims=True))
        probabilities = exp / np.sum(exp, axis=-1, keepdims=True)
        classes = np.eye(2, dtype=affine.dtype)[feed["labels"]]
        result = {"logits": affine, "loss": -np.sum(np.log(probabilities) * classes) / np.float32(len(affine))}
        d_affine = (probabilities - classes) / len(affine)
    else:
        result = {"prediction": np.tanh(affine)}
        prediction = result["prediction"]
        if kind == "scalar":
            result["objective"] = prediction.mean()
            derivative = np.ones_like(prediction) / prediction.size
        else:
            error = prediction - feed["target"]
            result["loss"] = np.mean(error * error)
            derivative = 2 * error / prediction.size
        d_affine = derivative * (1 - prediction ** 2)
    result["gradient0"] = feed["x"].T @ d_affine
    result["gradient1"] = d_affine.sum(axis=0)
    result["inputGradient0"] = d_affine @ weight.T
    return result


def create(directory: Path, kind: str) -> None:
    directory.mkdir()
    onnx.save(model(kind), directory / "model.onnx")
    (directory / "request.json").write_text(json.dumps(request(kind), indent=2), encoding="utf-8")
    feed = inputs(kind)
    for name, value in feed.items():
        np.save(directory / f"{name}.npy", value, allow_pickle=False)
    (directory / "expected").mkdir()
    expected = {}
    for name, value in reference(kind, feed).items():
        np.save(directory / "expected" / f"{name}.npy", value, allow_pickle=False)
        expected[name] = {"shape": list(value.shape), "dtype": value.dtype.name, "values": value.tolist()}
    (directory / "expected.json").write_text(json.dumps(expected, indent=2), encoding="utf-8")


if __name__ == "__main__":
    root = Path(sys.argv[1]).resolve()
    root.mkdir(exist_ok=True, parents=True)
    for folder, case in CASES.items():
        create(root / folder, case)
