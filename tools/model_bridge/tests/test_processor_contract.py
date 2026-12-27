"""No ML imports. Verify the input and private report boundaries."""

from __future__ import annotations

import hashlib
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

HERE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(HERE))

from engine.contract import BridgeError, read_request
from engine.processing import verified_reply


class ProcessorContractTests(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.root = Path(work.name).resolve()
        source = self.root / "snapshot"
        source.mkdir()
        (source / "config.json").write_bytes(b"{}")
        (source / "state-00000.safetensors").write_bytes(b"12345678")
        self.directory = self.root / "processor"
        self.directory.mkdir()
        (self.directory / "vocab.txt").write_bytes(b"[UNK]\nbonjour\n")
        self.config = self.directory / "tokenizer_config.json"
        self.config.write_bytes(b"{}")
        self.options = {"text": "Bonjour"}
        self.source = {"kind": "transformers", "path": "snapshot", "revision": "a" * 40,
                       "externalWeights": [{"file": "state-00000.safetensors", "bytes": 512}],
                       "processor": self.options}

    def parse(self, **kw):
        file = self.root / "request.json"
        file.write_text(json.dumps({"version": 1, "source": self.source} | kw), encoding="utf-8")
        return read_request(file, None, True)

    def test_hash_and_limits(self):
        spec = self.parse().source.processor
        entries = [[p.name, p.stat().st_size, hashlib.sha256(p.read_bytes()).hexdigest()]
                   for p in sorted(self.directory.iterdir(), key=lambda p: p.name)]
        self.assertEqual(hashlib.sha256(json.dumps(entries, separators=(",", ":")).encode()).hexdigest(), spec.sha256)
        self.assertEqual(spec.max_length, 512)
        self.options.update(maxLength=4096, textPair="le monde")
        self.assertEqual(spec.sha256, self.parse().source.processor.sha256)
        with patch("engine.processing.MAX_METADATA", 15), self.assertRaisesRegex(BridgeError, "limit_exceeded"):
            self.parse()
        for bad in ({"text": ""}, {"text": "   "}, {"text": "\0"}, {"text": "\ud800"}, {"textPair": None},
                    {"textPair": "é" * 32768}, {"maxLength": 0}, {"maxLength": 4097}, {"maxLength": True},
                    {"path": "snapshot"}, {"trustRemoteCode": True}):
            self.source["processor"] = self.options | bad
            with self.subTest(key=next(iter(bad))), self.assertRaises(BridgeError):
                self.parse()

    def test_files_are_local_and_data_only(self):
        for config in ({"auto_map": {"AutoTokenizer": ["custom.Code", None]}},
                       {"sp_model_kwargs": {"model_file": "../foreign.model"}},
                       {"tokenizer_file": "../model.py"}, {"fast_tokenizer_files": ["https://example.invalid"]},
                       {"subfolder": ".."}, {"merges": "other.txt"}, {"init_inputs": ["foreign.model"]}):
            self.config.write_text(json.dumps(config), encoding="utf-8")
            with self.subTest(key=next(iter(config))), self.assertRaisesRegex(BridgeError, "unsafe_source"):
                self.parse()
        self.config.write_bytes(b"{}")
        for filename in ("config.json", "model.py", "chat_template.jinja", "Tokenizer.json"):
            file = self.directory / filename
            file.write_bytes(b"{}")
            with self.assertRaisesRegex(BridgeError, "unsafe_source"):
                self.parse()
            file.unlink()
        os.link(self.config, self.root / "linked")
        with self.assertRaisesRegex(BridgeError, "invalid_path"):
            self.parse()

    def test_external_automatic_inference_only(self):
        for extra in ({"inputs": []}, {"dimensions": {}}, {"training": {}}, {"positional": True},
                      {"constants": {"input_ids": 3}}):
            with self.subTest(extra=extra), self.assertRaisesRegex(BridgeError, "invalid_processor"):
                self.parse(**extra)
        self.source["externalWeights"] = []
        with self.assertRaisesRegex(BridgeError, "invalid_processor"):
            self.parse()
        self.source["kind"] = "diffusers"
        with self.assertRaisesRegex(BridgeError, "invalid_processor"):
            self.parse()

    def test_refuse_unknown_private_fields_and_bad_vectors(self):
        request = self.parse()
        proof = {"className": "Tokenizer", "sha256": request.source.processor.sha256}
        ports = ["input_ids", "attention_mask"]
        manifest = {"capture": {"processor": proof}, "dimensions": {"sequence": {"min": 1, "max": 8}},
                    "inputs": [{"name": p, "dtype": "int64", "shape": ["batch", "sequence"]} for p in ports]}
        vectors = {"input_ids": [2, 1, 3], "attention_mask": [1, 1, 1]}
        reply = proof | {"tokens": vectors, "length": 3, "truncated": False}
        self.assertEqual(verified_reply(request, manifest, reply), {"processor": reply})
        for bad in ({"text": "secret"}, {"truncated": 1}, {"sha256": "b" * 64}, {"length": 4},
                    {"tokens": vectors | {"attention_mask": [1, 2, 1]}},
                    {"tokens": vectors | {"input_ids": [-1, 0, 0]}},
                    {"tokens": vectors | {"unexpected": [1, 1, 1]}}):
            with self.subTest(key=next(iter(bad))), self.assertRaisesRegex(BridgeError, "invalid_result"):
                verified_reply(request, manifest, reply | bad)

    def test_long_private_reply_fits_the_host_boundary(self):
        self.options["maxLength"] = 4096
        request = self.parse()
        proof = {"className": "Tokenizer", "sha256": request.source.processor.sha256}
        tokens = {"input_ids": [2**31 - 1] * 4096, "attention_mask": [1] * 4096,
                  "token_type_ids": [2**31 - 1] * 4096}
        manifest = {"capture": {"processor": proof}, "dimensions": {"sequence": {"min": 1, "max": 4096}},
                    "inputs": [{"name": p, "dtype": "int64", "shape": ["batch", "sequence"]} for p in tokens]}
        reply = proof | {"tokens": tokens, "length": 4096, "truncated": True}
        result = {"ok": True, "manifest": "manifest.json", "model": "model.onnx"}
        result.update(verified_reply(request, manifest, reply))
        self.assertLessEqual(len(json.dumps(result, separators=(",", ":")).encode("utf-8")), 131072)


if __name__ == "__main__":
    unittest.main()
