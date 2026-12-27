"""Verify physical identity, group coverage, and CPU parity across HF layouts."""

from __future__ import annotations

import copy
import sys
import tempfile
import unittest
from dataclasses import replace
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from conversion_fixtures import generate, make

import onnx
import torch
from transformers.core_model_loading import Chunk, Transpose, WeightConverter

from engine.contract import BridgeError, read_request
from engine.library_state import reconcile, reconcile_components
from engine.sources import _bind_external
from engine.weight_conversions import trace_conversion
from engine.weights import COMPONENT_PREFIX, Weight, inventory


class ConversionTests(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.root = Path(work.name).resolve() / "miniature"

    def _inventory(self):
        return inventory(read_request(self.root / "request.json", None, True).source)

    def _verify(self, kind):
        model, weights, report = generate(self.root, kind)
        # Also compare to the native sharded-checkpoint loader. It has access
        # to both payloads while the export above saw only their headers.
        original, info = type(model).from_pretrained(
            self.root / "reference", local_files_only=True, use_safetensors=True,
            attn_implementation="eager", output_loading_info=True,
        )
        self.assertFalse(any(info.get(k) for k in ("missing_keys", "unexpected_keys", "mismatched_keys",
                                                    "conversion_errors", "error_msgs")))
        torch.testing.assert_close(model.state_dict(), original.state_dict(), rtol=0, atol=0)
        physical = self._inventory()
        # The multimodal checkpoint is complete, but this request uses its
        # language path. No image-only tensor should reach the exported graph.
        used = {k for k in weights if kind != "transpose" or not k.startswith("visual.")}
        self.assertEqual({name: physical[name].value() for name in used},
                         {w["name"]: w for w in report["externalWeights"]})
        graph = onnx.load(self.root / "out" / "model.onnx", load_external_data=False).graph
        tensors = {w.name: w for w in graph.initializer if w.external_data}
        self.assertEqual(used, set(tensors))
        for key, tensor in tensors.items():
            w = physical[key]
            self.assertEqual(tuple(tensor.dims), w.shape)
            self.assertEqual(tensor.data_type, onnx.TensorProto.FLOAT)
            self.assertEqual({entry.key: entry.value for entry in tensor.external_data},
                             {"location": w.file, "offset": str(w.offset), "length": str(w.bytes)})
            raw = (self.root / "out" / w.file).read_bytes()[w.offset:w.offset + w.bytes]
            self.assertEqual(raw, weights[key].numpy().tobytes())

        state = model.state_dict()
        bindings = reconcile(model, physical, state)
        ports = report["capture"]["weightConversions"]
        consumed, produced = set(), set()
        for conversion in ports:
            sources = conversion["sources"]
            targets = conversion["targets"]
            self.assertTrue(consumed.isdisjoint(sources) and produced.isdisjoint(targets))
            consumed.update(sources)
            produced.update(targets)
            program = bindings[targets[0]].conversion.program
            values = program(*(weights[key] for key in sources))
            for key, tensor in zip(targets, values, strict=True):
                torch.testing.assert_close(tensor, state[key], rtol=0, atol=0)
        reshaped = {k for k in weights.keys() & state.keys() if weights[k].shape != state[k].shape}
        self.assertEqual(consumed, (set(weights) - set(state)) | reshaped)
        self.assertEqual(produced, (set(state) - set(weights)) | reshaped)
        self.assertEqual(report["dimensions"]["sequence"]["max"], 32)
        return ports

    def test_chunk_packed_qkv_to_three_model_parameters(self):
        ports = self._verify("chunk")
        self.assertCountEqual(ports, [{
            "operations": ["Chunk"],
            "sources": [layer + "attn.Wqkv.weight"],
            "targets": [layer + "self_attn." + p + "_proj.weight" for p in ("q", "k", "v")],
        } for layer in ("nomic_bert.layers.0.", "nomic_bert.layers.1.")])

    def test_merge_and_concatenate_experts_in_numeric_order(self):
        ports = self._verify("merge")
        self.assertEqual(len(ports), 2)
        for group in ports:
            gate = group["targets"] == ["layers.0.mlp.experts.gate_up_proj"]
            self.assertEqual(group["operations"], ["MergeModulelist", "Concatenate"] if gate else ["MergeModulelist"])
            self.assertEqual(group["sources"], [
                f"layers.0.block_sparse_moe.experts.{expert}.w{slot}.weight"
                for slot in ((1, 3) if gate else (2,)) for expert in range(12)
            ])

    def test_transpose_keeps_original_physical_name_and_shape(self):
        model = torch.nn.Linear(3, 5, bias=False)
        model.config = None
        tensor = torch.arange(15, dtype=torch.float32).reshape(3, 5)
        raw = Weight("weight", "state-00000.safetensors", 128, 60, "float32", (3, 5))
        rule = WeightConverter("weight", "weight", operations=[Transpose(0, 1, check_dims=True)])
        state = trace_conversion(model, "weight", rule, {"weight": [("weight", raw)]}, model.state_dict())
        item = state["weight"]
        self.assertEqual(item.shape, (5, 3))
        self.assertEqual(item.conversion.sources, (raw,))
        value, = item.conversion.program(tensor)
        torch.testing.assert_close(value, tensor.t(), rtol=0, atol=0)
        canonical = replace(raw, shape=(5, 3))
        existing = trace_conversion(model, "weight", rule, {"weight": [("weight", canonical)]}, model.state_dict())
        self.assertIs(existing["weight"], canonical)

    def test_composite_text_path_uses_nested_positions_and_transposed_experts(self):
        groups = self._verify("transpose")
        self.assertEqual(len(groups), 2)
        for group in groups:
            self.assertEqual(group["operations"], ["Transpose"])
            self.assertEqual(group["sources"], group["targets"])

    def test_equal_source_names_in_distinct_components_cannot_substitute_for_each_other(self):
        model, _ = make(self.root, "chunk")
        models = torch.nn.ModuleDict({"left": model, "right": copy.deepcopy(model)})
        weights = self._inventory()
        physical = {}
        for role in models:
            for name, value in weights.items():
                key = role + "." + name
                physical[key] = replace(value, name=COMPONENT_PREFIX + key, file=role + value.file)
        bindings = reconcile_components(models, physical)
        source = ".nomic_bert.layers.0.attn.Wqkv.weight"
        target = ".nomic_bert.layers.0.self_attn.q_proj.weight"
        for role in models:
            result = bindings[role + target]
            self.assertEqual(result.name, role + target)
            self.assertEqual(result.conversion.sources, (physical[role + source],))
        missing = dict(physical)
        del missing["left" + source]
        with self.assertRaisesRegex(BridgeError, "invalid_weights"):
            _bind_external(models, missing, components=True)
        with self.assertRaisesRegex(BridgeError, "invalid_weights"):
            reconcile_components(models, missing | {"left" + source: physical["right" + source]})

    def test_bad_expert_indices_partial_blocks_precision_and_wrong_bytes_are_rejected(self):
        model, _ = make(self.root, "merge")
        weights = self._inventory()
        key = "layers.0.block_sparse_moe.experts.1.w1.weight"
        impostor = key.replace("experts.1.", "experts.51.")
        nested = key.replace("experts.1.", "experts.4.hidden.experts.1.")
        one = weights[key]
        for bad in (
            {k: v for k, v in weights.items() if k != key},
            {k: v for k, v in weights.items() if ".w3." not in k},
            {k: v for k, v in weights.items() if k != key} | {impostor: replace(one, name=impostor)},
            {k: v for k, v in weights.items() if k != key} | {nested: replace(one, name=nested)},
            weights | {key: replace(one, dtype="float16", bytes=one.bytes // 2)},
            weights | {key: replace(one, bytes=one.bytes + 1)},
            weights | {"layers.0.mlp.experts.gate_up_proj": replace(one, name="layers.0.mlp.experts.gate_up_proj")},
        ):
            with self.assertRaisesRegex(BridgeError, "invalid_weights"):
                reconcile(model, bad, model.state_dict())

    def test_reject_foreign_conversion_callbacks_before_execution(self):
        called = []

        class Unknown(Chunk):
            def convert(self, *args, **kwargs):
                called.append(True)
                return super().convert(*args, **kwargs)

        rule = WeightConverter("weight", ["q", "k", "v"], operations=[Unknown(0)])
        raw = Weight("weight", "one.safetensors", 128, 60, "float32", (3, 5))
        with self.assertRaisesRegex(BridgeError, "invalid_weights"):
            trace_conversion(None, "q", rule, {"weight": [("weight", raw)]}, {})
        self.assertFalse(called)


if __name__ == "__main__":
    unittest.main()
