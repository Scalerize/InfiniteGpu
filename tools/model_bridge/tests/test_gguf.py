"""Compare direct Q4_0 reads and the exact dense counterpart through portable ONNX."""

from __future__ import annotations

import hashlib
import json
import struct
import sys
import tempfile
import unittest
from pathlib import Path

import numpy as np
import torch

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import gguf_oracle
from gguf_fixtures import ALIAS, REVISION, create
from interop import compare, session
from portable_layout import Program
from portable_storage import staged_snapshot
from test_interop import capture


class GgufTests(unittest.TestCase):
    def test_signed_block_and_nibble_order(self):
        codes = bytes((15 - i) * 16 + i for i in range(16))
        signed = np.arange(-8, 8, dtype=np.float32)
        expected = np.concatenate((signed, signed[::-1])) * np.float32(-.125)
        actual = gguf_oracle._q4_reference(struct.pack("<e", -.125) + codes)
        self.assertEqual(actual.tobytes(), expected.tobytes())

    def test_reference_hashes_and_dynamic_batches(self):
        with tempfile.TemporaryDirectory() as working:
            root = Path(working).resolve() / "gguf-q4-0"
            self.assertLess(create(root), 1e-6)
            identity = json.loads((root / "identity.json").read_bytes())
            expected = identity["tensors"]
            archive = gguf_oracle.read(root / "reference" / "gguf" / "model.gguf", quantized=True)
            self.assertEqual(list(archive.arrays), sorted(expected, reverse=True))
            self.assertEqual(archive.physical["dense.weight"]["bytes"], 256 * 256 * 18 // 32)
            self.assertEqual(archive.physical["output.weight"]["bytes"], 16 * 256 * 18 // 32)
            x = np.load(root / "x.npy", allow_pickle=False)
            scores = np.load(root / "expected" / "scores.npy", allow_pickle=False)
            for kind in ("gguf", "safetensors"):
                with self.subTest(kind=kind):
                    folder = root / "exports" / kind
                    snapshot = staged_snapshot(folder, REVISION, program=Program.PROJECTION)
                    proof = capture(folder, "out")
                    self.assertEqual(proof["source"]["sha256"], snapshot.fingerprint)
                    self.assertEqual(proof["outputs"][0]["shape"], ["batch", 16])
                    header = (folder / ALIAS).read_bytes()
                    if kind == "gguf":
                        complete = header + b"".join(v.tobytes() for v in archive.arrays.values())
                    else:
                        complete = (root / "reference" / kind / "state.safetensors").read_bytes()
                    self.assertEqual(len(header), snapshot.header_bytes)
                    self.assertGreater(len(complete), len(header))
                    self.assertEqual(set(expected), {w["name"] for w in proof["externalWeights"]})
                    for entry in proof["externalWeights"]:
                        spec = expected[entry["name"]]
                        self.assertEqual(entry["shape"], spec["shape"])
                        start = entry["offset"]
                        data = complete[start:start + entry["bytes"]]
                        self.assertEqual(hashlib.sha256(data).hexdigest(), spec["sha256"])
                    out = folder / "out"
                    (out / ALIAS).write_bytes(complete)
                    engine, _ = session(out)
                    for batch in (1, 4, 8):
                        idx = np.arange(batch) % len(x)
                        errors = compare(engine, {"x": x[idx]}, {"scores": scores[idx]})
                        self.assertLess(errors["scores"], 1e-5)
                    del engine


if __name__ == "__main__":
    torch.set_num_threads(1)
    unittest.main()
