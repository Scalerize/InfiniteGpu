"""Run with the extracted runtime's python.exe -I -B. No model checkpoints are needed."""
import base64
import importlib.util
import io
import json
from pathlib import Path
import sys
import tempfile
import unittest
import wave

import numpy as np
from scipy.io import wavfile

import infinitegpu_voice as voice

ROOT = Path(sys.executable).parent
SPEC = importlib.util.spec_from_file_location("worker", Path(__file__).resolve().parents[1] / "worker.py")
worker = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(worker)


class RuntimeTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.input = self.root / "input.audio"

    def test_dictionary_phrase_and_punctuation(self):
        self.assertEqual("həlˈoʊ, wˈɛlkəm tə ðə tˈɛst.", voice.pronounce("Hello, welcome to the test."))

    def test_numbers_and_technology_names(self):
        self.assertEqual(["one", "thousand", "four", "point", "five", "percent"],
                         list(voice.words("1,004.5%")))
        self.assertEqual("dʒiː piː juː", voice.pronounce("GPU"))
        self.assertIn("dʒiː piː juː", voice.pronounce("InfiniteGPU"))
        with self.assertRaises(ValueError):
            voice.pronounce("!!!")

    def test_wave_clips_to_signed_pcm16(self):
        encoded = worker.wav([-2, -1, 0, 0.5, 1, 2], 22050)
        self.assertEqual("wav", encoded["format"])
        rate, samples = wavfile.read(io.BytesIO(base64.b64decode(encoded["binary"])))
        self.assertEqual(22050, rate)
        self.assertEqual(np.int16, samples.dtype)
        self.assertEqual([-32768, -32768, 0, 16384, 32767, 32767], list(samples))

    def test_stereo_downmix_and_resampling(self):
        samples = np.repeat(np.array([[0, 16384]], dtype=np.int16), 4800, axis=0)
        wavfile.write(self.input, 48000, samples)
        result = worker.load_audio(self.root, 16000)
        self.assertEqual((1600,), result.shape)
        np.testing.assert_allclose(result[20:-20], 0.25, atol=0.0001)

    def test_pcm8_16_24_32_and_floating_point(self):
        for width in (1, 2, 3, 4):
            with self.subTest(width=width):
                with wave.open(str(self.input), "wb") as stream:
                    stream.setparams((1, width, 16000, 0, "NONE", "not compressed"))
                    stream.writeframes((b"\x00" * (width - 1) + (b"\xc0" if width == 1 else b"\x40")) * 160)
                np.testing.assert_allclose(worker.load_audio(self.root, 16000), 0.5)
        for dtype in (np.float32, np.float64):
            wavfile.write(self.input, 16000, np.full(160, -0.5, dtype=dtype))
            np.testing.assert_allclose(worker.load_audio(self.root, 16000), -0.5)

    def test_invalid_signal_and_channel_count(self):
        for data in (np.zeros((16, 3), dtype=np.int16), np.array([0, np.nan], dtype=np.float32)):
            wavfile.write(self.input, 16000, data)
            with self.assertRaises(ValueError):
                worker.load_audio(self.root, 16000)
        with self.assertRaises(ValueError):
            worker.wav([np.inf, 0], 16000)

    def test_notice_index_and_bundled_sources(self):
        index = (ROOT / "THIRD-PARTY-NOTICES.txt").read_text(encoding="utf-8")
        manifest = json.loads((ROOT / "Licenses/manifest.json").read_text(encoding="utf-8"))
        for path in manifest["resources"]:
            self.assertTrue((ROOT / path).is_file(), path)
        for line in index.splitlines():
            if line.startswith("    "):
                self.assertTrue((ROOT / line.strip()).is_file(), line)
        for package in ("espeakng_loader", "phonemizer", "soundfile"):
            self.assertNotIn(package, manifest["wheels"])
            self.assertIsNone(importlib.util.find_spec(package))


if __name__ == "__main__":
    unittest.main()
