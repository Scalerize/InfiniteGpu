"""Differential and refusal cases for local PEFT and matched external blobs."""

from __future__ import annotations

import copy
import dataclasses
import json
import math
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from adapter_fixtures import attach_payload, create, examples
import numpy as np
import torch
from safetensors.torch import load_file, save_file

from engine.adapters import _targets
from engine.contract import BridgeError, Limits, read_request
from engine.weights import inspect_source
from fixtures import header_snapshot, save
from interop import compare, session
from test_interop import capture


def complete(payload: dict) -> dict:
    data = copy.deepcopy(payload)
    source = data["source"]
    source.pop("externalWeights")
    source["path"] = "reference"
    adapter, = source["adapters"]
    adapter.pop("externalWeights")
    adapter["path"] = "reference-adapter"
    return data


class AdapterTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        torch.set_num_threads(1)

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve() / "adapted"
        self.path = self.root / "request.json"

    def test_exact_checkpoint_keys_ranks_and_coefficients(self):
        model = create(self.root)
        request = json.loads(self.path.read_text())
        for data, external in ((request, True), (complete(request), False)):
            with self.subTest(external=external):
                save(self.path, data)
                directory = "external" if external else "embedded"
                out = self.root / directory
                manifest = capture(self.root, directory)
                adapter, = manifest["source"]["adapters"]
                self.assertEqual(adapter["revision"], "5" * 40)
                self.assertTrue(adapter["rankStabilized"])
                q, v = adapter["targets"]
                self.assertEqual((q["rank"], v["rank"]), (3, 2))
                self.assertAlmostEqual(q["factor"], .625 * 4 / math.sqrt(3))
                self.assertAlmostEqual(v["factor"], .625 * 8 / math.sqrt(2))
                if external:
                    weights = [x for x in manifest["externalWeights"] if x["file"] == "adapter-00000.safetensors"]
                    self.assertEqual({q["a"], q["b"], v["a"], v["b"]}, {x["name"] for x in weights})
                    files = [self.root / name / f"{prefix}-00000.safetensors"
                             for name, prefix in (("adapter-00000", "adapter"), ("snapshot", "state"))]
                    self.assertEqual(sum(f.stat().st_size for f in files), manifest["source"]["headerBytes"])
                    attach_payload(self.root, out)
                else:
                    self.assertFalse(manifest["externalWeights"])
                engine, _ = session(out)
                for batch in (1, 2, 3, 7):
                    values = examples(batch)
                    with torch.no_grad():
                        expected = model(**values).logits.numpy()
                    if batch == 2:
                        self.assertGreater(np.max(np.abs(expected - np.load(self.root / "base-logits.npy"))), 1e-6)
                    compare(engine, {k: v.numpy() for k, v in values.items()}, {"logits": expected})

    def test_disjoint_adapters_with_a_negative_scale(self):
        model = create(self.root, scale=-1.375, rank_stabilized=False)
        request = json.loads(self.path.read_text())
        source = request["source"]
        template, = source.pop("adapters")
        source["adapters"] = []
        original = self.root / "reference-adapter"
        config = json.loads((original / "adapter_config.json").read_text())
        weights = load_file(original / "adapter_model.safetensors")
        payloads = {}
        for i, leaf in enumerate(("query", "value")):
            directory = self.root / f"part-{i}"
            directory.mkdir()
            fragment = config | {"target_modules": [leaf]}
            for key in ("alpha_pattern", "rank_pattern"):
                fragment[key] = {k: v for k, v in fragment[key].items() if k == leaf}
            save(directory / "adapter_config.json", fragment)
            part = {k: v for k, v in weights.items() if f".{leaf}." in k}
            file = directory / "adapter_model.safetensors"
            save_file(part, file)
            header = self.root / f"partial-{i}"
            entries = header_snapshot(directory, header, "adapter_config.json", prefix=f"block{i}")
            source["adapters"].append(template | {"path": header.name, "externalWeights": entries})
            payloads[entries[0]["file"]] = file
        save(self.path, request)
        meta = capture(self.root, "out")
        self.assertEqual(len(meta["source"]["adapters"]), 2)
        out = self.root / "out"
        for name, path in payloads.items():
            (out / name).write_bytes(path.read_bytes())
        (out / "state-00000.safetensors").write_bytes((self.root / "reference/model.safetensors").read_bytes())
        engine, _ = session(out)
        values = examples(3)
        with torch.no_grad():
            expected = model(**values).logits.numpy()
        compare(engine, {k: v.numpy() for k, v in values.items()}, {"logits": expected}, atol=1e-7)

    def test_refuse_partial_pairs_unrelated_keys_and_ambiguous_interpretations(self):
        create(self.root)
        from transformers import AutoModelForSequenceClassification

        base = AutoModelForSequenceClassification.from_pretrained(
            self.root / "reference", local_files_only=True, use_safetensors=True)
        modules = dict(base.named_modules())
        source = read_request(self.path, None, True).source
        state, = inspect_source(source, Limits()).adapters
        self.assertEqual(2, len(_targets(state, source, modules)))
        for patch in (
            {"target_modules": ".*"}, {"target_modules": ["unknown"]}, {"target_modules": ["query"]},
            {"use_dora": True}, {"bias": "all"}, {"modules_to_save": ["classifier"]},
            {"revision": "9" * 40}, {"lora_alpha": -2}, {"r": 0}, {"lora_dropout": 1.01},
            {"rank_pattern": []}, {"rank_pattern": {"query": 2}}, {"rank_pattern": {"query": 3.0}},
            {"alpha_pattern": {"value": 4, "self.value": 4}}, {"fan_in_fan_out": True},
        ):
            with self.subTest(patch=patch), self.assertRaisesRegex(BridgeError, "invalid_adapter|unsupported_adapter"):
                _targets(dataclasses.replace(state, config=state.config | patch), source, modules)
        key = next(iter(state.weights))
        rest = {k: v for k, v in state.weights.items() if k != key}
        item = state.weights[key]
        for weights in (rest, rest | {"unknown.weight": item}, rest | {key: dataclasses.replace(item, dtype="bool")},
                        rest | {key: dataclasses.replace(item, shape=(1, 1))}):
            with self.subTest(case=list(weights)), self.assertRaisesRegex(BridgeError, "invalid_adapter"):
                _targets(dataclasses.replace(state, weights=weights), source, modules)

    def test_reject_conflicting_paths_and_numeric_overflow_before_import(self):
        create(self.root)
        payload = json.loads(self.path.read_text())
        original, = payload["source"]["adapters"]
        for patch in ({"path": "snapshot"}, {"path": "../bad"}, {"scale": 4e38}, {"scale": True},
                      {"revision": "main"}, {"externalWeights": []}):
            payload["source"]["adapters"] = [original | patch]
            save(self.path, payload)
            with self.subTest(patch=patch), self.assertRaises(BridgeError):
                read_request(self.path, None, True)
        payload["source"]["adapters"] = [original, original.copy()]
        save(self.path, payload)
        with self.assertRaisesRegex(BridgeError, "invalid_adapter"):
            read_request(self.path, None, True)


if __name__ == "__main__":
    unittest.main()
