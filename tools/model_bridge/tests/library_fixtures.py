"""Generate tiny local library models without retrieving any Hub resources."""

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


def examples(kind: str, batch: int) -> dict:
    generator = torch.Generator(device="cpu").manual_seed(239)
    if kind == "vision":
        return {"pixel_values": torch.randn(batch, 3, 8, 8, generator=generator)}
    if kind == "audio":
        return {"input_values": torch.randn(batch, 67, generator=generator)}
    raise ValueError(kind)


def checkpoint(root: Path, kind: str):
    torch.manual_seed(1245)
    common = dict(num_hidden_layers=1, num_attention_heads=2, hidden_size=8, intermediate_size=12,
                  num_labels=3, hidden_dropout_prob=0, attention_probs_dropout_prob=0)
    if kind == "vision":
        from transformers import ViTConfig, ViTForImageClassification

        config = ViTConfig(image_size=8, patch_size=4, num_channels=3, **common)
        factory, task = ViTForImageClassification, "image-classification"
    elif kind == "spectrogram":
        from transformers import ASTConfig, ASTForAudioClassification

        config = ASTConfig(max_length=8, num_mel_bins=16, patch_size=4, frequency_stride=4, time_stride=4, **common)
        factory, task = ASTForAudioClassification, "audio-classification"
    elif kind == "audio":
        from transformers import Wav2Vec2Config, Wav2Vec2ForSequenceClassification

        config = Wav2Vec2Config(
            conv_dim=(8, 8), conv_kernel=(3, 3), conv_stride=(2, 2), num_conv_pos_embeddings=4,
            num_conv_pos_embedding_groups=2, mask_time_prob=0, apply_spec_augment=False,
            classifier_proj_size=8, feat_extract_norm="layer", **common,
        )
        factory, task = Wav2Vec2ForSequenceClassification, "audio-classification"
    else:
        raise ValueError(kind)
    config._attn_implementation = "eager"
    model = factory(config).eval()
    root.mkdir()
    model.save_pretrained(root / "reference", safe_serialization=True)
    headers = header_snapshot(root / "reference", root / "snapshot")
    save(root / "request.json", {
        "version": 1, "source": {"kind": "transformers", "path": "snapshot", "task": task,
                                 "revision": "2" * 40, "externalWeights": headers},
    })
    return model


def create(root: Path, kind: str):
    model = checkpoint(root, kind)
    inputs = examples(kind, 2)
    for name, value in inputs.items():
        np.save(root / f"{name}.npy", value.numpy(), allow_pickle=False)
    with torch.no_grad():
        expected(root, {"logits": model(**inputs).logits})
    return model


def attach_payload(root: Path, destination: str = "out"):
    for i, path in enumerate(sorted((root / "reference").glob("*.safetensors"))):
        shutil.copyfile(path, root / destination / f"state-{i:05d}.safetensors")


if __name__ == "__main__":
    workspace = Path(sys.argv[1]).resolve()
    for modality in ("vision", "audio"):
        create(workspace / modality, modality)
