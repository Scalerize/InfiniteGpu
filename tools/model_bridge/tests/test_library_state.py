"""Legacy parameter aliases and extra pretraining heads, using only small random weights."""

from __future__ import annotations

import os
import sys
import tempfile
import unittest
from dataclasses import replace
from pathlib import Path

os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["TRANSFORMERS_OFFLINE"] = "1"
os.environ["OMP_NUM_THREADS"] = "1"
os.environ["MKL_NUM_THREADS"] = "1"
HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import numpy as np
import torch
from safetensors.torch import load_file, save_file
from transformers import BertConfig, BertForMaskedLM, BertModel, ViTConfig, ViTModel

from engine.contract import BridgeError, TaskSelectionRequired, read_request
from engine.model_registry import automatic, selected_base
from engine.library_state import reconcile
from engine.sources import _bind_external
from engine.weights import inventory
from fixtures import expected, header_snapshot, save
from interop import compare, session
from library_fixtures import attach_payload
from test_interop import capture


def make(root: Path):
    root.mkdir()
    torch.manual_seed(187)
    config = BertConfig(vocab_size=43, hidden_size=16, num_hidden_layers=2,
                        num_attention_heads=4, intermediate_size=24, max_position_embeddings=32)
    config._attn_implementation = "eager"
    model = BertForMaskedLM(config).eval()
    local = root / "reference"
    model.save_pretrained(local, safe_serialization=True)
    file = local / "model.safetensors"
    data = {k.replace("LayerNorm.bias", "LayerNorm.beta").replace("LayerNorm.weight", "LayerNorm.gamma"): v
            for k, v in load_file(file).items()}
    for name, count in (("bert.pooler.dense", 16), ("cls.seq_relationship", 2)):
        data[name + ".weight"] = torch.randn(count, 16)
        data[name + ".bias"] = torch.randn(count)
    save_file(data, file)
    headers = header_snapshot(local, root / "snapshot")
    save(root / "request.json", {
        "version": 1, "source": {"kind": "transformers", "path": "snapshot", "revision": "c" * 40,
                                 "externalWeights": headers}
    })
    inputs = {"input_ids": torch.tensor([[2, 1, 13, 0], [4, 8, 41, 12]])}
    inputs["attention_mask"] = (inputs["input_ids"] != 0).long()
    for name, value in inputs.items():
        np.save(root / f"{name}.npy", value.numpy(), allow_pickle=False)
    with torch.no_grad():
        expected(root, {"logits": model(**inputs).logits})
    return model, inputs


def generate(root: Path):
    model, inputs = make(root)
    manifest = capture(root, "out")
    attach_payload(root)
    return model, inputs, manifest


class LibraryStateTests(unittest.TestCase):
    @staticmethod
    def _backbone(root, model):
        local = root / "reference"
        local.mkdir()
        model.config.to_json_file(local / "config.json")
        prefix = model.base_model_prefix + "."
        state = {prefix + k: v for k, v in model.state_dict().items()}
        for name, value in model.named_buffers():
            if name.endswith("position_ids"):
                state[prefix + name] = value.contiguous()
        state.update({"extra_head.classifier.weight": torch.ones(3, 16),
                      "extra_head.classifier.bias": torch.zeros(3),
                      "another.decoder.weight": torch.ones(32, 16)})
        save_file(state, local / "model.safetensors")
        headers = header_snapshot(local, root / "snapshot")
        payload = {"version": 1, "source": {"kind": "transformers", "path": "snapshot",
                   "revision": "c" * 40, "externalWeights": headers}}
        save(root / "request.json", payload)
        source = read_request(root / "request.json", None, True).source
        return source, inventory(source), payload

    def test_feature_choice_is_explicit_and_graph_binds_only_the_selected_namespace(self):
        with tempfile.TemporaryDirectory() as work:
            root = Path(work).resolve()
            config = BertConfig(vocab_size=43, hidden_size=16, num_hidden_layers=1,
                                num_attention_heads=4, intermediate_size=24, max_position_embeddings=32)
            config._attn_implementation = "eager"
            model = BertModel(config).eval()
            source, weights, payload = self._backbone(root, model)
            with self.assertRaises(TaskSelectionRequired) as choice:
                automatic(source, config, [], weights)
            task = {"task": "feature-extraction", "className": type(model).__name__}
            self.assertIn(task, choice.exception.choices)
            payload["source"].update(task)
            save(root / "request.json", payload)
            report = capture(root, "out")
            self.assertTrue(report["externalWeights"])
            self.assertTrue(all(w["name"].startswith(model.base_model_prefix + ".")
                                for w in report["externalWeights"]))
            attach_payload(root)
            engine, _ = session(root / "out")
            for batch in (3, 1):
                ids = torch.arange(batch * 7).reshape(batch, 7)
                tokens = dict(input_ids=ids, attention_mask=(ids != 1).long())
                with torch.no_grad():
                    actual = model(**tokens)
                    compare(engine, {k: v.numpy() for k, v in tokens.items()},
                            {key: value.numpy() for key, value in actual.items()})

    def test_namespace_rejects_mixed_incomplete_and_injected_backbones(self):
        with tempfile.TemporaryDirectory() as work:
            config = ViTConfig(image_size=16, patch_size=4, hidden_size=16, num_hidden_layers=1,
                               num_attention_heads=4, intermediate_size=24)
            model = ViTModel(config).eval()
            _, weights, _ = self._backbone(Path(work).resolve(), model)
            prefix = model.base_model_prefix + "."
            backbone = selected_base(model, weights)
            self.assertEqual(set(backbone), set(model.state_dict()))
            self.assertIsNone(selected_base(model, backbone))
            name, tensor = next(iter(backbone.items()))
            for bad in (weights | {name: tensor}, weights | {"head.lora_A.weight": tensor},
                        weights | {prefix + "encoder.intruder": tensor},
                        {k: v for k, v in weights.items() if k != prefix + name}):
                with self.assertRaisesRegex(BridgeError, "invalid_weights"):
                    _bind_external(model, selected_base(model, bad))


    def test_graph_uses_original_physical_names(self):
        with tempfile.TemporaryDirectory() as work:
            root = Path(work).resolve() / "unknown"
            model, inputs, report = generate(root)
            names = {tensor["name"] for tensor in report["externalWeights"]}
            self.assertIn("bert.embeddings.LayerNorm.gamma", names)
            self.assertIn("bert.embeddings.LayerNorm.beta", names)
            self.assertNotIn("cls.seq_relationship.weight", names)
            self.assertNotIn("bert.pooler.dense.bias", names)
            engine, _ = session(root / "out")
            for batch in (1, 2, 4):
                data = {name: value.repeat(2, 1)[:batch] for name, value in inputs.items()}
                with torch.no_grad():
                    compare(engine, {k: v.numpy() for k, v in data.items()}, {"logits": model(**data).logits.numpy()})

    def test_no_invented_or_ambiguous_values(self):
        with tempfile.TemporaryDirectory() as work:
            root = Path(work).resolve() / "other"
            model, _ = make(root)
            source = read_request(root / "request.json", None, True).source
            weights = inventory(source)
            old = "bert.embeddings.LayerNorm.gamma"
            current = "bert.embeddings.LayerNorm.weight"
            state = model.state_dict()
            self.assertEqual(reconcile(model, weights, state)[current], weights[old])
            for bad in (weights | {current: replace(weights[old], name=current)},
                        {k: v for k, v in weights.items() if k != old},
                        {k: v for k, v in weights.items() if k != "cls.seq_relationship.bias"},
                        weights | {"bert.pooler.dense.bias": replace(weights["bert.pooler.dense.bias"], shape=(8,))},
                        weights | {"bert.embeddings.not_a_parameter": weights[old]}):
                with self.assertRaisesRegex(BridgeError, "invalid_weights"):
                    _bind_external(BertForMaskedLM(model.config), bad)


if __name__ == "__main__":
    unittest.main()
