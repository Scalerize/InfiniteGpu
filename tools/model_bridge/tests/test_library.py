"""Resolve task heads from installed registries and run stochastic-free examples."""

from __future__ import annotations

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

import torch

from engine.contract import BridgeError, TaskSelectionRequired, read_request
from engine.model_registry import automatic
from engine.sources import _pipeline_class
from fixtures import save
from interop import compare, session
from library_fixtures import attach_payload, create, examples
from test_interop import capture


class RegistryTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        torch.set_num_threads(1)

    def test_library_head_inputs_external_data_and_dynamic_batches(self):
        for modality, expected_ports in (
            ("vision", {"pixel_values": ["batch", 3, 8, 8]}),
            ("audio", {"input_values": ["batch", 67]}),
        ):
            with self.subTest(modality=modality), tempfile.TemporaryDirectory() as tmp:
                root = Path(tmp).resolve() / modality
                model = create(root, modality)
                metadata = capture(root, "out")
                self.assertEqual(type(model).__name__, metadata["source"]["className"])
                self.assertEqual(expected_ports, {v["name"]: v["shape"] for v in metadata["inputs"]})
                self.assertEqual(len(model.state_dict()), len(metadata["externalWeights"]))
                attach_payload(root)
                engine, _ = session(root / "out")
                for count in (1, 2, 3, 7):
                    data = examples(modality, count)
                    with torch.no_grad():
                        expected = model(**data).logits.numpy()
                    compare(engine, {k: v.numpy() for k, v in data.items()}, {"logits": expected})

    def test_unknown_task_does_not_choose_an_unrelated_head(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve() / "unknown"
            create(root, "vision")
            request = root / "request.json"
            payload = json.loads(request.read_text())
            payload["source"]["task"] = "unregistered-task"
            request.write_text(json.dumps(payload))
            with self.assertRaisesRegex(BridgeError, "unsupported_model"):
                capture(root, "unsupported")

    def test_auto_resolves_matching_weights_or_identifies_all_real_choices(self):
        from transformers import BertConfig, BertForSequenceClassification

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve()
            config = BertConfig(vocab_size=31, hidden_size=8, num_hidden_layers=1,
                                num_attention_heads=2, intermediate_size=12, num_labels=1)
            BertForSequenceClassification(config).save_pretrained(root / "model", safe_serialization=True)
            save(root / "request.json", {"version": 1, "source": {
                "kind": "transformers", "path": "model", "task": "auto",
            }})
            source = read_request(root / "request.json", None, True).source
            declared = ["BertForMaskedLM", "BertForSequenceClassification"]
            self.assertEqual(automatic(source, config, declared).entry, "BertForSequenceClassification")
            with self.assertRaises(TaskSelectionRequired) as raised:
                automatic(source, config, declared + ["BertForMultipleChoice"])
            choices = raised.exception.report()["choices"]
            self.assertEqual({v["className"] for v in choices},
                             {"BertForSequenceClassification", "BertForMultipleChoice"})

    def test_diffusion_task_uses_the_installed_registry(self):
        from diffusers.pipelines.auto_pipeline import AUTO_TEXT2VIDEO_PIPELINES_MAPPING

        for pipeline in AUTO_TEXT2VIDEO_PIPELINES_MAPPING.values():
            if pipeline is not None:
                index = {"_class_name": pipeline.__name__}
                self.assertEqual(pipeline.__name__, _pipeline_class(index, "text-to-video"))
                with self.assertRaisesRegex(BridgeError, "unsupported_model"):
                    _pipeline_class(index, "unknown-task")
                break
        else:
            self.fail("No video pipeline is registered by the installed version.")


if __name__ == "__main__":
    unittest.main()
