"""Equivalent source programs and seven physical checkpoint representations."""

from __future__ import annotations

import hashlib
import json
import shutil
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import numpy as np
import torch

from fixtures import header_snapshot, save
from interop import compare, session
from multiformat_fixtures import APPROVAL, FORMATS, create
from test_interop import capture


class CheckpointTests(unittest.TestCase):
    def test_native_layouts_and_external_export_keep_exact_names_and_batch(self):
        with tempfile.TemporaryDirectory() as work:
            root = Path(work).resolve() / "miniature"
            parity = create(root)
            self.assertEqual(list(parity), list(FORMATS))
            self.assertLess(max(parity.values()), 1e-6)
            identity = json.loads((root / "identity.json").read_text())
            self.assertEqual(identity["trust"], APPROVAL)
            self.assertEqual(hashlib.sha256((root / "model.py").read_bytes()).hexdigest(), APPROVAL)
            self.assertEqual(len(identity["files"]), 10)
            self.assertIn("gguf/model.gguf", identity["files"])
            for name, digest in identity["files"].items():
                self.assertEqual(hashlib.sha256((root / "reference" / name).read_bytes()).hexdigest(), digest)
            prepared = root / "prepared"
            source = root / "reference" / "safetensors"
            headers = header_snapshot(source, prepared, config=None)
            request = json.loads((root / "request.json").read_text())
            request["source"].update(revision=identity["revision"], externalWeights=headers)
            save(prepared / "request.json", request)
            shutil.copyfile(root / "model.py", prepared / "model.py")
            report = capture(prepared, "out")
            self.assertEqual({b["name"] for b in report["buffers"]}, {"conv.running_mean"})
            self.assertEqual({w["name"] for w in report["externalWeights"]}, identity["tensors"].keys())
            self.assertEqual(report["outputs"][0]["shape"], ["batch", 5])
            self.assertEqual(report["dimensions"], {"batch": {"min": 1, "max": 8}})
            data = (source / "state.safetensors").read_bytes()
            for entry in report["externalWeights"]:
                spec = identity["tensors"][entry["name"]]
                self.assertEqual(entry["shape"], spec["shape"])
                self.assertEqual(entry["dtype"], spec["dtype"])
                raw = data[entry["offset"]:entry["offset"] + entry["bytes"]]
                self.assertEqual(hashlib.sha256(raw).hexdigest(), spec["sha256"])

            out = prepared / "out"
            shutil.copyfile(source / "state.safetensors", out / headers[0]["file"])
            engine, _ = session(out)
            x = np.load(root / "x.npy", allow_pickle=False)
            scores = np.load(root / "expected" / "scores.npy", allow_pickle=False)
            for batch in (1, 3, 4, 8):
                idx = np.arange(batch) % len(x)
                errors = compare(engine, {"x": x[idx]}, {"scores": scores[idx]})
                self.assertLess(errors["scores"], 1e-6)


if __name__ == "__main__":
    torch.set_num_threads(1)
    unittest.main()
