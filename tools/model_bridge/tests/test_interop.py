"""Tiny numerical regressions for novel PyTorch code and HF SafeTensors."""

from __future__ import annotations

import hashlib
import json
import logging
import os
import shutil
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
import torch

from bridge import validate
from engine.contract import BridgeError, Limits, read_request
from engine.tensors import read_inputs
from fixtures import gradient_fixture, save, transformer_fixture
from interop import compare, session
from multimodal import create, examples, reference, routed
from worker import run


def capture(path: Path, destination: str, exporting=True, segments=False):
    code = path / "model.py"
    digest = hashlib.sha256(code.read_bytes()).hexdigest() if code.exists() else None
    request = read_request(path / "request.json", digest, exporting)
    result = path / destination
    result.mkdir()
    run(request, exporting, segments, Limits(), result)
    validate(result, exporting, Limits())
    return json.loads((result / "manifest.json").read_text())


def eager_values(root: Path, destination: str, metadata: dict) -> dict:
    return {entry["name"]: np.load(root / destination / entry["file"], allow_pickle=False)
            for entry in metadata["outputs"]}


def compare_eager(root: Path, destination: str, metadata: dict) -> None:
    for key, actual in eager_values(root, destination, metadata).items():
        np.testing.assert_allclose(actual, np.load(root / "expected" / f"{key}.npy"), atol=1e-6, rtol=1e-5)


class InteropTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        torch.set_num_threads(1)

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()

    def test_equal_checkpoint_different_programs_and_varying_batches(self):
        outputs, digests = [], []
        for active in (True, False):
            root = self.root / ("renamed" if active else "unrelated")
            create(root, activated=active)
            meta = capture(root, "out")
            engine, _ = session(root / "out")
            self.assertEqual(["gain"], [x["parameter"] for x in meta["inputs"] if x.get("default")])
            self.assertEqual(active, "Tanh" in meta["graph"]["operators"])
            self.assertEqual({"batch": {"min": 1, "max": 16}}, meta["dimensions"])
            for batch in (1, 3, 7):
                data = examples(batch)
                for replacement in (None, torch.tensor([.15, -.7])):
                    feed = {k: v.numpy() for k, v in data.items()}
                    if replacement is not None:
                        feed["parameter0"] = replacement.numpy()
                    expected = reference(data, activated=active, override=replacement)
                    compare(engine, feed, {k: v.detach().numpy() for k, v in expected.items()})
            outputs.append(engine.run(["prediction"], feed)[0])
            digests.append((meta["source"]["stateSha256"], meta["source"]["sha256"],
                            meta["graph"]["sha256"], (root / "state.safetensors").read_bytes()))
        self.assertEqual(digests[0][0], digests[1][0])
        self.assertEqual(digests[0][3], digests[1][3])
        self.assertNotEqual(digests[0][1], digests[1][1])
        self.assertNotEqual(digests[0][2], digests[1][2])
        self.assertFalse(np.allclose(*outputs))

    def test_all_modality_gradients_including_convolutions_and_embeddings(self):
        root = self.root / "all"
        create(root)
        file = root / "request.json"
        request = json.loads(file.read_text())
        request["training"] = {"loss": "loss", "inputs": ["wave", "pixels", "frames", "features"]}
        save(file, request)
        meta = capture(root, "eager", exporting=False)
        actual = eager_values(root, "eager", meta)
        expected = reference(examples(4), all_gradients=True)
        self.assertEqual(list(expected), list(actual))
        for key in actual:
            np.testing.assert_allclose(actual[key], expected[key].detach().numpy(), atol=1e-6, rtol=1e-5)
        self.assertEqual(10, sum(p["role"] == "gradient" for p in meta["outputs"]))

    def test_data_dependent_routing_cannot_specialize_away_the_other_branch(self):
        observed = []
        for positive in (True, False):
            root = self.root / ("positive" if positive else "negative")
            routed(root, positive)
            previous = logging.root.manager.disable
            try:
                logging.disable(logging.CRITICAL)
                with self.assertRaisesRegex(BridgeError, "dynamic_required"):
                    capture(root, "strict")
            finally:
                logging.disable(previous)
            self.assertFalse((root / "strict" / "model.onnx").exists())
            for mode in ("eager", "segments"):
                meta = capture(root, mode, exporting=False, segments=mode == "segments")
                compare_eager(root, mode, meta)
                self.assertEqual(["tied"], meta["parameters"][0]["aliases"])
                captured = meta["capture"]["segments"]
                if mode == "segments":
                    self.assertGreaterEqual(len(captured), 2)
                    self.assertTrue(all(s["reuse"] == "this-invocation-only" for s in captured))
                    observed.append({node["op"] for segment in captured for node in segment["nodes"]})
                else:
                    self.assertFalse(captured)
        self.assertNotEqual(*observed)

    def test_shared_parameter_loss_and_input_derivative(self):
        root = self.root / "alias"
        gradient_fixture(root)
        capture(root, "out")
        engine, manifest = session(root / "out")
        self.assertEqual(["alias"], manifest["parameters"][0]["aliases"])
        self.assertEqual(1, len(engine.get_overridable_initializers()))
        self.assertEqual("x", manifest["outputs"][-1]["input"])
        feed = {v.name: np.load(root / f"{v.name}.npy") for v in engine.get_inputs()}
        expected = {v.name: np.load(root / "expected" / f"{v.name}.npy") for v in engine.get_outputs()}
        compare(engine, feed, expected)
        compare_eager(root, "eager", capture(root, "eager", exporting=False))

    def test_persistent_and_input_mutation_cannot_be_silently_discarded(self):
        root = self.root / "state"
        root.mkdir()
        save(root / "request.json", {
            "version": 1, "source": {"kind": "module", "path": "model.py"},
            "inputs": [{"name": "x", "dtype": "float32", "shape": [2]}], "outputs": ["value"],
        })
        for i, subject in enumerate(("self.buffer", "x")):
            (root / "model.py").write_text(f"""import torch
class Counter(torch.nn.Module):
    def __init__(self):
        super().__init__()
        self.register_buffer("buffer", torch.zeros(2))
    def forward(self, x):
        {subject}.add_(1)
        return x + self.buffer
build = Counter
""")
            with self.subTest(subject=subject), self.assertRaisesRegex(BridgeError, "unsupported_state"):
                capture(root, f"out{i}")

    def test_auto_model_shards_ties_exact_names_offsets_and_reload(self):
        root = self.root / "new_name"
        transformer_fixture(root)
        manifest = capture(root, "out")
        out = root / "out"
        model = onnx.load(out / "model.onnx", load_external_data=False)
        weights = {item["name"]: item for item in manifest["externalWeights"]}
        self.assertGreater(len(weights), 20)
        self.assertIsNone(manifest["source"]["stateSha256"])
        self.assertEqual(manifest["source"]["headerBytes"],
                         sum(file.stat().st_size for file in (root / "snapshot").glob("*.safetensors")))
        for i, source in enumerate(sorted((root / "reference").glob("*.safetensors"))):
            destination = out / f"state-{i:05d}.safetensors"
            self.assertLess((root / "snapshot" / destination.name).stat().st_size, source.stat().st_size)
            shutil.copyfile(source, destination)
        external = [t for t in model.graph.initializer if t.data_location == onnx.TensorProto.EXTERNAL]
        self.assertEqual(set(weights), {t.name for t in external})
        for tensor in external:
            spec = weights[tensor.name]
            self.assertEqual(spec["shape"], list(tensor.dims))
            fields = {kv.key: kv.value for kv in tensor.external_data}
            self.assertEqual(fields, {"location": spec["file"], "offset": str(spec["offset"]),
                                      "length": str(spec["bytes"])})
            file = out / spec["file"]
            with file.open("rb") as stream:
                size = int.from_bytes(stream.read(8), "little")
                header = json.loads(stream.read(size))[tensor.name]
            start, end = header["data_offsets"]
            self.assertEqual((spec["offset"], spec["bytes"]), (8 + size + start, end - start))
        engine, _ = session(out)
        feed = {name: np.load(root / f"{name}.npy") for name in ("input_ids", "attention_mask")}
        logits = np.load(root / "expected/logits.npy")
        compare(engine, feed, {"logits": logits})
        for count in (1, 3, 7):
            compare(engine, {k: np.repeat(v[:1], count, axis=0) for k, v in feed.items()},
                    {"logits": np.repeat(logits[:1], count, axis=0)})

    def test_missing_shards_and_unlisted_payloads_never_initialize_random_weights(self):
        root = self.root / "partial"
        transformer_fixture(root)
        file = root / "request.json"
        request = json.loads(file.read_text())
        unlisted = request["source"]["externalWeights"].pop()["file"]
        save(file, request)
        with self.assertRaisesRegex(BridgeError, "invalid_weights"):
            capture(root, "unlisted")
        (root / "snapshot" / unlisted).unlink()
        with self.assertRaisesRegex(BridgeError, "invalid_weights"):
            capture(root, "incomplete")

    def test_novel_module_captures_header_only_without_an_architecture_registry(self):
        root = self.root / "author"
        create(root)
        file = root / "request.json"
        request = json.loads(file.read_text())
        del request["training"]
        request["outputs"] = ["prediction"]
        request.pop("outputPaths")
        checkpoint = root / request["source"].pop("weights")
        with checkpoint.open("rb") as stream:
            prefix = stream.read(8)
            header = stream.read(int.from_bytes(prefix, "little"))
        declared = root / "state-00000.safetensors"
        declared.write_bytes(prefix + header)
        request["source"].update(revision="3" * 40, externalWeights=[{
            "file": declared.name, "bytes": checkpoint.stat().st_size,
        }])
        save(file, request)
        meta = capture(root, "out")
        self.assertEqual(6, len(meta["externalWeights"]))
        self.assertEqual(declared.stat().st_size, meta["source"]["headerBytes"])
        shutil.copyfile(checkpoint, root / "out" / declared.name)
        engine, _ = session(root / "out")
        values = examples(3)
        compare(engine, {k: v.numpy() for k, v in values.items()},
                {"prediction": reference(values)["prediction"].detach().numpy()})

    def test_shape_bounds_shared_symbols_dtype_and_no_pickle(self):
        root = self.root / "numpy"
        _, digest = gradient_fixture(root)
        request = read_request(root / "request.json", digest, True)
        for array in (np.zeros((33, 2), np.float32), np.zeros((3, 2), np.float32),
                      np.zeros((4, 2), np.int64), np.empty((4, 2), object)):
            np.save(root / "target.npy", array)
            with self.assertRaisesRegex(BridgeError, "shape_mismatch"):
                read_inputs(request, Limits())


if __name__ == "__main__":
    unittest.main()
