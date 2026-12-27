"""Differential checks against tiny random PyTorch and PEFT checkpoints."""

from __future__ import annotations

import copy
import json
import struct
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from engine.contract import BridgeError, Limits, read_request
from engine.frozen_contract import validate_artifact
from frozen_fixtures import CASES, _write_trainable, check, create
import torch


class FrozenTrainingTests(unittest.TestCase):
    def test_native_header_alignment_and_receipt_order(self):
        with tempfile.TemporaryDirectory() as working:
            path = Path(working) / "trainable.safetensors"
            _write_trainable(path, {"weight": torch.tensor([[2., -1.]]), "bias": torch.tensor([.25])})
            compact = (b'{"weight":{"dtype":"F32","shape":[1,2],"data_offsets":[0,8]},'
                       b'"bias":{"dtype":"F32","shape":[1],"data_offsets":[8,12]}}')
            aligned = (len(compact) + 7) & ~7
            expected = struct.pack("<Q", aligned) + compact.ljust(aligned, b" ") + struct.pack("<3f", 2., -1., .25)
            self.assertEqual(path.read_bytes(), expected)

    def test_external_autodiff_and_four_sgd_updates(self):
        for case in CASES:
            with self.subTest(case=case), tempfile.TemporaryDirectory() as working:
                root = create(Path(working).resolve() / case, case)
                self.assertLess(check(root), 1e-5)
                if case == "text":
                    self.check_tampering(root)

    def check_tampering(self, root: Path):
        request = read_request(root / "request.json", None, True)
        proof = json.loads((root / "out" / "manifest.json").read_bytes())
        validate_artifact(proof, request, Limits())
        for field in ("port", "offset", "gradient", "trainable", "source", "selection"):
            altered = copy.deepcopy(proof)
            artifact = altered["trainingArtifacts"]
            frozen = artifact["frozen"]
            if field == "port":
                frozen["ports"][0]["weight"] = frozen["parameters"][0]["name"]
            elif field == "offset":
                altered["externalWeights"][0]["offset"] += 1
            elif field == "gradient":
                artifact["parameters"][0]["gradient"] = "gradient1"
            elif field == "trainable":
                frozen["trainableSha256"] = "0" * 64
            elif field == "source":
                altered["source"]["revision"] = "0" * 40
            else:
                frozen["selection"] = "adapter"
            with self.subTest(field=field), self.assertRaises(BridgeError):
                validate_artifact(altered, request, Limits())


if __name__ == "__main__":
    unittest.main()
