"""Verify adapter fixtures without importing Transformers, loading weights or calling a provider."""
import io
import json
import struct
import tempfile
import unittest
import wave
from pathlib import Path
from unittest.mock import patch

from cases import bind, check_output, fixture, tone_wav, validate
from gateway import LabError

ROOT = Path(__file__).resolve().parent
CASES = json.loads((ROOT / "examples/adapters.json").read_text(encoding="utf-8"))["cases"]
CANDIDATES = json.loads((ROOT / "examples/candidates.json").read_text(encoding="utf-8"))["cases"]
SMALL = [case for case in CANDIDATES if case["model"] != "Qwen/Qwen4-35B-A3B"]
MODELS = ROOT.parents[1] / "artifacts/hf/models"


class AdapterCaseTests(unittest.TestCase):
    def test_pinned_input_examples(self):
        self.assertEqual(5, len(CASES))
        for case in CASES:
            identity = validate(case)
            self.assertEqual(40, len(identity["revision"]))
            self.assertEqual("hub", identity["source"])
        invoice = CASES[2]["inputs"]["word_boxes"]
        words = ["Invoice", "number:", "12345", "Date", "2026", "Total", "USD", "42"]
        self.assertEqual([[word, [40 + 100 * (i % 3), 30 + 110 * (i // 3),
                                  120 + 100 * (i % 3), 105 + 110 * (i // 3)]]
                          for i, word in enumerate(words)], invoice)

    def test_staged_metadata_when_available(self):
        heads = {
            "blip": "BlipForQuestionAnswering",
            "vilt": "ViltForQuestionAnswering",
            "layoutlm": "LayoutLMForQuestionAnswering",
            "clap": "ClapModel",
            "parakeet_tdt": "ParakeetForTDT",
            "bart": "BartForSequenceClassification",
            "distilbert": "DistilBertForQuestionAnswering",
            "siglip": "SiglipModel",
            "yolos": "YolosForObjectDetection",
            "t5": "T5ForConditionalGeneration",
            "audio-spectrogram-transformer": "ASTForAudioClassification",
        }
        for case in CASES + SMALL:
            with self.subTest(model=case["model"]):
                folder = MODELS / case["model"].replace("/", "_") / case["revision"]
                if not folder.is_dir():
                    self.skipTest("Optional checkpoint not staged")
                config = json.loads((folder / "config.json").read_text(encoding="utf-8"))
                self.assertIn(heads[config["model_type"]], config["architectures"])
                self.assertFalse(config.get("quantization_config") or config.get("custom_pipelines"))
                # These pinned checkpoints each have one SafeTensors file. Read only the header.
                weights = folder / "model.safetensors"
                with weights.open("rb") as stream:
                    length, = struct.unpack("<Q", stream.read(8))
                    self.assertLess(length, 16 << 20)
                    tensors = json.loads(stream.read(length))
                tensors.pop("__metadata__", None)
                self.assertEqual(weights.stat().st_size, 8 + length +
                                 max(tensor["data_offsets"][1] for tensor in tensors.values()))

    def test_candidate_images_and_audio(self):
        self.assertEqual(6, len(SMALL))
        fields = {}
        for case in SMALL:
            identity = validate(case)
            self.assertEqual(40, len(identity["revision"]))
            fields[identity["pipeline"]] = case["inputs"]
        self.assertEqual({"$file": "speech"}, fields["audio-classification"]["audio"])
        for task, alias, side in (("object-detection", "clock", 384), ("zero-shot-image-classification", "image", 192)):
            self.assertEqual({"$file": alias}, fields[task]["image"])
            extension, image = fixture(alias, {})
            self.assertEqual("png", extension)
            self.assertTrue(image.startswith(b"\x89PNG\r\n\x1a\n"))
            self.assertEqual((side, side), struct.unpack_from(">II", image, 16))

    def test_detector_without_objects_fails_reference(self):
        case, = [c for c in SMALL if c["pipeline"] == "object-detection"]
        report = {"itemCount": 1, "resolvedTask": case["pipeline"]}
        with self.assertRaisesRegex(LabError, "reference_failed"):
            check_output(None, [{"outputs": {"result": []}}], [{"name": "result", "kind": "json"}],
                         case, report)
        self.assertTrue(report["outputChecked"])
        self.assertFalse(report["referencePassed"])

    def test_audio_signals_and_discovery_defaults(self):
        with wave.open(io.BytesIO(tone_wav())) as tone:
            self.assertEqual((1, 2, 16000, 32000), tone.getparams()[:4])
            samples = struct.unpack("<32000h", tone.readframes(tone.getnframes()))
            self.assertEqual(880, sum(a <= 0 < b for a, b in zip(samples, samples[1:])))
        with wave.open(io.BytesIO(fixture("speech", {})[1])) as speech:
            self.assertEqual((1, 2), speech.getparams()[:2])
            self.assertGreater(speech.getnframes(), speech.getframerate())
            self.assertTrue(any(speech.readframes(speech.getnframes())))
        files = {}
        rows = bind({"model": "owner/model"}, [{"name": "audio", "kind": "audio"},
                                                {"name": "labels", "kind": "json"}], {}, files)
        self.assertEqual(CASES[3]["inputs"], rows[0])
        self.assertEqual(("wav", tone_wav()), files["audio"])

    def test_replaced_speech_fixture_is_not_uploaded(self):
        with tempfile.TemporaryDirectory() as work:
            other = Path(work) / "other.wav"
            other.write_bytes(bytes(86060))
            with patch("cases.SPEECH", other):
                with self.assertRaisesRegex(LabError, "invalid_speech_fixture"):
                    fixture("speech", {})
                self.assertEqual(("wav", other), fixture("speech", {"speech": other}))

    def test_reference_requires_both_transcribed_terms(self):
        case = CASES[-1]
        for wrong in ("Hello.", "Test.", "", "A different phrase."):
            with self.assertRaisesRegex(LabError, "reference_failed"):
                check_output(None, [{"outputs": {"text": wrong}}], [{"name": "text", "kind": "text"}],
                             case, {"itemCount": 1, "resolvedTask": case["pipeline"]})
        for terms in ([], "", ["", "test"], [1], ["  "]):
            with self.assertRaisesRegex(LabError, "invalid_reference"):
                validate(dict(case, expect=[{"path": ["text"], "containsAll": terms}]))

    def test_invalid_audio_probabilities_do_not_pass(self):
        for scores in ([.4, .4], [1.1, -.1], []):
            items = [{"outputs": {"result": [{"label": "sine wave", "score": s} for s in scores]}}]
            with self.assertRaisesRegex(LabError, "invalid_scores"):
                check_output(None, items, [{"name": "result", "kind": "json"}], CASES[3],
                             {"itemCount": 1, "resolvedTask": CASES[3]["pipeline"]})


if __name__ == "__main__":
    unittest.main()
