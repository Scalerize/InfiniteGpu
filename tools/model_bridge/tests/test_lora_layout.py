"""Parity of local, non-PEFT LoRA files, including row projections and strict refusal."""

from __future__ import annotations

import copy
import dataclasses
import json
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from adapter_fixtures import attach_payload, examples
from raw_adapter_fixtures import ATTENTION, NAME, PREFIX, create
from fixtures import save
from test_adapters import complete
from test_interop import capture
from interop import compare, session
from engine.adapters import _targets
from engine.contract import BridgeError, Limits, read_request
from engine.weights import inspect_source

import numpy as np
import torch
from safetensors.torch import load_file


class LayoutTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        torch.set_num_threads(1)

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve() / "adapted"
        self.path = self.root / "request.json"

    def _parity(self, projected):
        model = create(self.root, projected=projected, complete=True)
        request = json.loads(self.path.read_text())
        archive = load_file(self.root / "reference-adapter" / NAME)
        for data, external in ((request, True), (complete(request), False)):
            with self.subTest(external=external):
                save(self.path, data)
                directory = "external" if external else "embedded"
                out = self.root / directory
                report = capture(self.root, directory)
                adapter, = report["source"]["adapters"]
                if projected:
                    self.assertEqual(len(adapter["targets"]), 4)
                    self.assertEqual({t["rows"]["start"] for t in adapter["targets"]}, {0, 8, 16})
                else:
                    q, v = adapter["targets"]
                    self.assertEqual([q["rank"], v["rank"]], [3, 2])
                    self.assertAlmostEqual(q["factor"], .625 * 4 / 3)
                    self.assertAlmostEqual(v["factor"], .625 * 8 / 2)
                if external:
                    weights = [x for x in report["externalWeights"] if x["file"] == "adapter-00000.safetensors"]
                    self.assertEqual({k for k in archive if not k.endswith(".alpha")}, {x["name"] for x in weights})
                    self.assertEqual(len(weights), 4)
                    for w in weights:
                        self.assertEqual(w["shape"], list(archive[w["name"]].shape))
                    attach_payload(self.root, out)
                else:
                    self.assertEqual(report["externalWeights"], [])
                engine, _ = session(out)
                for batch in (1, 2, 5):
                    values = examples(batch)
                    with torch.no_grad():
                        expected = model(**values).logits.numpy()
                    if batch == 2:
                        self.assertGreater(np.max(np.abs(expected - np.load(self.root / "base-logits.npy"))), 1e-6)
                    compare(engine, {k: v.numpy() for k, v in values.items()}, {"logits": expected}, atol=1e-7)

    def test_scalars_and_different_ranks(self):
        self._parity(False)

    def test_interleaved_projections_and_swapped_halves(self):
        self._parity(True)

    def test_explicit_baked_scale_and_consistent_alpha(self):
        modules = dict(create(self.root, complete=True).named_modules())
        payload = json.loads(self.path.read_text())
        save(self.path, complete(payload))
        source = read_request(self.path, None, True).source
        state, = inspect_source(source, Limits()).adapters
        config = state.config
        first = PREFIX + ATTENTION + "query.alpha"
        scalars = config["scalars"]
        self.assertEqual(len(_targets(state, source, modules)), 2)
        for value in (0, -1, True, 8, float("inf"), float("nan"), 4.00000000001):
            with self.subTest(value=value), self.assertRaisesRegex(BridgeError, "invalid_adapter"):
                _targets(dataclasses.replace(state, config=config | {"scalars": scalars | {first: value}}),
                         source, modules)
        for patch in ({"version": True}, {"scaling": "baked"}, {"prefix": ".*"},
                      {"alpha": 2}, {"scalars": {}}, {"scalars": scalars | {"other": 1}},
                      {"projections": None}, {"target_modules": ["query"]}):
            with self.subTest(patch=patch), self.assertRaisesRegex(BridgeError, "invalid_adapter"):
                _targets(dataclasses.replace(state, config=config | patch), source, modules)
        bare = {k: v for k, v in state.weights.items() if not k.endswith(".alpha")}
        baked = {"version": 1, "format": "lora", "prefix": PREFIX, "scaling": "baked"}
        plan = _targets(dataclasses.replace(state, config=baked, weights=bare), source, modules)
        self.assertEqual([v.factor for v in plan], [.625, .625])
        k = next(iter(bare))
        bad = {name: v for name, v in bare.items() if name != k}
        for weights in (bad, bare | {"other": bare[k]}, bare | {k: dataclasses.replace(bare[k], shape=(1, 99))}):
            with self.assertRaisesRegex(BridgeError, "invalid_adapter"):
                _targets(dataclasses.replace(state, config=baked, weights=weights), source, modules)

    def test_refuse_unknown_paths_duplicate_targets_and_invalid_row_plans(self):
        modules = dict(create(self.root, projected=True).named_modules())
        source = read_request(self.path, None, True).source
        state, = inspect_source(source, Limits()).adapters
        for changes in ({"reshape": [2, 3, 5]}, {"transpose": [0, 0, 2]}, {"chunks": [0, 0]},
                        {"chunks": [1, 0, 2, 3, 4]}, {"source": "not_a_target"}, {"targets": ["unknown"]},
                        {"targets": [ATTENTION + "key"] * 3}, {"targets": [ATTENTION + "query"]},
                        {"eval": "untrusted"}):
            plan = copy.deepcopy(state.config)
            plan["projections"][0].update(changes)
            with self.subTest(changes=changes), self.assertRaisesRegex(BridgeError, "invalid_adapter"):
                _targets(dataclasses.replace(state, config=plan), source, modules)


if __name__ == "__main__":
    unittest.main()
