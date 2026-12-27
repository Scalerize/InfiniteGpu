"""Reproducible, offline integration fixtures shared with worker and desktop tests."""

from __future__ import annotations

import hashlib
import json
import os
import shutil
import subprocess
import sys
from pathlib import Path

os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["TRANSFORMERS_OFFLINE"] = "1"

import numpy as np
import torch

BRIDGE = Path(__file__).resolve().parents[1] / "bridge.py"
AUTHOR = """import torch
from torch import nn

class TwinHead(nn.Module):
    def __init__(self):
        super().__init__()
        self.weight = nn.Parameter(torch.tensor([[1., -2., .5], [-.3, .7, .1]]))
        self.alias = self.weight
        self.register_buffer("offset", torch.tensor([.15, -.5]))

    def forward(self, x, target):
        linear = x @ self.weight.T + self.offset
        prediction = linear.tanh() + .2 * (x @ self.alias.T)
        return {"prediction": prediction, "loss": (prediction - target).square().mean()}

def build():
    return TwinHead()
"""


def save(file: Path, data: dict):
    file.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")


def checkpoint_identity(reference: Path, approval: str, revision: str, state: dict) -> dict:
    if not all(value.dtype == torch.float32 for value in state.values()):
        raise ValueError("Expected FP32 oracle tensors")
    return {
        "trust": approval, "revision": revision,
        "tensors": {key: {"dtype": "float32", "shape": list(value.shape),
                          "sha256": hashlib.sha256(value.numpy().astype("<f4", copy=False).tobytes()).hexdigest()}
                    for key, value in state.items()},
        "files": {p.relative_to(reference).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest()
                  for p in sorted(reference.rglob("*")) if p.is_file()},
    }


def expected(directory: Path, values: dict[str, torch.Tensor]):
    path = directory / "expected"
    path.mkdir()
    entries = {}
    for key, tensor in values.items():
        array = tensor.detach().cpu().numpy()
        np.save(path / f"{key}.npy", array, allow_pickle=False)
        entries[key] = {"shape": list(array.shape), "dtype": array.dtype.name, "values": array.tolist()}
    save(directory / "expected.json", entries)


def gradient_fixture(directory: Path):
    directory.mkdir()
    script = directory / "model.py"
    script.write_bytes(AUTHOR.encode())
    x = torch.tensor([[.2, 1., -1.], [-1., .5, 2.], [1., 0., 0.], [0., .5, -2.]], requires_grad=True)
    target = torch.tensor([[.7, .1], [-.2, .5], [.9, -.8], [-.8, .2]])
    for key, tensor in (("x", x), ("target", target)):
        np.save(directory / f"{key}.npy", tensor.detach().numpy(), allow_pickle=False)
    save(directory / "request.json", {
        "version": 1, "source": {"kind": "module", "path": "model.py", "entry": "build"},
        "inputs": [
            {"name": "x", "dtype": "float32", "shape": ["batch", 3], "file": "x.npy"},
            {"name": "target", "dtype": "float32", "shape": ["batch", 2], "file": "target.npy"},
        ],
        "dimensions": {"batch": {"min": 1, "max": 32}},
        "outputs": ["prediction", "loss"], "training": {"loss": "loss", "inputs": ["x"]},
    })
    # Independent mathematical reference. Never evaluate code from the request.
    w = torch.tensor([[1., -2., .5], [-.3, .7, .1]], requires_grad=True)
    product = torch.nn.functional.linear(x, w)
    prediction = torch.tanh(product + torch.tensor([.15, -.5])) + product / 5
    loss = torch.nn.functional.mse_loss(prediction, target)
    grad_w, grad_x = torch.autograd.grad(loss, (w, x))
    expected(directory, {"prediction": prediction, "loss": loss, "gradient0": grad_w, "inputGradient0": grad_x})
    return ["--trust-code-sha256", hashlib.sha256(script.read_bytes()).hexdigest()]


def header_snapshot(local: Path, snapshot: Path, config="config.json", prefix="state") -> list[dict]:
    snapshot.mkdir()
    if config is not None:
        shutil.copyfile(local / config, snapshot / config)
    headers = []
    for i, path in enumerate(sorted(local.glob("*.safetensors"))):
        with path.open("rb") as stream:
            length = stream.read(8)
            header = stream.read(int.from_bytes(length, "little"))
        local_name = f"{prefix}-{i:05d}.safetensors"
        (snapshot / local_name).write_bytes(length + header)
        headers.append({"file": local_name, "bytes": path.stat().st_size})
    return headers


def transformer_fixture(directory: Path):
    from transformers import BertConfig, BertForMaskedLM

    directory.mkdir()
    torch.manual_seed(1245)
    config = BertConfig(vocab_size=31, hidden_size=12, num_hidden_layers=1,
                        num_attention_heads=3, intermediate_size=20, max_position_embeddings=32)
    config._attn_implementation = "eager"
    model = BertForMaskedLM(config).eval()
    local = directory / "reference"
    model.save_pretrained(local, safe_serialization=True, max_shard_size="4KB")
    headers = header_snapshot(local, directory / "snapshot")
    save(directory / "request.json", {
        "version": 1, "source": {"kind": "transformers", "path": "snapshot", "revision": "1" * 40,
                                 "externalWeights": headers},
    })
    ids = torch.tensor([[1, 3, 5, 7, 0], [1, 7, 4, 8, 2]], dtype=torch.long)
    mask = (ids != 0).long()
    np.save(directory / "input_ids.npy", ids.numpy(), allow_pickle=False)
    np.save(directory / "attention_mask.npy", mask.numpy(), allow_pickle=False)
    with torch.no_grad():
        expected(directory, {"logits": model(ids, attention_mask=mask).logits})
    return []


def transformer_training_fixture(directory: Path):
    """Local library head with a true supervised loss and trainable subset."""
    from transformers import BertConfig, BertForSequenceClassification

    directory.mkdir()
    torch.manual_seed(127)
    config = BertConfig(vocab_size=31, hidden_size=12, num_hidden_layers=1,
                        num_attention_heads=3, intermediate_size=20, max_position_embeddings=32,
                        hidden_dropout_prob=0, attention_probs_dropout_prob=0,
                        num_labels=2, problem_type="regression")
    config._attn_implementation = "eager"
    model = BertForSequenceClassification(config).train()
    model.save_pretrained(directory / "snapshot", safe_serialization=True)
    parameters = ["classifier.weight", "classifier.bias"]
    data = {"input_ids": torch.tensor([[1, 3, 5, 7, 0], [1, 7, 4, 8, 2], [4, 8, 2, 1, 9], [9, 0, 0, 0, 0]])}
    data["attention_mask"] = (data["input_ids"] != 0).long()
    data["labels"] = torch.tensor([[.2, .5], [.7, -.1], [-.3, .7], [.8, -.6]])
    for key, tensor in data.items():
        np.save(directory / f"{key}.npy", tensor.numpy(), allow_pickle=False)
    save(directory / "request.json", {
        "version": 1, "source": {"kind": "transformers", "path": "snapshot"},
        "inputs": [{"name": key, "dtype": value.numpy().dtype.name, "shape": ["batch", *value.shape[1:]],
                    "file": f"{key}.npy"} for key, value in data.items()],
        "dimensions": {"batch": {"min": 1, "max": 8}},
        "outputs": ["logits", "loss"], "training": {"loss": "loss", "parameters": parameters, "artifacts": "sgd"},
    })
    values = model(**data)
    w, b = torch.autograd.grad(values.loss, (model.classifier.weight, model.classifier.bias))
    expected(directory, {"logits": values.logits, "loss": values.loss, "gradient0": w, "gradient1": b})
    return []


def export_fixture(directory: Path, options: list[str]):
    command = [sys.executable, "-I", str(BRIDGE), "export", str(directory / "request.json"),
               str(directory / "out"), *options]
    subprocess.run(command, check=True)
    if (directory / "reference").exists():
        for i, path in enumerate(sorted((directory / "reference").glob("*.safetensors"))):
            shutil.copyfile(path, directory / "out" / f"state-{i:05d}.safetensors")


if __name__ == "__main__":
    root = Path(sys.argv[1]).resolve()
    root.mkdir(exist_ok=True, parents=True)
    for folder, build in (("gradients", gradient_fixture), ("transformers", transformer_fixture)):
        destination = root / folder
        arguments = build(destination)
        if "--prepare-only" not in sys.argv:
            export_fixture(destination, arguments)
