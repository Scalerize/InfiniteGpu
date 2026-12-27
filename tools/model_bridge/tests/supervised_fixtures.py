"""Data-only SGD requests for text, vision and audio classification heads."""

from __future__ import annotations

import shutil
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from fixtures import save, transformer_training_fixture
from library_fixtures import create as library, examples
from paired_fixtures import reference_steps
import numpy as np
import torch


def create(root: Path, modality: str):
    if modality == "text":
        from transformers import AutoModelForSequenceClassification

        transformer_training_fixture(root)
        model = AutoModelForSequenceClassification.from_pretrained(
            root / "snapshot", local_files_only=True, use_safetensors=True, attn_implementation="eager").eval()
        inputs = {k: torch.from_numpy(np.load(root / f"{k}.npy", allow_pickle=False))
                  for k in ("input_ids", "attention_mask")}
        labels = torch.from_numpy(np.load(root / "labels.npy", allow_pickle=False))
    else:
        root.mkdir()
        with tempfile.TemporaryDirectory() as tmp:
            directory = Path(tmp).resolve() / modality
            model = library(directory, modality)
            shutil.copytree(directory / "reference", root / "snapshot")
        inputs = examples(modality, 4)
        labels = torch.tensor([0, 2, 1, 0], dtype=torch.int64)
        for key, tensor in (inputs | {"labels": labels}).items():
            np.save(root / f"{key}.npy", tensor.numpy(), allow_pickle=False)
    save(root / "request.json", {
        "version": 1, "source": {"kind": "transformers", "task": "auto", "path": "snapshot",
                                 "revision": ("7" if modality == "text" else "2") * 40},
        "training": {"artifacts": "sgd", "objective": {
            "kind": "mse" if modality == "text" else "crossEntropy", "output": "logits", "target": "labels",
        }},
    })
    reference_steps(
        root, {"classifier.weight": model.classifier.weight, "classifier.bias": model.classifier.bias},
        lambda: model(**inputs).logits, labels, save_expected=modality != "text", classification=modality != "text",
    )


if __name__ == "__main__":
    torch.set_num_threads(1)
    workspace = Path(sys.argv[1]).resolve()
    for task in ("text", "vision", "audio"):
        create(workspace / f"sgd-auto-{task}", task)
