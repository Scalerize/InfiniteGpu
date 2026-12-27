"""Tiny checkpoints serialized in the authors' older layouts, generated offline."""

from __future__ import annotations

import os
import sys
from pathlib import Path

os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["TRANSFORMERS_OFFLINE"] = "1"
os.environ["OMP_NUM_THREADS"] = "1"
os.environ["MKL_NUM_THREADS"] = "1"
HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import numpy as np
import torch
from safetensors.torch import save_file

from fixtures import expected, header_snapshot, save
from interop import compare, session
from library_fixtures import attach_payload


def pack_qkv(weights: dict, layer: str):
    tensors = [weights.pop(layer + f"self_attn.{k}_proj.weight") for k in ("q", "k", "v")]
    weights[layer + "attn.Wqkv.weight"] = torch.cat(tensors, dim=0)


def _layout(kind: str):
    torch.manual_seed(139)
    common = dict(vocab_size=43, hidden_size=8,
                  num_attention_heads=2, intermediate_size=12, max_position_embeddings=32)
    if kind == "chunk":
        from transformers import NomicBertConfig, NomicBertForSequenceClassification

        config = NomicBertConfig(num_hidden_layers=2, num_labels=3, **common)
        config._attn_implementation = "eager"
        model = NomicBertForSequenceClassification(config).eval()
        weights = dict(model.state_dict())
        for i in range(config.num_hidden_layers):
            pack_qkv(weights, f"nomic_bert.layers.{i}.")
    elif kind == "merge":
        from transformers import MixtralConfig, MixtralModel

        config = MixtralConfig(num_hidden_layers=1, num_key_value_heads=1, use_cache=False, num_local_experts=12,
                               num_experts_per_tok=2, **common)
        config._attn_implementation = "eager"
        config._experts_implementation = "eager"
        model = MixtralModel(config).eval()
        weights = dict(model.state_dict())
        gate, up = weights.pop("layers.0.mlp.experts.gate_up_proj").chunk(2, dim=1)
        down = weights.pop("layers.0.mlp.experts.down_proj")
        for i in range(config.num_local_experts):
            for slot, block in ((1, gate), (2, down), (3, up)):
                weights[f"layers.0.block_sparse_moe.experts.{i}.w{slot}.weight"] = block[i].clone()
    elif kind == "transpose":
        from transformers import Qwen3VLMoeConfig, Qwen3VLMoeModel

        text = {**common, "hidden_size": 12, "head_dim": 6, "num_key_value_heads": 1,
                "num_hidden_layers": 1, "num_experts_per_tok": 2, "num_experts": 4,
                "moe_intermediate_size": 8, "use_cache": False,
                "rope_parameters": {"rope_type": "default", "rope_theta": 10000., "mrope_section": [1, 1, 1]}}
        vision = dict(depth=1, hidden_size=8, intermediate_size=12, num_heads=2,
                      patch_size=2, spatial_merge_size=2, temporal_patch_size=2,
                      out_hidden_size=12, num_position_embeddings=16, deepstack_visual_indexes=[])
        config = Qwen3VLMoeConfig(text_config=text, vision_config=vision)
        config._attn_implementation = "eager"
        config._experts_implementation = "eager"
        model = Qwen3VLMoeModel(config).eval()
        weights = dict(model.state_dict())
        for proj in ("gate_up_proj", "down_proj"):
            key = "language_model.layers.0.mlp.experts." + proj
            weights[key] = weights[key].transpose(1, 2).contiguous()
    else:
        raise ValueError(kind)
    return model, weights


def examples(batch=2, sequence=4):
    ids = torch.arange(1, batch * sequence + 1).view(batch, sequence) % 43
    mask = torch.ones_like(ids)
    if sequence > 1:
        mask[0, -1] = 0
    return {"input_ids": ids, "attention_mask": mask}


def reference(model, inputs: dict) -> dict:
    with torch.no_grad():
        return {key: value for key, value in model(**inputs).items() if isinstance(value, torch.Tensor)}


def make(root: Path, kind: str):
    root.mkdir()
    model, weights = _layout(kind)
    local = root / "reference"
    model.config.architectures = [type(model).__name__]
    model.config.save_pretrained(local)
    # Interleave the physical shards. A file traversal or a lexical sort would
    # permute the experts numbered 10 and 11 relative to the expert numbered 2.
    mapping = {}
    for i in range(2):
        shard = f"model-{i}.safetensors"
        keys = sorted(weights)[i::2]
        save_file({key: weights[key] for key in keys}, local / shard)
        mapping.update(dict.fromkeys(keys, shard))
    save(local / "model.safetensors.index.json", {
        "metadata": {"total_size": sum(t.numel() * t.element_size() for t in weights.values())},
        "weight_map": mapping,
    })
    headers = header_snapshot(local, root / "snapshot")
    save(root / "request.json", {
        "version": 1, "source": {"kind": "transformers", "path": "snapshot", "revision": "c" * 40,
                                 "externalWeights": headers}
    })
    inputs = examples()
    for name, value in inputs.items():
        np.save(root / f"{name}.npy", value.numpy(), allow_pickle=False)
    expected(root, reference(model, inputs))
    return model, weights


def generate(root: Path, kind: str):
    from test_interop import capture

    model, weights = make(root, kind)
    report = capture(root, "out")
    attach_payload(root)
    engine, _ = session(root / "out")
    errors = []
    for batch, sequence in ((2, 4), (1, 1), (3, 7)):
        inputs = examples(batch, sequence)
        values = {k: v.numpy() for k, v in inputs.items()}
        outputs = {k: v.numpy() for k, v in reference(model, inputs).items()}
        errors.append(compare(engine, values, outputs))
    save(root / "parity.json", errors)
    return model, weights, report


if __name__ == "__main__":
    root = Path(sys.argv[1]).resolve()
    root.mkdir(exist_ok=True, parents=True)
    for kind in (sys.argv[2:] or ("chunk", "merge", "transpose")):
        generate(root / f"conversion-{kind}", kind)
