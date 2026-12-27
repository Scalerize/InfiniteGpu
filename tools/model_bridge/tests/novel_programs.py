"""Generate new, paired architectures offline. Only source built by this test is approved.

A fresh seed selects widths, depth, projection names, residual edges and activation order.
Both variants share every parameter. Independent ONNX construction, approved nn.Module
capture and a PyTorch functional oracle must agree before the .NET partition tests run.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import random
import secrets
import sys
from pathlib import Path

os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["TRANSFORMERS_OFFLINE"] = "1"
os.environ["OMP_NUM_THREADS"] = "1"
os.environ["MKL_NUM_THREADS"] = "1"
BRIDGE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(BRIDGE), str(BRIDGE / "tests")]

import numpy as np
import onnx
from onnx import TensorProto as T, helper as h, numpy_helper
import torch
from safetensors.torch import save

from engine.contract import Limits, read_request
from engine.training_runtime import session_options, training_runtime
from fixtures import save as write_json
from paired_fixtures import reference_steps
from test_sgd import check_update
from worker import run


class Network:
    def __init__(self, seed: int, linear_baseline: bool):
        choice = random.Random(seed)
        self.rng = torch.Generator().manual_seed(seed)
        self.name = f"Model_{choice.getrandbits(52):013x}"
        self.left, self.right, self.width, self.out = (
            choice.randint(3, 10), choice.randint(2, 8), choice.randrange(7, 24, 2), choice.randint(2, 6))
        self.joins = [choice.randint(0, i) for i in range(choice.randint(2, 4))]
        self.activations = [choice.choice(("Tanh", "Relu", "Sigmoid")) for _ in self.joins]
        self.first = ("Identity", "Tanh") if linear_baseline else ("Tanh", "Sigmoid")
        if linear_baseline:
            self.activations = ["Identity"] * len(self.joins)
        sizes = [(self.left, self.width), (self.right, self.width),
                 *[(self.width, self.width)] * len(self.joins), (self.width, self.out)]
        self.state = {f"p{i}_{choice.getrandbits(24):06x}": self.rand(*shape) / shape[0] ** .5
                      for i, shape in enumerate(sizes)}
        if linear_baseline:
            # Keep residual sums well scaled even when no activation bounds the hidden state.
            for value in self.state.values():
                value.mul_(.45)
        self.payload = save(self.state)
        self.feeds = {"x": self.rand(4, self.left), "context": self.rand(4, self.right),
                      "labels": self.rand(4, self.out)}

    def rand(self, *shape):
        return torch.randn(*shape, generator=self.rng)

    def evaluate(self, variant, params, x, context):
        first, second, *hidden, readout = params.values()
        # Use functional linear to keep this oracle separate from the emitted operations.
        project = lambda v, w: torch.nn.functional.linear(v, w.T)
        functions = {"Relu": torch.relu, "Tanh": torch.tanh, "Sigmoid": torch.sigmoid, "Identity": lambda v: v}
        values = [functions[self.first[variant]](project(x, first) + project(context, second))]
        for key, index, function in zip(hidden, self.joins, self.activations, strict=True):
            values.append(functions[function](project(values[-1], key) + values[index]))
        return project(values[-1], readout)

    def module(self, variant: int) -> bytes:
        # All interpolated identifiers are generated hex strings or constants owned by this file.
        init = [f"        self.{key} = nn.Parameter(torch.zeros({tuple(tensor.shape)}))"
                for key, tensor in self.state.items()]
        a, b, *hidden, readout = self.state
        def activation(name):
            return "" if name == "Identity" else "torch." + name.lower()

        body = [f"        z0 = {activation(self.first[variant])}(x @ self.{a} + context @ self.{b})"]
        for i, key in enumerate(hidden):
            op = activation(self.activations[i])
            body.append(f"        z{i+1} = {op}(z{i} @ self.{key} + z{self.joins[i]})")
        lines = ["import torch", "from torch import nn", "", f"class {self.name}(nn.Module):",
                 "    def __init__(self):", "        super().__init__()", *init, "",
                 "    def forward(self, x, context, labels=None):", *body,
                 f"        logits = z{len(hidden)} @ self.{readout}",
                 '        result = {"logits": logits}', "        if labels is not None:",
                 '            result["loss"] = (logits - labels).square().mean()',
                 "        return result", "", "def build():", f"    return {self.name}()", ""]
        return "\n".join(lines).encode()

    def graph(self, variant: int):
        a, b, *layers, output = self.state
        nodes = [h.make_node("MatMul", ["x", a], ["a"]),
                 h.make_node("MatMul", ["context", b], ["b"]),
                 h.make_node("Add", ["a", "b"], ["both"]),
                 h.make_node(self.first[variant], ["both"], ["h0"])]
        for i, key in enumerate(layers):
            nodes.extend((h.make_node("MatMul", [f"h{i}", key], [f"m{i}"]),
                          h.make_node("Add", [f"m{i}", f"h{self.joins[i]}"], [f"s{i}"]),
                          h.make_node(self.activations[i], [f"s{i}"], [f"h{i+1}"])))
        nodes.append(h.make_node("MatMul", [f"h{len(layers)}", output], ["logits"]))
        port = lambda name, n: h.make_tensor_value_info(name, T.FLOAT, ["batch", n])
        graph = h.make_graph(nodes, self.name, [port("x", self.left), port("context", self.right)],
                             [port("logits", self.out)],
                             initializer=[numpy_helper.from_array(v.numpy(), k) for k, v in self.state.items()])
        return h.make_model(graph, ir_version=10, opset_imports=[h.make_opsetid("", 18)])


def capture(path: Path, request: dict, approval: str | None, destination: str):
    source = path / ("request.json" if destination == "out" else "inference.json")
    write_json(source, request)
    config = read_request(source, approval, exporting=True)
    target = path / destination
    target.mkdir()
    run(config, True, False, Limits(), target)
    return json.loads((target / "manifest.json").read_bytes())


def fixture(root: Path, network: Network, variant: int, kind: str) -> dict:
    runtime = training_runtime()
    path = root / f"{kind}-{variant}"
    path.mkdir()
    for key, tensor in network.feeds.items():
        np.save(path / f"{key}.npy", tensor.numpy(), allow_pickle=False)
    parameters = list(network.state)
    train = {"parameters": parameters, "artifacts": "sgd"}
    if kind == "module":
        source = network.module(variant)
        approval = hashlib.sha256(source).hexdigest()
        (path / "model.py").write_bytes(source)
        (path / "state.safetensors").write_bytes(network.payload)
        signature = [{"name": key, "dtype": "float32", "shape": ["batch", tensor.shape[1]],
                      "file": f"{key}.npy"} for key, tensor in network.feeds.items()]
        recipe = {"version": 1, "source": {"kind": "module", "path": "model.py", "weights": "state.safetensors"},
                  "inputs": signature[:2], "outputs": ["logits"], "dimensions": {"batch": {"min": 1, "max": 16}}}
        forward = capture(path, recipe, approval, "inference")
        assert forward["source"]["sha256"] == approval
        model = path / "inference" / "model.onnx"
        train["loss"] = "loss"
        recipe.update(inputs=signature, outputs=["logits", "loss"], training=train)
    else:
        approval = None
        model = path / "model.onnx"
        proto = network.graph(variant)
        onnx.checker.check_model(proto)
        onnx.save(proto, model)
        train["objective"] = {"kind": "mse", "output": "logits", "target": "labels"}
        recipe = {"version": 1, "source": {"kind": "onnx", "path": "model.onnx"}, "training": train}
    manifest = capture(path, recipe, approval, "out")
    assert [item["parameter"] for item in manifest["trainingArtifacts"]["parameters"]] == parameters
    params = {name: torch.nn.Parameter(value.clone()) for name, value in network.state.items()}
    x, context, labels = network.feeds.values()
    reference_steps(path, params, lambda: network.evaluate(variant, params, x, context), labels, save_expected=True)
    update = check_update(path)
    session = runtime.InferenceSession(str(model), sess_options=session_options(runtime),
                                       providers=["CPUExecutionProvider"])
    feeds = {"x": x.numpy(), "context": context.numpy()}
    assert {item.name for item in session.get_inputs()} == set(feeds)
    (logits,) = session.run(None, feeds)
    oracle = np.load(path / "expected" / "logits.npy", allow_pickle=False)
    np.testing.assert_allclose(logits, oracle, atol=1e-6, rtol=1e-5)
    return {"case": path.name, "maxAbs": float(np.max(np.abs(logits - oracle))), "maxUpdate": update,
            "approval": approval, "graph": hashlib.sha256(model.read_bytes()).hexdigest(),
            "bridge": manifest["bridgeSha256"]}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("destination", type=Path)
    parser.add_argument("--seed", type=int)
    parser.add_argument("--linear-baseline", action="store_true",
                        help="Omit every activation in the first program and insert just one tanh in the second.")
    args = parser.parse_args()
    seed = args.seed if args.seed is not None else secrets.randbits(52)
    if not 0 <= seed < 2**53:
        parser.error("seed must be an unsigned integer below 2^53")
    torch.set_num_threads(1)
    root = args.destination.resolve()
    root.mkdir(parents=True)
    network = Network(seed, args.linear_baseline)
    spec = {"seed": seed, "name": network.name, "joins": network.joins, "steps": network.activations,
            "first": network.first, "linearBaseline": args.linear_baseline,
            "weights": hashlib.sha256(network.payload).hexdigest()}
    print(json.dumps(spec), flush=True)
    write_json(root / "network.json", spec)
    reports = []
    for variant in (0, 1):
        for kind in ("onnx", "module"):
            report = fixture(root, network, variant, kind)
            reports.append(report)
            print(json.dumps(report), flush=True)
    a, b = [np.load(root / f"module-{v}" / "expected" / "logits.npy", allow_pickle=False) for v in (0, 1)]
    assert np.max(np.abs(a - b)) > 1e-5, "This seed did not distinguish the programs"
    assert len({r["bridge"] for r in reports}) == 1
    write_json(root / "verified.json", {**spec, "reports": reports, "separation": float(np.max(np.abs(a - b)))})


if __name__ == "__main__":
    main()
