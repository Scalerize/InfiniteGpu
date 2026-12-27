"""Tiny two-target PEFT adapter with independent library reference outputs."""

from __future__ import annotations

import os
import shutil
import sys
from pathlib import Path

os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["TRANSFORMERS_OFFLINE"] = "1"
os.environ["OMP_NUM_THREADS"] = "1"
os.environ["MKL_NUM_THREADS"] = "1"

import numpy as np
import torch

sys.path.insert(0, str(Path(__file__).resolve().parent))
from fixtures import expected, header_snapshot, save


def examples(batch: int) -> dict:
    tokens = torch.arange(batch * 5).reshape(batch, 5) % 31
    return {"input_ids": tokens, "attention_mask": (tokens != 0).long()}


def create(root: Path, *, rank_stabilized=True, scale=.625, dropout=.1):
    from peft import get_peft_model, LoraConfig
    from peft.tuners.lora.layer import LoraLayer
    from transformers import BertConfig, BertForSequenceClassification

    root.mkdir()
    torch.manual_seed(455)
    config = BertConfig(vocab_size=31, hidden_size=8, num_hidden_layers=1,
                        num_attention_heads=2, intermediate_size=12, max_position_embeddings=32)
    config._attn_implementation = "eager"
    model = BertForSequenceClassification(config).eval()
    model.save_pretrained(root / "reference", safe_serialization=True)
    inputs = examples(2)
    for name, value in inputs.items():
        np.save(root / f"{name}.npy", value.numpy(), allow_pickle=False)
    with torch.no_grad():
        np.save(root / "base-logits.npy", model(**inputs).logits.numpy(), allow_pickle=False)
    adapter = LoraConfig(
        r=2, lora_alpha=4, target_modules=["query", "value"], rank_pattern={"query": 3},
        alpha_pattern={"value": 8}, use_rslora=rank_stabilized, init_lora_weights=False, lora_dropout=dropout,
    )
    adapted = get_peft_model(model, adapter).eval()
    adapted.peft_config["default"].base_model_name_or_path = "offline-tests/tiny-bert"
    adapted.peft_config["default"].revision = "4" * 40
    adapted.save_pretrained(root / "reference-adapter", safe_serialization=True, save_embedding_layers=False)
    for layer in adapted.modules():
        if isinstance(layer, LoraLayer):
            layer.set_scale("default", scale)
    with torch.no_grad():
        expected(root, {"logits": adapted(**inputs).logits})
    base = header_snapshot(root / "reference", root / "snapshot")
    side = header_snapshot(root / "reference-adapter", root / "adapter-00000",
                           config="adapter_config.json", prefix="adapter")
    save(root / "request.json", {
        "version": 1, "source": {"kind": "transformers", "path": "snapshot", "task": "text-classification",
                                 "revision": "4" * 40, "externalWeights": base,
                                 "adapters": [{"path": "adapter-00000", "scale": scale,
                                               "revision": "5" * 40, "externalWeights": side}]},
    })
    return adapted


def attach_payload(root: Path, out: Path) -> None:
    for folder, alias in (("reference", "state"), ("reference-adapter", "adapter")):
        for i, file in enumerate(sorted((root / folder).glob("*.safetensors"))):
            shutil.copyfile(file, out / f"{alias}-{i:05d}.safetensors")


if __name__ == "__main__":
    create(Path(sys.argv[1]).resolve())
