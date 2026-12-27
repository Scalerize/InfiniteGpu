"""Offline ONNX gradient import tests. Use the inference wheel for evaluation."""

from __future__ import annotations

import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

import numpy as np
import onnx
from onnx import TensorProto as T, helper as h

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from engine.contract import BridgeError, read_request
from engine.onnx_lowering import StandardOps
from engine.onnx_training import _checked_model, _prepare
from interop import compare, session
from onnx_fixtures import B, CASES, W, create, inputs, model, reference, request


class ImportTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()

    def test_external_locations_and_custom_domains_are_never_resolved(self):
        external = model("mse")
        tensor = external.graph.initializer[0]
        tensor.ClearField("raw_data")
        tensor.data_location = T.EXTERNAL
        tensor.external_data.add(key="location", value="../private.bin")
        indirect = model("mse")
        indirect.graph.node.append(h.make_node("Constant", [], ["read"], value=tensor))
        custom = model("mse")
        custom.graph.node[0].domain = "com.microsoft"
        for invalid in (external, indirect, custom):
            with self.assertRaisesRegex(BridgeError, "unsafe_source"):
                _checked_model(onnx.load_model_from_string(invalid.SerializeToString()))

    def test_unsupported_gradient_cannot_escape_builder(self):
        graph = model("mse").graph
        graph.node.append(h.make_node("CustomGradient", ["x"], ["g"], domain="com.microsoft"))
        with self.assertRaisesRegex(BridgeError, "unsupported_graph"):
            StandardOps(graph).lower(graph)

    def test_gradients_require_real_parameters_and_float_scalar_loss(self):
        path = self.root / "request.json"
        value = model("mse")
        onnx.save(value, self.root / "model.onnx")
        for override in ({"parameters": ["missing"]}, {"inputs": ["missing"]},
                         {"loss": "prediction", "parameters": ["W"]}):
            payload = request("mse")
            if "loss" in override:
                del payload["training"]["objective"]
            payload["training"].update(override)
            path.write_text(json.dumps(payload))
            with self.subTest(case=override), self.assertRaisesRegex(BridgeError, "invalid_training"):
                _prepare(model("mse").graph, read_request(path, None, True).training)

    def test_portable_graph_values_dynamic_batch_and_overrides(self):
        # Each capture is one fresh process. In particular the training wheel
        # and inference wheel never share Python's module cache.
        for folder, kind in CASES.items():
            with self.subTest(kind=kind):
                root = self.root / folder
                create(root, kind)
                command = ([str(HERE / "bridge.py"), "export", "request.json", "out"] if kind == "scalar"
                           else [str(HERE / "desktop.py")])
                process = subprocess.run([sys.executable, "-I", "-B", *command], cwd=root,
                                         capture_output=True, check=False, timeout=240)
                self.assertEqual(0, process.returncode, process.stdout)
                self.assertTrue(json.loads(process.stdout)["ok"])
                check_case(root / "out", kind)


def check_case(directory: Path, kind: str) -> dict:
    engine, manifest = session(directory)
    assert manifest["mode"] == "gradients"
    assert manifest["versions"]["onnxruntime-training-cpu"] == "1.19.2"
    assert [item.get("parameter") for item in manifest["inputs"][:2]] == ["W", "b"]
    assert [item.get("parameter") for item in manifest["outputs"][2:4]] == ["W", "b"]
    assert manifest["outputs"][1]["shape"] == [] and manifest["outputs"][1]["role"] == "loss"
    assert manifest["outputs"][4]["input"] == "x"
    assert manifest["inputs"][2]["shape"] == manifest["outputs"][4]["shape"] == ["batch", 3]
    assert manifest["inputs"][0]["shape"] == manifest["outputs"][2]["shape"] == [3, 2]
    assert manifest["inputs"][1]["shape"] == manifest["outputs"][3]["shape"] == [2]
    errors = {}
    for batch in (1, 3, 4, 7):
        feed = inputs(kind, batch)
        for override in ({}, {"parameter0": -W * .25, "parameter1": B * 3}):
            feed.update(override)
            for key, error in compare(engine, feed, reference(kind, feed)).items():
                errors[key] = max(error, errors.get(key, 0.))
    # Compare one gradient to a central difference of a real ORT run.
    loss = "objective" if kind == "scalar" else "loss"
    plus, minus = W.copy(), W.copy()
    step = 1e-3
    plus[0, 0] += step
    minus[0, 0] -= step
    feed = inputs(kind, 3)
    p = engine.run([loss], feed | {"parameter0": plus})[0]
    m = engine.run([loss], feed | {"parameter0": minus})[0]
    gradient = engine.run(["gradient0"], feed)[0][0, 0]
    np.testing.assert_allclose(gradient, (p - m) / (2 * step), atol=1e-4, rtol=2e-3)
    return errors


if __name__ == "__main__":
    unittest.main()
