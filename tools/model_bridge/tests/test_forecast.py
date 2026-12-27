"""Library prediction heads and strictly structural upgrades of older archives."""

from __future__ import annotations

import hashlib
import inspect
import json
import sys
import tempfile
import unittest
from dataclasses import replace
from pathlib import Path
from unittest.mock import patch

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import numpy as np
from onnx import ModelProto, TensorProto
import torch

from engine import checkpoint_profiles, time_series, timesfm_original
from engine.contract import BridgeError, Limits, read_request
from engine.weights import inspect_source
from forecast_fixtures import MANUAL_CONTEXT, generate, model_for, prepare
from forecast_headers import verify as verify_headers


class ForecastTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        torch.set_num_threads(1)

    def setUp(self):
        scope = tempfile.TemporaryDirectory()
        self.addCleanup(scope.cleanup)
        self.root = Path(scope.name).resolve()

    def compare(self, name):
        proof, errors = generate(self.root / name, name)
        self.assertGreaterEqual(len(errors), 3)
        self.assertLess(max(max(row.values()) for row in errors), 1e-4)
        return proof

    def test_historical_and_standard_sequence_checkpoints_have_the_same_forecast(self):
        original = self.compare("original")
        standard = self.compare("sequence")
        self.assertEqual(original["inputs"], standard["inputs"])
        self.assertEqual(original["outputs"], standard["outputs"])
        self.assertEqual(original["dimensions"], standard["dimensions"])
        self.assertEqual(original["dimensions"]["steps"]["min"], 1)
        self.assertNotIn("checkpointConversion", standard["source"])
        self.assertNotIn("weightConversions", standard["capture"])
        self.assertNotEqual(original["source"]["sha256"], standard["source"]["sha256"])
        for path in (self.root / "original").rglob("*.npy"):
            other = self.root / "sequence" / path.relative_to(self.root / "original")
            np.testing.assert_array_equal(np.load(path, allow_pickle=False), np.load(other, allow_pickle=False))

    def test_tensor_forecast_on_an_attention_model(self):
        proof = self.compare("tensor")
        self.assertEqual(proof["inputs"][0]["shape"], ["batch", 16, 2])
        self.assertEqual(proof["outputs"][0]["shape"], ["batch", 4, 2])

    def test_explicit_forecast_preserves_a_shorter_context_and_history_bounds(self):
        proof = self.compare("manual")
        self.assertEqual(proof["dimensions"], {"steps": {"min": 1, "max": MANUAL_CONTEXT - 1}})
        self.assertEqual(proof["capture"]["timeSeries"]["context"], MANUAL_CONTEXT)
        path = self.root / "manual" / "request.json"
        request = read_request(path, None, True)
        upgrade = checkpoint_profiles.select(request.source, inspect_source(request.source, Limits()).external)
        checked = upgrade.profile.manual_signature(upgrade.config, request, Limits())
        self.assertEqual(replace(checked, forecast=None), request)
        self.assertEqual(checked.dimensions["steps"].example, 17)
        for field in ({"output_paths": {"mean_predictions": "full_predictions"}},
                      {"outputs": tuple(reversed(request.outputs))},
                      {"dimensions": {"steps": replace(request.dimensions["steps"], minimum=2)}},
                      {"dimensions": {"steps": replace(request.dimensions["steps"], maximum=32)}},
                      {"inputs": (replace(request.inputs[0], dtype="float16"),)},
                      {"input_tree": None},
                      {"constants": {}},
                      {"constants": {"forecast_context_len": 29}},
                      {"constants": {"forecast_context_len": 64}},
                      {"constants": {"forecast_context_len": 32, "return_dict": True}}):
            with self.subTest(field=field), self.assertRaisesRegex(BridgeError, "invalid_forecast"):
                upgrade.profile.manual_signature(upgrade.config, replace(request, **field), Limits())
        ports = [entry | {"dtype": "float16"} for entry in proof["outputs"]]
        with self.assertRaisesRegex(BridgeError, "shape_mismatch"):
            time_series.evidence(checked.forecast, ports, "float32")

        # A rehashed graph with a different physical byte interval must fail
        # the independent check, even when the report still has the right key.
        out = path.parent / "out"
        graph = ModelProto.FromString((out / "model.onnx").read_bytes())
        weight = next(v for v in graph.graph.initializer if v.data_location == TensorProto.EXTERNAL)
        offset = next(p for p in weight.external_data if p.key == "offset")
        offset.value = str(int(offset.value) + 1)
        raw = graph.SerializeToString(deterministic=True)
        proof["graph"].update(sha256=hashlib.sha256(raw).hexdigest(), bytes=len(raw))
        (out / "model.onnx").write_bytes(raw)
        (out / "manifest.json").write_text(json.dumps(proof), encoding="utf-8")
        with self.assertRaises(AssertionError):
            verify_headers(path.parent)

    def test_tensor_forecast_on_a_mixer(self):
        proof = self.compare("mixer")
        self.assertEqual(proof["inputs"][0]["shape"], ["batch", 12, 1])
        self.assertEqual(proof["outputs"][0]["shape"], ["batch", 3, 1])

    def directory(self):
        folder = self.root / "checkpoint"
        model = prepare(folder, "original")
        request = read_request(folder / "request.json", None, True)
        snapshot = inspect_source(request.source, Limits())
        return model, request, snapshot.external

    def test_reject_inconsistent_dimensions_and_quantile_horizon(self):
        _, request, weights = self.directory()
        data = json.loads((request.source.path / "config.json").read_bytes())
        for field in ("num_hidden_layers", "head_dim", "quantile_horizon_length",
                      "num_attention_heads", "hidden_size", "horizon_length", "patch_length"):
            for value in (0, data[field] + 1):
                with self.subTest(field=field, value=value), self.assertRaises(BridgeError):
                    timesfm_original.configuration(data | {field: value}, weights)

    def test_no_guessing_from_names_or_unapproved_conversion_overrides(self):
        _, request, weights = self.directory()
        with patch.object(checkpoint_profiles, "PROFILES", (timesfm_original, timesfm_original)):
            with self.assertRaisesRegex(BridgeError, "unsupported_model"):
                checkpoint_profiles.select(request.source, weights)
        with self.assertRaises(BridgeError):
            checkpoint_profiles.select(replace(request.source, entry="TimesFmModelForPrediction"), weights)
        key = "stacked_xf.0.attn.qkv_proj.weight"
        with self.assertRaisesRegex(BridgeError, "invalid_weights"):
            checkpoint_profiles.select(request.source, weights | {key: replace(weights[key], shape=(47, 16))})
        key = "stacked_xf.1.post_attn_ln.scale"
        renamed = dict(weights)
        renamed["stacked_xf.001.post_attn_ln.scale"] = renamed.pop(key)
        plan = checkpoint_profiles.select(request.source, renamed)
        with self.assertRaisesRegex(BridgeError, "invalid_weights"):
            plan.bind(model_for("sequence"))

    def test_conversion_order_is_numeric_even_for_double_digit_layer_indices(self):
        record = {"physical": 232, "logical": 272}
        reports = [{"sources": [f"stacked_xf.{i}.attn.qkv_proj.weight"],
                    "targets": [f"model.layers.{i}.self_attn.{axis}_proj.weight" for axis in "qkv"],
                    "operations": ["Chunk"]} for i in sorted(range(20), key=str)]
        timesfm_original.verify_export(record, reports)
        self.assertEqual(reports[10]["sources"], ["stacked_xf.10.attn.qkv_proj.weight"])
        reports[10]["targets"].reverse()
        with self.assertRaisesRegex(BridgeError, "invalid_weights"):
            timesfm_original.verify_export(record, reports)

    def test_distribution_or_mandatory_covariates_require_explicit_computation(self):
        _, request, _ = self.directory()
        model = model_for("tensor")
        args = inspect.signature(model.forward).parameters
        model.config.loss = "nll"
        with self.assertRaisesRegex(BridgeError, "invalid_signature"):
            time_series.inputs(model, request, Limits(), {}, args)
        model.config.loss = "mse"
        covariates = inspect.signature(lambda past_values, past_time_features, future_values=None: None).parameters
        with self.assertRaisesRegex(BridgeError, "invalid_signature"):
            time_series.inputs(model, request, Limits(), {}, covariates)


if __name__ == "__main__":
    unittest.main()
