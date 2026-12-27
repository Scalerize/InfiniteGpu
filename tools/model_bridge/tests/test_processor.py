"""Verify token vectors, dynamic lengths and the separation between data and graph."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from processor_fixtures import WORDS, capture, generate, make
from engine.contract import BridgeError, Limits, read_request
from engine.text_processor import inputs
from fixtures import save


class ProcessorTests(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.root = Path(work.name).resolve() / "miniature"

    def request(self):
        return read_request(self.root / "request.json", None, True)

    def test_paired_text_graph_and_private_report(self):
        report, result = generate(self.root)
        proof, reply = report["capture"]["processor"], result["processor"]
        self.assertEqual(set(proof), {"className", "sha256"})
        self.assertEqual(proof["sha256"], self.request().source.processor.sha256)
        self.assertEqual(reply["length"], 11)
        self.assertTrue(reply["truncated"])
        self.assertEqual(set(reply["tokens"]), {"attention_mask", "input_ids", "token_type_ids"})
        self.assertIn(1, reply["tokens"]["token_type_ids"])
        for file in ("manifest.json", "model.onnx"):
            content = (self.root / "out" / file).read_bytes()
            self.assertNotIn(b"Bonjour le monde", content)
            self.assertNotIn(b'"tokens":', content)
        file = self.root / "request.json"
        payload = json.loads(file.read_text())
        payload["source"]["processor"] = {"text": "Bonjour"}
        save(file, payload)
        other, private = capture(self.root, "second")
        self.assertEqual(other["source"]["sha256"], report["source"]["sha256"])
        self.assertEqual(other["dimensions"], report["dimensions"])
        self.assertEqual(other["inputs"], report["inputs"])
        self.assertNotEqual(other["requestSha256"], report["requestSha256"])
        self.assertFalse(private["processor"]["truncated"])
        self.assertEqual(private["processor"]["length"], 3)
        self.assertEqual(other["graph"]["sha256"], report["graph"]["sha256"])

    def test_context_shorter_than_library_dummy_inputs_stays_dynamic(self):
        report, result = generate(self.root, tiny=True)
        self.assertEqual(report["dimensions"]["sequence"], {"min": 1, "max": 4})
        self.assertEqual(result["processor"]["length"], 4)
        self.assertTrue(result["processor"]["truncated"])

    def test_vocabulary_without_a_tokenizer_config_uses_the_model_config(self):
        model, _, values = make(self.root)
        folder = self.root / "processor"
        for name in ("tokenizer_config.json", "tokenizer.json"):
            (folder / name).unlink()
        (folder / "vocab.txt").write_text("\n".join(WORDS) + "\n", encoding="utf-8")
        _, _, reply = inputs(model, self.request(), Limits(), {})
        self.assertEqual(reply["tokens"], {key: value.tolist()[0] for key, value in values.items()})

    def test_forward_without_segment_ids_and_tokenizer_bound(self):
        from transformers import DistilBertConfig, DistilBertModel

        _, tokenizer, _ = make(self.root)
        model = DistilBertModel(DistilBertConfig(
            vocab_size=len(tokenizer), n_layers=1, n_heads=2, dim=8, hidden_dim=12, max_position_embeddings=32,
        ))
        config = self.root / "processor" / "tokenizer_config.json"
        settings = json.loads(config.read_text(encoding="utf-8"))
        settings["model_max_length"] = 7
        save(config, settings)
        resolved, examples, reply = inputs(model, self.request(), Limits(), {})
        self.assertEqual(reply["length"], 7)
        self.assertTrue(reply["truncated"])
        self.assertEqual(set(reply["tokens"]), {"input_ids", "attention_mask"})
        self.assertEqual(resolved.dimensions["sequence"].maximum, 32)
        self.assertEqual(len(examples), 2)

    def test_invalid_tokenizer_class_range_and_files(self):
        model, _, _ = make(self.root)
        config = self.root / "processor" / "tokenizer_config.json"
        settings = json.loads(config.read_text(encoding="utf-8"))
        save(config, settings | {"tokenizer_class": "BertModel"})
        with self.assertRaisesRegex(BridgeError, "unsupported_processor"):
            inputs(model, self.request(), Limits(), {})
        save(config, settings)
        before = self.request()
        save(config, settings | {"model_max_length": 8})
        with self.assertRaisesRegex(BridgeError, "invalid_processor"):
            inputs(model, before, Limits(), {})
        model.get_input_embeddings().num_embeddings = 3
        with self.assertRaisesRegex(BridgeError, "invalid_processor"):
            inputs(model, self.request(), Limits(), {})


if __name__ == "__main__":
    unittest.main()
