"""Tiny checkpoint and configless SafeTensors with independent dense reference weights."""

from __future__ import annotations

import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from adapter_fixtures import examples
from fixtures import expected, header_snapshot, save

import numpy as np
import torch
from safetensors.torch import save_file


PREFIX = "diffusion_model."
ATTENTION = "bert.encoder.layer.0.attention.self."
SCALE = .625
NAME = "tuned-variable.safetensors"


def create(root: Path, projected=False, *, complete=False):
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

    tensors, scalars, projections = {}, {}, []
    layout = {"version": 1, "format": "lora", "prefix": PREFIX, "scaling": "alphaOverRank"}

    def factors(path, rank, rows, alpha, suffixes):
        a = torch.randn(rank, 8) * .5
        b = torch.randn(rows, rank) * .5
        tensors[PREFIX + path + suffixes[0]] = a
        tensors[PREFIX + path + suffixes[1]] = b
        if not projected:
            name = PREFIX + path + ".alpha"
            tensors[name] = torch.tensor(alpha, dtype=torch.float32)
            scalars[name] = alpha
        return (b @ a) * (SCALE * alpha / rank)

    with torch.no_grad():
        if not projected:
            for leaf, rank, alpha in (("query", 3, 4), ("value", 2, 8)):
                path = ATTENTION + leaf
                delta = factors(path, rank, 8, alpha, (".lora_A.weight", ".lora_B.weight"))
                model.get_submodule(path).weight.add_(delta)
            layout["scalars"] = dict(sorted(scalars.items()))
        else:
            # Two heads, three projections each. Use explicit row lists on
            # the already multiplied delta as a separate dense oracle.
            layout["alpha"] = 6
            qkv = factors("packed", 3, 24, 6, (".lora.down.weight", ".lora.up.weight"))
            targets = [ATTENTION + leaf for leaf in ("query", "key", "value")]
            for index, name in enumerate(targets):
                rows = [head * 12 + index * 4 + j for head in range(2) for j in range(4)]
                model.get_submodule(name).weight.add_(qkv[rows])
            projections.append({"source": "packed", "targets": targets,
                                "reshape": [2, 3, 4], "transpose": [1, 0, 2]})
            pair = factors("paired", 2, 12, 6, (".lora_down.weight", ".lora_up.weight"))
            dense = "bert.encoder.layer.0.intermediate.dense"
            model.get_submodule(dense).weight.add_(pair.roll(6, dims=0))
            projections.append({"source": "paired", "targets": [dense], "chunks": [1, 0]})
            layout["projections"] = projections
        expected(root, {"logits": model(**inputs).logits})

    side = root / "reference-adapter"
    side.mkdir()
    save_file(tensors, side / NAME)
    base = header_snapshot(root / "reference", root / "snapshot")
    alias = root / "adapter-00000"
    headers = header_snapshot(side, alias, config=None, prefix="adapter")
    raw = json.dumps(layout, separators=(",", ":"), allow_nan=False).encode("utf-8")
    (alias / "adapter_config.json").write_bytes(raw)
    if complete:
        (side / "adapter_config.json").write_bytes(raw)
    save(root / "request.json", {
        "version": 1, "source": {"kind": "transformers", "path": "snapshot", "task": "text-classification",
                                 "revision": "4" * 40, "externalWeights": base,
                                 "adapters": [{"path": "adapter-00000", "scale": SCALE,
                                               "revision": "5" * 40, "externalWeights": headers}]},
    })
    return model


if __name__ == "__main__":
    create(Path(sys.argv[1]).resolve(), projected="--projected" in sys.argv)
