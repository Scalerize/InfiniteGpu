"""Synthetic multi-stream latent inputs for an Apache-licensed Diffusers layer."""

from __future__ import annotations

import os
import shutil
import sys
from pathlib import Path

os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["DIFFUSERS_OFFLINE"] = "1"
os.environ["TRANSFORMERS_OFFLINE"] = "1"
os.environ["OMP_NUM_THREADS"] = "1"
os.environ["MKL_NUM_THREADS"] = "1"

import numpy as np
import torch

sys.path.insert(0, str(Path(__file__).resolve().parent))
from fixtures import expected, header_snapshot, save


def examples(batch=2, video=4, text=5, audio=3):
    random = torch.Generator(device="cpu").manual_seed(778)
    length = video + text + audio
    positions = torch.randn(length, 3, generator=random)
    order = torch.randperm(length, generator=random)
    tags = torch.zeros(length, dtype=torch.int64)
    tags[order[video:video + text]] = 1
    tags[order[video + text:]] = 2
    return {
        "hidden_states": torch.randn(batch, video, 8, generator=random),
        "audio_hidden_states": torch.randn(batch, audio, 3, generator=random),
        "encoder_hidden_states": torch.randn(batch, text, 7, generator=random),
        "timestep": torch.tensor([.625, 0., .25]),
        "timestep_indices": tags.clone(),
        "token_tags": tags,
        "position_ids": positions,
        "video_indices": order[:video],
        "text_indices": order[video:video + text],
        "audio_indices": order[video + text:],
    }


def create(root: Path):
    # Only the public library implementation is instantiated. Model sizes,
    # weights and latents are invented here. No Hub files or plugins.
    from diffusers import MiniMaxH3Transformer3DModel, MiniMaxH3Scheduler

    root.mkdir()
    torch.manual_seed(891)
    net = MiniMaxH3Transformer3DModel(
        num_attention_heads=2, attention_head_dim=8, hidden_size=16, num_layers=2,
        num_refiner_layers=1, ffn_dim=24, in_channels=2, audio_in_channels=3, patch_size=(1, 2, 2),
        text_dim=7, freq_dim=8, time_embed_hidden_dim=16, time_embed_dim=8, rope_freq_dim=1,
    ).eval()
    folder = root / "reference"
    sub = folder / "transformer"
    net.save_pretrained(sub, safe_serialization=True)
    for name, shift in (("scheduler", 2.), ("audio_scheduler", 1.5)):
        MiniMaxH3Scheduler(shift=shift).save_pretrained(folder / name)

    def spec(key, cls):
        pair = ["diffusers", cls]
        return [*pair, {"type_hint": pair, "pretrained_model_name_or_path": "offline-tests/synthetic-multistream",
                        "subfolder": key, "variant": None, "revision": None}]

    index = {"_class_name": "MiniMaxH3ModularPipeline", "_blocks_class_name": "MiniMaxH3Blocks",
             "transformer": spec("transformer", type(net).__name__),
             "scheduler": spec("scheduler", "MiniMaxH3Scheduler"),
             "audio_scheduler": spec("audio_scheduler", "MiniMaxH3Scheduler")}
    save(folder / "modular_model_index.json", index)
    snapshot = root / "snapshot"
    headers = header_snapshot(sub, snapshot, config=None)
    (snapshot / "transformer").mkdir()
    shutil.copyfile(sub / "config.json", snapshot / "transformer" / "config.json")
    shutil.copyfile(folder / "modular_model_index.json", snapshot / "modular_model_index.json")
    inputs = examples()
    for name, value in inputs.items():
        np.save(root / f"{name}.npy", value.numpy(), allow_pickle=False)
    with torch.no_grad():
        expected(root, dict(net(**inputs)))
    source = {"kind": "diffusers", "path": "snapshot", "component": "transformer", "task": "auto"}
    save(root / "request.json", {"version": 1, "source": source | {
        "revision": "8" * 40, "externalWeights": headers,
    }})
    save(root / "complete.json", {"version": 1, "source": source | {"path": "reference"}})
    return net


if __name__ == "__main__":
    create(Path(sys.argv[1]).resolve())
