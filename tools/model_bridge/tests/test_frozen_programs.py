"""Verify explicit multi-axis targets, approved programs and component state."""

import json
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from frozen_fixtures import check
from frozen_program_fixtures import CASES, create
from frozen_source import APPROVAL


class FrozenPrograms(unittest.TestCase):
    def test_explicit_matrix_image_and_token_targets(self):
        labels = {"module": ["batch", 3], "module-mse": ["batch", 3],
                  "diffusers": ["batch", 3, 8, 8], "tokens": ["batch", "sequence", 3]}
        for case in CASES:
            with self.subTest(case=case), tempfile.TemporaryDirectory() as working:
                root = create(Path(working).resolve() / case, case)
                self.assertLess(check(root), 1e-5)
                proof = json.loads((root / "out" / "manifest.json").read_bytes())
                frozen = proof["trainingArtifacts"]["frozen"]
                self.assertEqual(frozen["selection"], "explicit")
                self.assertNotIn("head", proof["capture"])
                target, = (v for v in proof["trainingArtifacts"]["inputs"] if v["name"] == "labels")
                self.assertEqual(target["shape"], labels[case])
                self.assertEqual(target["dtype"], "float32")
                self.assertEqual(proof["capture"]["objective"].get("loss" if case == "module" else "kind"),
                                 "loss" if case == "module" else "mse")
                if case.startswith("module"):
                    identity = json.loads((root / "identity.json").read_bytes())
                    self.assertEqual(identity["trust"], APPROVAL)
                    self.assertEqual(identity["source"], proof["source"]["sha256"])
                else:
                    self.assertEqual(proof["source"]["task"], "auto")


if __name__ == "__main__":
    unittest.main()
