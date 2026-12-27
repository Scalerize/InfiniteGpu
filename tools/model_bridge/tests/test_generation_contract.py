"""Data-only checks for bounded generation and immutable tokenizer re-entry."""

from __future__ import annotations

import hashlib
import json
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from engine.contract import BridgeError, read_request
from engine.decoding import decoder_request
from engine.generation import _settings, verify_result
from engine.text_processor import _metadata


class GenerationContractTests(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.root = root = Path(work.name).resolve()
        self.file = root / "request.json"
        processor, snapshot = root / "processor", root / "snapshot"
        processor.mkdir()
        snapshot.mkdir()
        (processor / "tokenizer.json").write_bytes(b"{}")
        body = b'{"model_type":"sample"}'
        (snapshot / "config.json").write_bytes(body)
        self.headers = snapshot / "state-00000.safetensors"
        self.decode = {
            "className": "Tokenizer", "sha256": _metadata(processor)[0], "tokenIds": [3, 5],
            "configSha256": hashlib.sha256(body).hexdigest(),
        }

    def encode(self, task="auto", options=None, **extra):
        self.headers.write_bytes(b"header")
        processor = {"text": "test", "generation": {"maxNewTokens": 1}}
        processor.update(options or {})
        source = {"kind": "transformers", "path": "snapshot", "revision": "b" * 40, "task": task,
                  "externalWeights": [{"file": self.headers.name, "bytes": 90}], "processor": processor}
        self.file.write_text(json.dumps({"version": 1, "source": source, **extra}))
        return read_request(self.file, None, True)

    def decode_job(self, **replace):
        self.file.write_text(json.dumps({"version": 1, "decode": self.decode | replace}))
        return decoder_request(self.file)

    def test_exact_profiles(self):
        for task in ("text-generation", "text2text-generation", "auto"):
            request = self.encode(task, {"generation": {"maxNewTokens": 128}})
            self.assertEqual(request.source.processor.max_new_tokens, 128)
        for option in (None, {}, {"do_sample": True, "maxNewTokens": 12}, *(
                {"maxNewTokens": n} for n in (False, True, 0, 129, 2.5, "12", [1], None))):
            with self.subTest(option=option), self.assertRaises(BridgeError):
                self.encode(options={"generation": option})
        for payload in ({"task": "feature-extraction"}, {"inputs": []}, {"outputs": ["logits"]},
                        {"outputPaths": {}}, {"options": {"textPair": "second"}},
                        {"training": {"loss": "loss"}}, {"constants": {"use_cache": True}}):
            with self.subTest(payload=payload), self.assertRaises(BridgeError):
                self.encode(**payload)

    def test_special_token_validation(self):
        model = SimpleNamespace(config=SimpleNamespace(is_encoder_decoder=True, decoder_start_token_id=1,
                                                       eos_token_id=[2, 2, 4], vocab_size=10),
                                get_output_embeddings=lambda: None)
        source = self.encode().source
        plan = _settings(model, None, source)
        self.assertEqual(plan["eosTokenIds"], [2, 4])
        self.assertEqual(plan["padTokenId"], 2)
        file = source.path / "generation_config.json"
        for key, value in (("eos_token_id", -1), ("pad_token_id", True), ("forced_bos_token_id", 10),
                           ("eos_token_id", [3] * 33), ("decoder_start_token_id", None),
                           ("forced_eos_token_id", [[0]]), ("custom_generate", "user/module")):
            file.write_text(json.dumps({key: value}))
            with self.subTest(key=key, value=value), self.assertRaises(BridgeError):
                _settings(model, None, source)

    def test_decode_token_and_digest_bounds(self):
        self.assertEqual(self.decode_job().tokens, [3, 5])
        for bad in (None, 1, [], [True], [-1], [1.0], [2**31], [0] * 129):
            with self.subTest(value=bad), self.assertRaises(BridgeError):
                self.decode_job(tokenIds=bad)
        for bad in ({"sha256": "0" * 64}, {"configSha256": "a" * 64}, {"custom_code": True},
                    {"className": "model.build"}):
            with self.subTest(payload=bad), self.assertRaises(BridgeError):
                self.decode_job(**bad)

    def test_worker_must_preserve_shape_and_generation_policy(self):
        source = self.encode().source
        profile = {"version": 1, "strategy": "greedy", "maxNewTokens": 1, "kind": "causal", "vocabSize": 12,
                   "padTokenId": 0, "eosTokenIds": [2], "forcedEosTokenIds": []}
        manifest = {"capture": {"generation": profile}, "source": {"task": "text-generation"},
                    "graph": {"operators": {"Loop": 1}}, "outputs": [
                        {"name": "generated_ids", "role": "output", "dtype": "int64", "shape": ["batch", 1]},
                        {"name": "generated_length", "role": "output", "dtype": "int64", "shape": ["batch"]}]}
        reply = {"tokens": {"attention_mask": [1]}}
        verify_result(source, manifest, reply)
        for invalid in ({"maxNewTokens": 2}, {"kind": "seq2seq"}, {"padTokenId": -1}, {"eosTokenIds": [99]},
                        {"strategy": "sample"}, {"forcedEosTokenIds": [3, 3]}, {"untrusted": True}):
            manifest["capture"]["generation"] = profile | invalid
            with self.subTest(invalid=invalid), self.assertRaises(BridgeError):
                verify_result(source, manifest, reply)
        manifest["capture"]["generation"] = profile
        manifest["outputs"][0]["shape"] = ["batch", 2]
        with self.assertRaises(BridgeError):
            verify_result(source, manifest, reply)

    def test_decode_denies_undeclared_files(self):
        for file in (self.headers, self.root / "model.py", self.root / "processor" / "extra.bin"):
            file.write_bytes(b"ignored")
            with self.assertRaises(BridgeError):
                self.decode_job()
            file.unlink()

    def test_decode_refuses_remote_configuration_even_when_hash_matches(self):
        file = self.root / "snapshot" / "config.json"
        file.write_bytes(b'{"model_type":"remote","auto_map":{"AutoConfig":"local.Config"}}')
        with self.assertRaises(BridgeError):
            self.decode_job(configSha256=hashlib.sha256(file.read_bytes()).hexdigest())


if __name__ == "__main__":
    unittest.main()
