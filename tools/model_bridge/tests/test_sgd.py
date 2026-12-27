"""Run in a dedicated Python interpreter with the CPU training sidecar."""

from __future__ import annotations

import hashlib
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path

os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["TRANSFORMERS_OFFLINE"] = "1"
os.environ["OMP_NUM_THREADS"] = "1"
os.environ["MKL_NUM_THREADS"] = "1"
HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import numpy as np
import onnx

from bridge import validate
from engine.contract import BridgeError, Limits, read_request
from engine.training_runtime import session_options, training_runtime
from onnx_fixtures import CASES, create
from worker import run


def step(root: Path, start: int, end: int) -> tuple[dict, dict, float]:
    runtime = training_runtime()
    from onnxruntime.training.api import CheckpointState, Module, Optimizer

    out = root / "out"
    artifact = json.loads((out / "manifest.json").read_text())["trainingArtifacts"]
    state = CheckpointState.load_checkpoint(out / "initial.ckpt")
    module = Module(out / "training.onnx", state, session_options=session_options(runtime))
    optimizer = Optimizer(out / "optimizer.onnx", module)
    assert module.input_names() == [v["name"] for v in artifact["inputs"]]
    assert module.output_names() == [artifact["loss"]]
    args = []
    for port in artifact["inputs"]:
        data = np.load(root / (port["name"] + ".npy"), allow_pickle=False)
        batched = port["shape"] and port["shape"][0] in ("batch", "B", "N")
        args.append(data[start:end] if batched else data)
    initial = {p["name"]: state.parameters[p["name"]].data.copy() for p in artifact["parameters"]}
    module.lazy_reset_grad()
    loss = module(*args)
    assert loss.shape == ()
    optimizer.set_learning_rate(.02)
    optimizer.step()
    actual = {name: state.parameters[name].data.copy() for name in initial}
    return initial, actual, float(loss)


def check_update(root: Path) -> float:
    out = root / "out"
    validate(out, True, Limits(), artifacts=True)
    metadata = json.loads((out / "manifest.json").read_text())
    artifact = metadata["trainingArtifacts"]
    optimizer = onnx.load(out / "optimizer.onnx")
    sgd, completion_op = optimizer.graph.node
    assert (sgd.domain, sgd.op_type, len(sgd.input), len(sgd.attribute)) == ("com.microsoft", "SGDOptimizerV2", 3, 0)
    assert (completion_op.domain, completion_op.op_type, len(completion_op.attribute)) == ("", "Squeeze", 0)
    assert list(sgd.output) == list(completion_op.input) == ["ig_internal_step"]
    assert list(completion_op.output) == [optimizer.graph.output[0].name] and len(optimizer.graph.output) == 1
    assert not optimizer.graph.initializer and not optimizer.graph.sparse_initializer
    completion = optimizer.graph.output[0].type.tensor_type
    assert completion.elem_type == onnx.TensorProto.BOOL and completion.HasField("shape")
    assert len(completion.shape.dim) == 0
    training = onnx.load(out / "training.onnx")
    assert len([n for n in training.graph.node if n.op_type == "InPlaceAccumulatorV2"]) == len(artifact["parameters"])
    (producer,) = (n for n in training.graph.node if n.output[0] == training.graph.output[0].name)
    assert producer.op_type in ("ReduceMean", "SoftmaxCrossEntropyLoss")
    expected = json.loads((root / "expected.json").read_text())
    before, after, loss = step(root, 0, 4)
    objective = next(v["name"] for v in metadata["outputs"] if v["role"] == "loss")
    np.testing.assert_allclose(loss, expected[objective]["values"], atol=1e-6, rtol=1e-5)
    _, left, left_loss = step(root, 0, 1)
    _, right, right_loss = step(root, 1, 4)
    np.testing.assert_allclose(loss, (left_loss + 3 * right_loss) / 4, atol=1e-6, rtol=1e-5)
    errors = []
    for item in artifact["parameters"]:
        name = item["name"]
        gradient = np.asarray(expected[item["gradient"]]["values"])
        target = before[name] - .02 * gradient
        np.testing.assert_allclose(after[name], target, atol=1e-6, rtol=1e-5)
        np.testing.assert_allclose(after[name], (left[name] + 3 * right[name]) / 4, atol=1e-6, rtol=1e-5)
        errors.append(np.max(np.abs(after[name] - target)))
    return float(max(errors))


class TrainingTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        training_runtime()

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()

    def capture(self, root: Path):
        file = root / "request.json"
        payload = json.loads(file.read_text())
        payload["training"]["artifacts"] = "sgd"
        file.write_text(json.dumps(payload))
        code = root / "model.py"
        digest = hashlib.sha256(code.read_bytes()).hexdigest() if code.exists() else None
        request = read_request(file, digest, exporting=True)
        result = root / "out"
        result.mkdir()
        run(request, True, False, Limits(), result)
        check_update(root)

    def test_inference_to_sgd(self):
        for folder, kind in CASES.items():
            with self.subTest(case=kind):
                root = self.root / folder
                create(root, kind)
                self.capture(root)

    def test_sgd_preserves_broadcast_scalars_and_vectors_across_unequal_shards(self):
        from paired_fixtures import shared

        for scalar in (False, True):
            with self.subTest(scalar=scalar):
                root = shared(self.root, scalar)
                self.assertLess(check_update(root), 1e-6)

    def test_pytorch_and_transformers_to_sgd(self):
        from fixtures import gradient_fixture, transformer_training_fixture
        for fixture in (gradient_fixture, transformer_training_fixture):
            with self.subTest(fixture=fixture.__name__):
                root = self.root / fixture.__name__
                fixture(root)
                self.capture(root)

    def test_sum_is_not_mean_and_does_not_get_sgd_artifacts(self):
        root = self.root / "sum"
        create(root, "scalar")
        model = onnx.load(root / "model.onnx")
        model.graph.node[-1].op_type = "ReduceSum"
        onnx.save(model, root / "model.onnx")
        with self.assertRaisesRegex(BridgeError, "invalid_training"):
            self.capture(root)
        self.assertFalse((root / "out" / "training.onnx").exists())


if __name__ == "__main__":
    unittest.main()
