"""Decoder state boundary checks with no ML runtime, model files or checkpoint data."""

from __future__ import annotations

import hashlib
import json
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from engine.cache_contract import MAX_LAYERS, validate_model, validate_outputs
from engine.contract import BridgeError, Limits, read_request
from engine.ports import check_ports
from engine.structured_inputs import arguments
from structured_signatures import decoder


class CacheContractTests(unittest.TestCase):
    def setUp(self):
        scope = tempfile.TemporaryDirectory()
        self.addCleanup(scope.cleanup)
        self.root = Path(scope.name).resolve()
        snapshot = self.root / "snapshot"
        snapshot.mkdir()
        (snapshot / "state-00000.safetensors").write_bytes(b"header")
        self.headers = [{"file": "state-00000.safetensors", "bytes": 1820}]

    def parse(self, payload, digest=None):
        file = self.root / "request.json"
        file.write_text(json.dumps(payload), encoding="utf-8")
        return read_request(file, digest, True)

    def test_pairs_and_outputs_link_every_tensor(self):
        for kind in ("static", "dynamic"):
            payload = decoder(kind, self.headers)
            request = self.parse(payload)
            external = {item.name: object() for item in request.inputs}
            args, kwargs = arguments(request.input_tree, external)
            self.assertEqual(args, ())
            self.assertEqual(kwargs["past_key_values"], ((external["k0"], external["v0"]),
                                                         (external["k1"], external["v1"])))
            outputs = [{"name": "logits", "dtype": "float32", "shape": ["batch", 1, 31]}]
            for name in request.outputs[1:]:
                outputs.append({"name": name, "dtype": "float32",
                                "shape": ["batch", 2, 16 if kind == "static" else "context", 4]})
            validate_outputs(request, outputs)
            outputs[3]["shape"][2] = "past"
            with self.assertRaisesRegex(BridgeError, "shape_mismatch"):
                validate_outputs(request, outputs)

    def test_port_limits_include_each_present_and_previous_tensor(self):
        self.assertEqual(MAX_LAYERS, 63)
        for layers in (1, 63):
            request = self.parse(decoder("static", self.headers, count=layers))
            self.assertEqual(len(request.inputs), 2 + 2 * layers)
            self.assertEqual(len(request.outputs), 1 + 2 * layers)
            check_ports([item.value() for item in request.inputs], [{"name": k} for k in request.outputs])
        for layers in (0, 64):
            with self.assertRaises(BridgeError):
                self.parse(decoder("static", self.headers, count=layers))

    def test_paths_and_ports_are_exhaustive(self):
        for action in (lambda d: d["outputPaths"].pop("presentV1"),
                       lambda d: d["outputPaths"].update(presentK0="past_key_values.1.1"),
                       lambda d: d["outputs"].remove("logits"),
                       lambda d: d["constants"].update(use_cache=1),
                       lambda d: d["constants"].update(position_ids=42),
                       lambda d: d["inputs"][3].update(dtype="float16"),
                       lambda d: d["inputs"][0].update(shape=["batch", 2]),
                       lambda d: d["inputs"][1].update(dtype="int32"),
                       lambda d: d["inputTree"].update(attention_mask={"list": ["mask"]}),
                       lambda d: d["inputTree"]["past_key_values"]["cache"].update(kind="factory"),
                       lambda d: d["inputTree"]["past_key_values"]["cache"].update(constructor="import"),
                       lambda d: d["inputTree"]["past_key_values"]["cache"]["layers"][0].append("v1"),
                       lambda d: d["source"].update(task="feature-extraction"),
                       lambda d: d["source"].pop("externalWeights"),
                       lambda d: d.update(training={"loss": "logits", "parameters": ["head.weight"]})):
            payload = decoder("static", self.headers)
            action(payload)
            with self.subTest(payload=payload), self.assertRaises(BridgeError):
                self.parse(payload)

    def test_empty_prefix_uses_cursor_zero_in_a_positive_capacity_static_cache(self):
        fixed = self.parse(decoder("static", self.headers))
        self.assertEqual(fixed.dimensions["context"].minimum - 1, 0)
        variable = decoder("dynamic", self.headers)
        variable["dimensions"]["past"]["min"] = 0
        variable["dimensions"]["context"]["min"] = 1
        with self.assertRaises(BridgeError):
            self.parse(variable)

    def test_cache_node_is_never_an_arbitrary_factory(self):
        payload = decoder("static", self.headers)
        payload["inputTree"]["record"] = payload["inputTree"].pop("past_key_values")
        with self.assertRaises(BridgeError):
            self.parse(payload)
        payload = decoder("dynamic", self.headers)
        script = b"raise AssertionError()"
        (self.root / "model.py").write_bytes(script)
        payload["source"] = {"kind": "module", "path": "model.py"}
        with self.assertRaises(BridgeError):
            self.parse(payload, hashlib.sha256(script).hexdigest())

    def test_cursor_comes_from_bounded_length(self):
        static = decoder("static", self.headers)
        static["dimensions"]["context"]["max"] += 1
        with self.assertRaises(BridgeError):
            self.parse(static)
        dynamic = decoder("dynamic", self.headers)
        dynamic.pop("relations")
        with self.assertRaises(BridgeError):
            self.parse(dynamic)
        dynamic["dimensions"]["context"].update(min=3, max=17, example=5)
        dynamic["relations"] = {"context": {"base": "past", "scale": 1, "offset": 2}}
        with self.assertRaises(BridgeError):
            self.parse(dynamic)

    @patch("engine.generation.resolve_head")
    def test_architecture_and_byte_limits_before_examples(self, resolve_head):
        config = SimpleNamespace(is_encoder_decoder=False, num_hidden_layers=2, num_attention_heads=4,
                                 num_key_value_heads=2, hidden_size=16, max_position_embeddings=32, vocab_size=31)
        config.get_text_config = lambda decoder: config
        model = SimpleNamespace(config=config)
        payload = decoder("dynamic", self.headers)
        request = self.parse(payload)
        validate_model(request, model, Limits())
        resolve_head.assert_called_once_with(config, "text-generation", type(model).__name__)
        for key, value in (("num_hidden_layers", 3), ("num_key_value_heads", 4),
                           ("layer_types", ["full_attention", "sliding_attention"]),
                           ("max_position_embeddings", 15), ("num_kv_shared_layers", 1),
                           ("is_encoder_decoder", True), ("head_dim", 8)):
            with self.subTest(key=key), patch.object(config, key, value, create=True), self.assertRaises(BridgeError):
                validate_model(request, model, Limits())
        payload["dimensions"]["batch"]["max"] = 1024
        large = self.parse(payload)
        for limits in (Limits(input_mib=1), Limits(output_mib=1)):
            with self.assertRaisesRegex(BridgeError, "limit_exceeded"):
                validate_model(large, model, limits)


if __name__ == "__main__":
    unittest.main()
