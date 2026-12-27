"""Verify audio preprocessing, optional masks and graph/data separation."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from audio_fixtures import generate, make, reference, samples
from processor_fixtures import capture
from engine.contract import BridgeError, Limits, read_request
from engine.processing import inputs
from fixtures import save


class AudioProcessorTests(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.root = Path(work.name).resolve() / "miniature"

    def request(self):
        return read_request(self.root / "request.json", None, True)

    def test_waveform_stays_in_private_input_files(self):
        report, result = generate(self.root)
        proof = report["capture"]["processor"]
        self.assertEqual(set(proof), {"className", "sha256"})
        self.assertEqual(proof["className"], "Wav2Vec2FeatureExtractor")
        self.assertEqual(proof["sha256"], self.request().source.processor.sha256)
        self.assertEqual(report["inputs"][0]["shape"], ["batch", 67])
        self.assertEqual(set(report["dimensions"]), {"batch"})
        for file in ("manifest.json", "model.onnx"):
            self.assertNotIn(b"processor000.bin", (self.root / "out" / file).read_bytes())
        samples(self.root, seed=7)
        second, private = capture(self.root, "second")
        self.assertNotEqual(result["processor"]["tensors"], private["processor"]["tensors"])
        self.assertEqual(second["graph"]["sha256"], report["graph"]["sha256"])
        self.assertEqual(second["source"]["sha256"], report["source"]["sha256"])

    def test_spectrogram_with_classic_metadata(self):
        report, result = generate(self.root, key=None, spectrogram=True)
        self.assertEqual(result["processor"]["className"], "ASTFeatureExtractor")
        self.assertEqual(report["inputs"][0]["shape"], ["batch", 8, 16])
        self.assertEqual(result["processor"]["tensors"]["input_values"]["bytes"], 512)

    def test_mask_is_a_separate_graph_input_and_file(self):
        report, result = generate(self.root, key="audio_processor", mask=True)
        tensors = result["processor"]["tensors"]
        self.assertEqual([port["name"] for port in report["inputs"]], ["input_values", "attention_mask"])
        self.assertEqual(tensors["attention_mask"]["file"], "processor001.bin")
        self.assertEqual(tensors["attention_mask"]["dtype"], "int32")

    def test_nested_alias_and_attention_mask(self):
        model, _ = make(self.root, key="audio_processor", mask=True)
        for width, channels in ((1, 1), (2, 1), (3, 2), (4, 2)):
            with self.subTest(width=width, channels=channels):
                expected = reference(samples(self.root, width=width, channels=channels), mask=True)
                resolved, examples, prepared = inputs(model, self.request(), Limits(), {})
                self.assertEqual([port.name for port in resolved.inputs], ["input_values", "attention_mask"])
                self.assertEqual([port.dtype for port in resolved.inputs], ["float32", "int32"])
                self.assertFalse(examples[0].any().item())
                self.assertTrue(examples[1].all().item())
                for i, port in enumerate(resolved.inputs):
                    self.assertEqual(prepared.payloads[i], expected[port.name].numpy().tobytes())

    def test_rate_substitution_and_class_rejections(self):
        model, _ = make(self.root, key=None)
        before = self.request()
        samples(self.root, rate=44100)
        with self.assertRaisesRegex(BridgeError, "invalid_processor"):
            inputs(model, before, Limits(), {})
        with patch("engine.audio_processor._samples", side_effect=AssertionError) as conversion:
            with self.assertRaisesRegex(BridgeError, "sampling_rate_mismatch"):
                inputs(model, self.request(), Limits(), {})
            conversion.assert_not_called()
        samples(self.root)
        options = self.root / "processor" / "preprocessor_config.json"
        save(options, json.loads(options.read_bytes()) | {"feature_extractor_type": "BertModel"})
        with self.assertRaisesRegex(BridgeError, "unsupported_processor"):
            inputs(model, self.request(), Limits(), {})


if __name__ == "__main__":
    unittest.main()
