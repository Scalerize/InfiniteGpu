"""Registry and weight evidence must agree before a missing head can be resolved."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import torch

from engine.contract import BridgeError, read_request
from engine.model_registry import automatic
from engine.weights import inventory
from fixtures import save
from registry_fixtures import MISSING, _check, _vision, declaration, generate
from test_interop import capture


class RegistryDiscoveryTests(unittest.TestCase):
    def folder(self):
        scope = tempfile.TemporaryDirectory()
        self.addCleanup(scope.cleanup)
        return Path(scope.name).resolve() / "miniature"

    def test_only_complete_installed_classes_are_eligible(self):
        root = self.folder()
        evidence, error = generate(root, "vision")
        self.assertGreater(evidence["tested"], 1)
        self.assertLess(error, 1e-5)
        for file in (root / "snapshot").glob("*.safetensors"):
            header = file.read_bytes()
            self.assertEqual(len(header), 8 + int.from_bytes(header[:8], "little"))

    def test_explicit_decision_even_for_a_single_alternative(self):
        root = self.folder()
        choices = generate(root, "unknown")
        self.assertEqual(len(choices), 1)
        request = root / "request.json"
        payload = json.loads(request.read_bytes())
        payload["source"].update(choices[0])
        save(request, payload)
        proof = capture(root, "out")
        self.assertNotIn("resolution", proof["source"])
        from transformers import ViTForImageClassification

        model = ViTForImageClassification.from_pretrained(
            str(root / "reference"), trust_remote_code=False, local_files_only=True,
            use_safetensors=True, attn_implementation="eager").eval()
        self.assertLess(_check(root, proof, model), 1e-5)

    def test_ambiguous_and_tied_parameters_do_not_establish_a_forward(self):
        for case in ("ambiguous", "tied"):
            with self.subTest(case=case):
                choices = generate(self.folder(), case)
                self.assertGreaterEqual(len({entry["className"] for entry in choices}), 2)

    def test_missing_or_unexpected_weight_is_not_ignored(self):
        root = self.folder()
        model = _vision(root, False)
        source = read_request(root / "request.json", None, True).source
        directory = inventory(source)
        missing = dict(directory)
        missing.pop("classifier.weight")
        extra = directory | {"undeclared.weight": directory["classifier.weight"]}
        for state in (extra, missing):
            with self.assertRaisesRegex(BridgeError, "invalid_weights"):
                automatic(source, model.config, [], state)

    def test_refuse_dynamic_declarations_and_wrong_explicit_class(self):
        root = self.folder()
        _vision(root, True)
        declaration(root, [MISSING], auto_map={"AutoModel": "thirdParty.Custom"})
        with self.assertRaisesRegex(BridgeError, "unsafe_source"):
            capture(root, "untrusted")
        root = self.folder()
        _vision(root, False)
        declaration(root, ["ViTModel"])
        with self.assertRaisesRegex(BridgeError, "invalid_weights"):
            capture(root, "unrelated")

    def test_candidate_work_is_bounded_and_rng_is_preserved(self):
        root = self.folder()
        model = _vision(root, False)
        source = read_request(root / "request.json", None, True).source
        directory = inventory(source)
        state = torch.random.get_rng_state()
        automatic(source, model.config, [], directory)
        self.assertTrue(torch.equal(state, torch.random.get_rng_state()))
        for limit in ("MAX_CANDIDATES", "MAX_COMPARISONS"):
            with patch("engine.model_registry." + limit, 1), self.assertRaisesRegex(BridgeError, "limit_exceeded"):
                automatic(source, model.config, [], directory)


if __name__ == "__main__":
    unittest.main()
