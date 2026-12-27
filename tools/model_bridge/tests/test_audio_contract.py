"""WAV parsing, sample rates and shared processor configuration."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from engine.audio_processor import _cost, _pcm, _samples
from engine.contract import BridgeError
from engine.media_processor import _metadata, specification
from pcm_fixture import wave_bytes


class AudioContractTests(unittest.TestCase):
    def test_integer_pcm_and_downmix(self):
        for width in range(1, 5):
            with self.subTest(width=width):
                scale = 1 << (width * 8 - 1)
                shift = 128 if width == 1 else 0
                values = [shift - scale, shift, shift + scale // 2, shift + scale // 2]
                raw, _, channels, rate, count = _pcm(wave_bytes(values, width, 2))
                self.assertEqual((channels, rate, count), (2, 16000, 2))
                self.assertEqual(_samples(raw, width, channels).tolist(), [-0.5, 0.5])
                self.assertEqual(_samples(raw, width, 1).tolist(), [-1.0, 0.0, 0.5, 0.5])

    def test_refuse_truncated_multichannel_and_long_files(self):
        for body in (b"", b"not a wave", wave_bytes([0, 1])[:-1], wave_bytes([1] * 6, channels=3),
                     wave_bytes([1, 2, 3], channels=2),
                     wave_bytes([0], rate=192000), wave_bytes([0] * (8000 * 30 + 1), rate=8000)):
            with self.assertRaises(BridgeError):
                _pcm(body)

    def test_sample_rate_and_allocation_limits(self):
        _cost({"sampling_rate": 16000, "chunk_length": 30, "n_fft": 400, "hop_length": 160}, 16000, 16000)
        with self.assertRaisesRegex(BridgeError, "sampling_rate_mismatch"):
            _cost({"sampling_rate": 44100}, 16000, 16000)
        for settings in ({"feature_size": 100000}, {"n_fft": 8192, "hop_length": 1}, {"chunk_length": 300},
                         {"num_mel_bins": 4096, "fft_window_size": 8192}, {"max_length": 160000, "n_mels": 80},
                         {"chunk_length_s": 0.1, "overlap": 0.999999}, {"frame_length_ms": 10000}):
            with self.assertRaisesRegex(BridgeError, "limit_exceeded"):
                _cost(settings, 16000, 16000)

    def test_processor_config_alone_and_metadata_priority(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp).resolve()
            folder = root / "processor"
            folder.mkdir()
            (root / "audio.wav").write_bytes(wave_bytes([0]))
            nested = folder / "processor_config.json"
            for key in ("audio_processor", "feature_extractor"):
                nested.write_text(json.dumps({key: {"sampling_rate": 16000}}))
                spec = specification(root, {"audio": "audio.wav"})
                self.assertEqual(spec.kind, "audio")
                self.assertEqual(_metadata(folder, "audio")[1]["sampling_rate"], 16000)
            nested.write_text("{}")
            with self.assertRaisesRegex(BridgeError, "invalid_processor"):
                specification(root, {"audio": "audio.wav"})
            (folder / "preprocessor_config.json").write_text('{"sampling_rate":44100}')
            self.assertEqual(_metadata(folder, "audio")[1]["sampling_rate"], 44100)
            nested.write_text('{"feature_extractor":{"sampling_rate":16000},"audio_processor":{"sampling_rate":22050}}')
            self.assertEqual(_metadata(folder, "audio")[1]["sampling_rate"], 16000)
            with self.assertRaises(BridgeError):
                specification(root, {"audio": "audio.wav", "image": "image.bin"})


if __name__ == "__main__":
    unittest.main()
