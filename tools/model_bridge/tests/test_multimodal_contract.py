"""Text + media shares one metadata hash and one bounded binary response."""

from __future__ import annotations

import copy
import hashlib
import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

HERE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(HERE))

from engine.contract import BridgeError, MultimodalProcessor, read_request
from engine.diagnostics import Diagnostic
from engine.processing import verified_reply


class MultimodalContractTests(unittest.TestCase):
    def setUp(self):
        scope = tempfile.TemporaryDirectory()
        self.addCleanup(scope.cleanup)
        self.root = Path(scope.name).resolve()
        source = self.root / "snapshot"
        source.mkdir()
        (source / "config.json").write_bytes(b"{}")
        (source / "state-00000.safetensors").write_bytes(b"12345678")
        self.directory = self.root / "processor"
        self.directory.mkdir()
        (self.directory / "vocab.txt").write_bytes(b"one\ntwo\n")
        (self.directory / "tokenizer_config.json").write_text("{}")
        (self.directory / "preprocessor_config.json").write_text('{"size":12}')
        (self.root / "image.bin").write_bytes(bytes(range(30)))
        (self.root / "audio.wav").write_bytes(bytes(range(50)))
        self.options = {"image": "image.bin", "text": "a private prompt", "maxLength": 20}

    def parse(self, options=None, **extra):
        data = {"kind": "transformers", "path": "snapshot", "revision": "a" * 40,
                "externalWeights": [{"file": "state-00000.safetensors", "bytes": 512}],
                "processor": options or self.options}
        file = self.root / "request.json"
        file.write_text(json.dumps({"version": 1, "source": data} | extra))
        return read_request(file, None, True)

    def test_hash_covers_both_configs_without_the_private_inputs(self):
        snapshot = self.parse().source.processor
        self.assertIsInstance(snapshot, MultimodalProcessor)
        entries = [[path.name, path.stat().st_size, hashlib.sha256(path.read_bytes()).hexdigest()]
                   for path in sorted(self.directory.iterdir(), key=lambda p: p.name)]
        expected = hashlib.sha256(json.dumps(entries, separators=(",", ":")).encode("utf-8")).hexdigest()
        self.assertEqual(snapshot.sha256, expected)
        speech = self.parse({"audio": "audio.wav", "text": "different"}).source.processor
        self.assertEqual(snapshot.sha256, speech.sha256)
        self.assertNotEqual(snapshot.file_sha256, speech.file_sha256)
        self.assertEqual(speech.max_length, 512)
        (self.directory / "vocab.txt").write_text("one")
        self.assertNotEqual(snapshot.sha256, self.parse().source.processor.sha256)
        with patch("engine.processing.MAX_METADATA", 12), self.assertRaisesRegex(BridgeError, "limit_exceeded"):
            self.parse()

    def test_one_text_one_file_and_numeric_inference_only(self):
        for changed in ({"audio": "audio.wav"}, {"image": "other.jpg"}, {"text": " "}, {"maxLength": 4097},
                        {"textPair": "second"}, {"generation": {"maxNewTokens": 1}}, {"text": "\0"}):
            with self.subTest(changed=changed), self.assertRaises(Diagnostic) as raised:
                self.parse(self.options | changed)
            self.assertEqual(raised.exception.data["stage"], "processor")
        for extra in ({"inputs": []}, {"training": {}}, {"constants": {"temperature": 1.0}}):
            with self.subTest(extra=extra), self.assertRaises(BridgeError):
                self.parse(**extra)

    def test_no_remote_or_extra_files(self):
        for filename, body in (("chat_template.jinja", b"private"), ("processor.py", b"pass"),
                               ("processor_config.json", b'{"image_processor":{"model_path":"elsewhere"}}')):
            extra = self.directory / filename
            extra.write_bytes(body)
            with self.subTest(filename=filename), self.assertRaisesRegex(Diagnostic, "unsafe_source"):
                self.parse()
            extra.unlink()
        (self.directory / "tokenizer_config.json").write_text('{"auto_map":{"AutoTokenizer":"x.y"}}')
        with self.assertRaisesRegex(Diagnostic, "unsafe_source"):
            self.parse()
        (self.directory / "tokenizer_config.json").write_text("{}")
        (self.directory / "vocab.txt").unlink()
        with self.assertRaisesRegex(Diagnostic, "invalid_processor"):
            self.parse()

    def test_binary_shapes_follow_a_single_verified_sequence(self):
        request = self.parse()
        digest = request.source.processor.sha256
        data = {"className": "RegisteredProcessor", "sha256": digest}
        proof = {"runtime": "onnx", "mode": "inference", "capture": {"processor": data},
                 "dimensions": {"sequence": {"min": 1, "max": 33, "example": 5}}, "inputs": []}
        reply = data | {"tensors": {}}
        for i, key in enumerate(("input_ids", "attention_mask", "pixel_values")):
            shape, declared, dtype, size = (([1, 4], ["batch", "sequence"], "int64", 32) if i < 2 else
                                            ([1, 3, 8, 8], ["batch", 3, 8, 8], "float32", 768))
            proof["inputs"].append({"name": key, "dtype": dtype, "role": "input", "shape": declared})
            reply["tensors"][key] = {"shape": shape, "file": f"processor{i:03d}.bin", "dtype": dtype,
                                     "bytes": size, "sha256": "a" * 64}
        self.assertEqual(verified_reply(request, proof, reply), {"processor": reply})
        self.assertNotIn(self.options["text"], json.dumps(reply))
        for key in ("input_ids", "attention_mask", "pixel_values"):
            bad = copy.deepcopy(reply)
            bad["tensors"][key].update(shape=[1, 5], bytes=40)
            with self.subTest(key=key), self.assertRaises(BridgeError):
                verified_reply(request, proof, bad)
        for length in (0, 21, 34):
            bad = copy.deepcopy(reply)
            for key in ("input_ids", "attention_mask"):
                bad["tensors"][key].update(shape=[1, length], bytes=8 * length)
            with self.subTest(length=length), self.assertRaises(BridgeError):
                verified_reply(request, proof, bad)


if __name__ == "__main__":
    unittest.main()
