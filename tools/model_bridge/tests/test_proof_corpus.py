"""The offline test runner is restricted to the exact reviewed fixture bytes."""

from __future__ import annotations

import hashlib
import json
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from frozen_source import APPROVAL, CODE
from proof_capture import _covers_inputs
from proof_corpus import discover, stage, summarize


class CorpusTests(unittest.TestCase):
    def setUp(self):
        scope = tempfile.TemporaryDirectory()
        self.addCleanup(scope.cleanup)
        self.root = Path(scope.name).resolve()
        self.source = self.root / "source"
        self.model = self.source / "sample"
        self.out = self.model / "out"
        self.out.mkdir(parents=True)
        (self.model / "model.py").write_bytes(CODE)
        request = {
            "version": 1, "source": {"kind": "module", "path": "model.py"},
            "inputs": [{"name": "x", "shape": ["batch", 3], "dtype": "float32"}],
            "outputs": ["logits"], "dimensions": {"batch": {"min": 1, "max": 8}},
        }
        raw = json.dumps(request).encode()
        (self.model / "request.json").write_bytes(raw)
        proof = {"runtime": "onnx", "capture": {"method": "torch.export"}, "source": {"sha256": APPROVAL},
                 "requestSha256": hashlib.sha256(raw).hexdigest()}
        (self.out / "manifest.json").write_text(json.dumps(proof), encoding="utf-8")

    def test_target_is_fresh_and_has_no_old_output(self):
        jobs = discover(self.source)
        self.assertEqual(len(jobs), 1)
        self.assertEqual(jobs[0].trust, APPROVAL)
        target = self.root / "target"
        stage(self.source, target, jobs)
        self.assertEqual((target / "sample/model.py").read_bytes(), CODE)
        self.assertFalse((target / "sample/out").exists())
        self.assertTrue((self.out / "manifest.json").is_file())
        with self.assertRaises(FileExistsError):
            stage(self.source, target, jobs)

    def test_request_or_code_cannot_supply_trust(self):
        path = self.model / "model.py"
        changed = CODE + b"\n"
        path.write_bytes(changed)
        proposed = hashlib.sha256(changed).hexdigest()
        (self.model / "identity.json").write_text(json.dumps({"trust": proposed}), encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "Unreviewed"):
            discover(self.source)

    def test_modified_contract_is_rejected(self):
        path = self.model / "request.json"
        path.write_bytes(path.read_bytes() + b"\n")
        with self.assertRaisesRegex(ValueError, "modified"):
            discover(self.source)

    def test_snapshot_identity_is_checked_before_any_ml_import(self):
        manifest = self.out / "manifest.json"
        proof = json.loads(manifest.read_bytes())
        proof["source"]["sha256"] = "0" * 64
        manifest.write_text(json.dumps(proof), encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "snapshot"):
            discover(self.source)

    def test_domain_can_expand_without_narrowing_or_aliasing_axes(self):
        def proof(shape, **dimensions):
            return {"inputs": [{"name": "x", "shape": shape}], "dimensions": dimensions}

        bounded = {"min": 1, "max": 8}
        original = proof(["batch", 3], batch=bounded)
        wider = proof(["batch", "steps"], batch=bounded, steps=bounded)
        _covers_inputs(original, wider)
        _covers_inputs(proof(["batch", 3]), proof(["batch", 3]))
        for narrower in (original, proof(["batch", "batch"], batch=bounded),
                         proof(["batch", "steps"], batch=bounded, steps={"min": 2, "max": 8})):
            with self.assertRaises(AssertionError):
                _covers_inputs(wider, narrower)

    def test_completion_requires_all_phases_under_one_bridge_digest(self):
        jobs = discover(self.source)
        report = {"sample/out": {"axes": 1, "bridge": "stable"}}
        numeric = {"sample/out": {"cases": {"root": {"logits": 0.0}}, "maxAbs": 0.0}}
        for name, value in (("inference", report), ("training", {}), ("numeric", numeric)):
            (self.root / f"verification-{name}.json").write_text(json.dumps(value), encoding="utf-8")
        self.assertEqual(summarize(self.root, jobs, "stable")["examples"], 1)
        with self.assertRaisesRegex(AssertionError, "changed"):
            summarize(self.root, jobs, "different")
        (self.root / "verification-numeric.json").write_text("{}", encoding="utf-8")
        with self.assertRaisesRegex(AssertionError, "Incomplete"):
            summarize(self.root, jobs, "stable")


if __name__ == "__main__":
    unittest.main()
