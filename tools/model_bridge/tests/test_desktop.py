"""Exercise native host invocations without importing torch in the host process."""

from __future__ import annotations

import hashlib
import json
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

import numpy as np

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from bridge import validate
from engine.contract import Limits
import local_headers

REVIEWED = b"""import torch
from torch import nn

class Predictor(nn.Module):
    def __init__(self):
        super().__init__()
        self.offset = nn.Parameter(torch.tensor([.7, -1.]))

    def forward(self, x):
        y = (x + self.offset).square()
        return y, y.mean()

def build():
    return Predictor()
"""


class NativeApprovalTests(unittest.TestCase):
    def test_pinned_local_headers_are_bound_without_reading_the_payload(self):
        from interop import compare, session

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve() / "module"
            request, identity = local_headers.create(root)
            proof = local_headers.capture(root)
            self.assertEqual(proof["source"]["revision"], local_headers.REVISION)
            self.assertEqual(proof["source"]["sha256"], identity)
            self.assertEqual(proof["requestSha256"],
                             hashlib.sha256((root / "prepared" / "request.json").read_bytes()).hexdigest())
            self.assertEqual({w["name"] for w in proof["externalWeights"]}, {"projection.weight", "projection.bias"})
            for record, payload in zip(request["source"]["externalWeights"],
                                       sorted((root / "reference").glob("*.safetensors")), strict=True):
                header = root / "prepared" / record["file"]
                self.assertLess(header.stat().st_size, record["bytes"])
                self.assertFalse((root / "out" / record["file"]).exists())
                shutil.copyfile(payload, root / "out" / record["file"])
            engine, _ = session(root / "out")
            x = np.load(root / "x.npy", allow_pickle=False)
            target = np.load(root / "expected" / "scores.npy", allow_pickle=False)
            for batch in (1, 2, 4):
                compare(engine, {"x": x[:batch]}, {"scores": target[:batch]})

    def test_external_local_launch_refuses_partial_approval_and_unsafe_combinations(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve() / "module"
            request, _ = local_headers.create(root)
            prepared = root / "prepared"
            source = request["source"]
            headers = source["externalWeights"]
            first = prepared / headers[0]["file"]
            without_bom = hashlib.sha256(local_headers.CODE[3:]).hexdigest()

            def refuse(code, changed=request, **options):
                (prepared / "request.json").write_text(json.dumps(changed))
                denied = local_headers.invoke(root, **options)
                self.assertEqual(denied.returncode, 1)
                self.assertEqual(json.loads(denied.stdout)["code"], code)
                self.assertFalse((prepared / "out" / "manifest.json").exists())

            refuse("untrusted_code", approval=None)
            refuse("untrusted_code", approval=without_bom)
            refuse("invalid_weights", mode="run")
            refuse("unsafe_source", request | {"training": {"loss": "scores"}})
            refuse("invalid_request", request | {"source": source | {"adapters": []}})
            refuse("invalid_weights", request | {"source": source | {"revision": None}})
            refuse("unsafe_source", request | {"source": source | {"externalWeights": []}})
            refuse("unsafe_source", request | {"source": source | {"externalWeights": headers[::-1]}})
            refuse("invalid_weights", request | {"source": source | {"weights": first.name}})
            data = sorted((root / "reference").glob("*.safetensors"))[0].read_bytes()
            first.write_bytes(data)
            refuse("invalid_weights")
            first.write_bytes(data[:-1])
            refuse("invalid_weights")

    def test_exact_hash_is_required_for_both_capture_and_dynamic_gradients(self):
        x = np.array([[.25, .75], [-1., 1.5], [.1, -.2]], dtype=np.float32)
        shifted = x + np.array([.7, -1.], dtype=np.float32)
        expected = {"prediction": shifted**2, "loss": (shifted**2).mean(),
                    "gradient0": (2 * shifted / shifted.size).sum(axis=0),
                    "inputGradient0": 2 * shifted / shifted.size}
        request = {
            "version": 1, "source": {"kind": "module", "path": "model.py"},
            "inputs": [{"name": "x", "dtype": "float32", "shape": ["batch", 2], "file": "x.npy"}],
            "outputs": ["prediction", "loss"], "training": {"loss": "loss", "inputs": ["x"]},
            "dimensions": {"batch": {"min": 1, "max": 8}},
        }
        digest = hashlib.sha256(REVIEWED).hexdigest()
        for mode, flags in (("run", ["--allow-dynamic", "--capture-segments"]), ("export", [])):
            with self.subTest(mode=mode), tempfile.TemporaryDirectory() as tmp:
                root = Path(tmp).resolve()
                (root / "model.py").write_bytes(REVIEWED)
                (root / "request.json").write_text(json.dumps(request))
                np.save(root / "x.npy", x, allow_pickle=False)
                args = [sys.executable, "-I", "-B", str(HERE / "desktop.py"), mode, "--trust-code-sha256"]
                refused = subprocess.run([*args, "0" * 64, *flags], cwd=root, capture_output=True, timeout=30)
                self.assertEqual(json.loads(refused.stdout)["code"], "untrusted_code")
                self.assertFalse((root / "out").exists())
                called = subprocess.run([*args, digest, *flags], cwd=root, capture_output=True, timeout=240)
                self.assertEqual(called.returncode, 0, called.stdout)
                self.assertEqual(len(called.stdout.splitlines()), 1)
                self.assertEqual("model" in json.loads(called.stdout), mode == "export")
                manifest = validate(root / "out", mode == "export", Limits())
                self.assertEqual(digest, manifest["source"]["sha256"])
                if mode == "run":
                    self.assertTrue(manifest["capture"]["segments"])
                    for port in manifest["outputs"]:
                        actual = np.load(root / "out" / port["file"], allow_pickle=False)
                        np.testing.assert_allclose(actual, expected[port["name"]], atol=1e-6, rtol=1e-5)
                else:
                    from interop import compare, session
                    compare(session(root / "out")[0], {"x": x}, expected)


if __name__ == "__main__":
    unittest.main()
