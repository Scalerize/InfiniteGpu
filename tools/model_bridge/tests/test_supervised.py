"""Head selection and multi-step parity in the dedicated training runtime."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from supervised_fixtures import create
import numpy as np
import onnx
from onnx import helper
import torch

from engine.contract import BridgeError, Limits, read_request
from engine.supervised import _last_projection
from engine.training_runtime import session_options, training_runtime
from paired_fixtures import ordered, pair
from test_sgd import check_update
from worker import run


def check_steps(root: Path):
    runtime = training_runtime()
    from onnxruntime.training.api import CheckpointState, Module, Optimizer

    out = root / "out"
    reference = json.loads((root / "steps.json").read_text())
    state = CheckpointState.load_checkpoint(out / "initial.ckpt")
    module = Module(out / "training.onnx", state, session_options=session_options(runtime))
    optimizer = Optimizer(out / "optimizer.onnx", module)
    optimizer.set_learning_rate(reference["learningRate"])
    inputs = [np.load(root / f"{key}.npy", allow_pickle=False) for key in module.input_names()]
    for record in reference["steps"]:
        flat = module.get_contiguous_parameters(trainable_only=True).numpy()
        expected = np.concatenate([state.parameters[name].data.reshape(-1) for name in reference["parameters"]])
        np.testing.assert_array_equal(flat, expected)
        module.lazy_reset_grad()
        loss = module(*inputs)
        np.testing.assert_allclose(loss, record["loss"], atol=1e-6, rtol=1e-5)
        for key in reference["parameters"]:
            np.testing.assert_allclose(state.parameters[key].grad, record["gradients"][key], atol=1e-6, rtol=1e-5)
        optimizer.step()
        for key in reference["parameters"]:
            np.testing.assert_allclose(state.parameters[key].data, record["after"][key], atol=1e-6, rtol=1e-5)


class SupervisedTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        training_runtime()
        torch.set_num_threads(1)

    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name).resolve()

    def test_numeric_order_survives_more_than_ten_trainable_tensors(self):
        root = ordered(self.root)
        check_update(root)
        check_steps(root)

    def test_identical_head_from_two_distinct_derivative_producers(self):
        a, b = pair(self.root)
        self.assertEqual((a / "inference/model.onnx").read_bytes(), (b / "model.onnx").read_bytes())
        for root in (a, b):
            check_update(root)
            check_steps(root)

    def test_automatic_head_target_type_and_four_updates(self):
        for modality in ("text", "vision", "audio"):
            with self.subTest(modality=modality):
                root = self.root / modality
                create(root, modality)
                out = root / "out"
                out.mkdir()
                run(read_request(root / "request.json", None, True), True, False, Limits(), out)
                manifest = json.loads((out / "manifest.json").read_text())
                head = manifest["capture"]["head"]
                self.assertEqual("automatic", head["selection"])
                self.assertEqual(head["width"], 2 if modality == "text" else 3)
                self.assertEqual(head["parameters"], ["classifier.weight", "classifier.bias"])
                self.assertEqual(head["parameters"], [p["name"] for p in manifest["parameters"] if p["requiresGrad"]])
                labels = manifest["trainingArtifacts"]["inputs"][-1]
                self.assertEqual(labels["dtype"], "float32" if modality == "text" else "int64")
                self.assertEqual(labels["shape"], ["batch", 2] if modality == "text" else ["batch"])
                check_update(root)
                check_steps(root)

    def test_only_the_proven_terminal_projection_is_selected(self):
        w = helper.make_tensor("some.w", onnx.TensorProto.FLOAT, [1, 2], [.1, -.2])
        b = helper.make_tensor("some.b", onnx.TensorProto.FLOAT, [2], [0., 0.])
        graph = helper.make_graph([
            helper.make_node("MatMul", ["features", "some.w"], ["v"]),
            helper.make_node("Add", ["some.b", "v"], ["sum"]),
            helper.make_node("Identity", ["sum"], ["chosen"]),
            helper.make_node("Softmax", ["sum"], ["probabilities"]),
        ], "proof", [], [], [w, b])
        keys = {"some.w", "some.b", "classifier.weight"}
        self.assertEqual(_last_projection(graph, "chosen", keys), ("some.w", "some.b"))
        with self.assertRaisesRegex(BridgeError, "head_selection_required"):
            _last_projection(graph, "probabilities", keys)
        with self.assertRaisesRegex(BridgeError, "head_selection_required"):
            _last_projection(graph, "chosen", keys - {"some.w"})


if __name__ == "__main__":
    unittest.main()
