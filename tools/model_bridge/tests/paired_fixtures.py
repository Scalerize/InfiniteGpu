"""Same frozen encoder and trainable head from HF and ONNX, plus ordered SGD."""

from __future__ import annotations

import json
import shutil
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from fixtures import expected, save, transformer_training_fixture
import numpy as np
import onnx
from onnx import TensorProto as T, helper as h, numpy_helper
import torch

from engine.contract import Limits, read_request
from engine.training_runtime import training_runtime
from worker import run


def _arrays(items) -> dict:
    return {f"parameter{i}": value.detach().tolist() for i, value in enumerate(items)}


def reference_steps(path: Path, params: dict, calculate, target, save_expected=False, classification=False):
    selected = tuple(params.values())
    rate = .02
    steps = []
    for step in range(1, 5):
        logits = calculate()
        objective = torch.nn.functional.cross_entropy if classification else torch.nn.functional.mse_loss
        loss = objective(logits, target)
        gradients = torch.autograd.grad(loss, selected)
        if save_expected and step == 1:
            expected(path, {"logits": logits, "loss": loss,
                            **{f"gradient{i}": val for i, val in enumerate(gradients)}})
        before = _arrays(selected)
        with torch.no_grad():
            for parameter, gradient in zip(selected, gradients, strict=True):
                parameter.add_(gradient, alpha=-rate)
        steps.append({"step": step, "loss": loss.item(), "logits": logits.detach().tolist(),
                      "before": before, "gradients": _arrays(gradients), "after": _arrays(selected)})
    save(path / "steps.json", {"learningRate": rate, "batchSize": len(target),
                               "parameters": {f"parameter{i}": key for i, key in enumerate(params)}, "steps": steps})


def _capture(directory: Path, file: str = "request.json", destination: str = "out"):
    request = read_request(directory / file, None, exporting=True)
    out = directory / destination
    out.mkdir()
    run(request, True, False, Limits(), out)
    return json.loads((out / "manifest.json").read_text())


def _request(parameters: list[str]) -> dict:
    return {"version": 1, "source": {"kind": "onnx", "path": "model.onnx"},
            "training": {"artifacts": "sgd", "parameters": parameters,
                         "objective": {"kind": "mse", "output": "logits", "target": "labels"}}}


def pair(workspace: Path):
    from transformers import AutoModelForSequenceClassification

    root = workspace / "paired-transformers"
    transformer_training_fixture(root)
    hf = json.loads((root / "request.json").read_text())
    for item in hf["inputs"]:
        item.pop("file")
    hf["source"].update(task="text-classification", revision="7" * 40)
    save(root / "request.json", hf)
    forward = {k: v for k, v in hf.items() if k != "training"}
    forward.update(inputs=hf["inputs"][:-1], outputs=["logits"])
    save(root / "inference.json", forward)
    _capture(root, "inference.json", "inference")
    names = hf["training"]["parameters"]
    data = {item["name"]: torch.from_numpy(np.load(root / (item["name"] + ".npy"), allow_pickle=False))
            for item in hf["inputs"]}
    labels = data.pop("labels")
    model = AutoModelForSequenceClassification.from_pretrained(
        root / "snapshot", local_files_only=True, use_safetensors=True, attn_implementation="eager").eval()
    reference_steps(root, {name: model.get_parameter(name) for name in names}, lambda: model(**data).logits, labels)
    original = _capture(root)
    other = workspace / "paired-onnx"
    other.mkdir()
    shutil.copyfile(root / "inference/model.onnx", other / "model.onnx")
    for item in [*root.glob("*.npy"), root / "steps.json", root / "expected.json"]:
        shutil.copyfile(item, other / item.name)
    shutil.copytree(root / "expected", other / "expected")
    save(other / "request.json", _request(names))
    derived = _capture(other)
    for key in ("inputs", "outputs"):
        assert derived[key] == original[key], (derived[key], original[key])
    return root, other


def ordered(workspace: Path):
    root = workspace / "sgd-ordered"
    root.mkdir()
    torch.manual_seed(975)
    shape = (3, 5, 4, 6, 7, 8, 2)
    parameters, nodes = {}, []
    previous = "x"
    for i, (n, m) in enumerate(zip(shape, shape[1:])):
        key, bias = f"layer{i}.weight", f"layer{i}.bias"
        parameters[key] = torch.nn.Parameter(torch.randn(n, m) * .32)
        parameters[bias] = torch.nn.Parameter(torch.randn(m) * .25)
        mm, offset = f"product{i}", f"offset{i}"
        current = f"hidden{i}" if i + 2 < len(shape) else "logits"
        nodes.extend([h.make_node("MatMul", [previous, key], [mm]),
                      h.make_node("Add", [mm, bias], [offset]),
                      h.make_node("Tanh", [offset], [current])])
        previous = current
    graph = h.make_graph(nodes, "ordered", [h.make_tensor_value_info("x", T.FLOAT, ["batch", shape[0]])],
                         [h.make_tensor_value_info("logits", T.FLOAT, ["batch", shape[-1]])],
                         initializer=[numpy_helper.from_array(v.detach().numpy(), k) for k, v in parameters.items()])
    onnx.save(h.make_model(graph, ir_version=10, opset_imports=[h.make_opsetid("", 18)]), root / "model.onnx")
    save(root / "request.json", _request(list(parameters)))
    x = torch.randn(4, shape[0])
    labels = torch.randn(4, shape[-1])
    np.save(root / "x.npy", x.numpy(), allow_pickle=False)
    np.save(root / "labels.npy", labels.numpy(), allow_pickle=False)

    def evaluate():
        value = x
        for i in range(len(shape) - 1):
            value = torch.tanh(value @ parameters[f"layer{i}.weight"] + parameters[f"layer{i}.bias"])
        return value

    reference_steps(root, parameters, evaluate, labels, save_expected=True)
    _capture(root)
    return root


def shared(workspace: Path, scalar=False):
    root = workspace / ("sgd-shared-scalar" if scalar else "sgd-shared")
    root.mkdir()
    torch.manual_seed(8714)
    params = {"W": torch.nn.Parameter(torch.randn(4, 2) * .32),
              "b": torch.nn.Parameter(torch.randn(2) * .25)}
    data = {"x": torch.randn(4, 4), "bias": torch.randn(4),
            "gain": torch.tensor(.625), "context": torch.randn(1, 4)}
    nodes = [
        h.make_node("Add", ["x", "bias"], ["biased"]),
        h.make_node("Mul", ["biased", "gain"], ["scaled"]),
        h.make_node("Add", ["scaled", "context"], ["features"]),
        h.make_node("MatMul", ["features", "W"], ["linear"]),
        h.make_node("Add", ["linear", "b"], ["logits"]),
    ]
    inputs = [h.make_tensor_value_info(k, T.FLOAT, ["batch", 4] if k == "x" else list(v.shape))
              for k, v in data.items()]
    outputs = [h.make_tensor_value_info("logits", T.FLOAT, ["batch", 2])]
    request = _request(list(params))
    if scalar:
        nodes.extend([h.make_node("Mul", ["logits", "logits"], ["squared"]),
                      h.make_node("ReduceMean", ["squared"], ["loss"], keepdims=0)])
        outputs.append(h.make_tensor_value_info("loss", T.FLOAT, []))
        request["training"].pop("objective")
        request["training"]["loss"] = "loss"
        target = torch.zeros(4, 2)
    else:
        target = data["labels"] = torch.randn(4, 2)
    graph = h.make_graph(nodes, "broadcast", inputs, outputs,
                         initializer=[numpy_helper.from_array(v.detach().numpy(), k) for k, v in params.items()])
    onnx.save(h.make_model(graph, ir_version=10, opset_imports=[h.make_opsetid("", 18)]), root / "model.onnx")
    save(root / "request.json", request)
    for key, tensor in data.items():
        np.save(root / f"{key}.npy", tensor.numpy(), allow_pickle=False)

    def evaluate():
        features = (data["x"] + data["bias"]) * data["gain"] + data["context"]
        return features @ params["W"] + params["b"]

    reference_steps(root, params, evaluate, target, save_expected=True)
    _capture(root)
    return root


if __name__ == "__main__":
    training_runtime()
    torch.set_num_threads(1)
    target = Path(sys.argv[1]).resolve()
    target.mkdir(exist_ok=True, parents=True)
    print(ordered(target))
    print(shared(target))
    print(shared(target, scalar=True))
    print(pair(target))
