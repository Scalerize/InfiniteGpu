"""Verify the tokenizer.json-free decoding route in a fresh isolated interpreter."""

from __future__ import annotations

import hashlib
import json
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from engine.text_processor import _metadata
from generation_decode import launch


class DecoderHostTests(unittest.TestCase):
    def check(self, host):
        with tempfile.TemporaryDirectory() as work:
            folder = Path(work).resolve()
            snapshot, processor = folder / "snapshot", folder / "processor"
            snapshot.mkdir()
            processor.mkdir()
            # WordPiece from the local vocabulary alone. No tokenizer.json,
            # model class, pretrained data or model download is needed.
            config = b'{"model_type":"bert","vocab_size":9}'
            (snapshot / "config.json").write_bytes(config)
            (processor / "vocab.txt").write_bytes(
                b"[PAD]\n[UNK]\n[CLS]\n[SEP]\n[MASK]\nbon\n##jour\nle\nmonde\n")
            request = {
                "version": 1, "decode": {
                    "className": "BertTokenizer", "sha256": _metadata(processor)[0],
                    "configSha256": hashlib.sha256(config).hexdigest(), "tokenIds": [2, 5, 6, 7, 8, 3],
                },
            }
            (folder / "request.json").write_bytes(json.dumps(request).encode())
            self.assertEqual(launch(folder, host), {"ok": True, "text": "bonjour le monde"})
            (processor / "vocab.txt").write_bytes(b"changed")
            self.assertEqual(launch(folder, host).get("code"), "invalid_processor")

    def test_isolated_desktop_decoder(self):
        self.check("desktop")

    def test_supervised_cli_decoder(self):
        self.check("bridge")


if __name__ == "__main__":
    unittest.main()
