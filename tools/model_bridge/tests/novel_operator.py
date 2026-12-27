"""Build a previously unregistered PyTorch operation and an independent NumPy oracle.

The operator and module names are fresh on each invocation. Their implementation
is fixed below. No imported model or user-supplied code is evaluated by this tool.
"""
from __future__ import annotations

import hashlib
import json
from pathlib import Path
import secrets
import sys

import numpy as np


SOURCE = '''import torch
from torch import nn


@torch.library.custom_op("probe_SUFFIX::neighbors", mutates_args=())
def neighbors(x: torch.Tensor) -> torch.Tensor:
    return x * 2 + x.roll(1, dims=-1)


@neighbors.register_fake
def shape(x):
    return torch.empty_like(x)


def transpose(ctx, grad):
    return grad * 2 + grad.roll(-1, dims=-1)


neighbors.register_autograd(transpose)


class Sensor_SUFFIX(nn.Module):
    def __init__(self):
        super().__init__()
        self.gain = nn.Parameter(torch.tensor([2., 1., 3., 4.]))

    def forward(self, sample, bias):
        features = neighbors(sample * self.gain)
        if sample.sum() > 0:
            prediction = features + bias
        else:
            prediction = bias - features
        return prediction, prediction.square().sum()


def build():
    return Sensor_SUFFIX()
'''


def prepare(root: Path) -> None:
    root.mkdir(exist_ok=False, parents=True)
    suffix = secrets.token_hex(8)
    source = SOURCE.replace("SUFFIX", suffix).encode("utf-8")
    digest = hashlib.sha256(source).hexdigest()
    request = {
        "version": 1, "source": {"kind": "module", "path": "model.py"},
        "inputs": [
            {"name": "sample", "dtype": "float32", "shape": ["batch", 4], "file": "sample.npy"},
            {"name": "bias", "dtype": "float32", "shape": [4], "file": "bias.npy"},
        ],
        "dimensions": {"batch": {"min": 1, "max": 8}},
        "outputs": ["prediction", "loss"],
        "training": {"loss": "loss", "inputs": ["sample"]},
    }
    # Explicit matrix multiplication gives both the forward Jacobian and its transpose.
    transform = np.array([[2, 1, 0, 0], [0, 2, 1, 0], [0, 0, 2, 1], [1, 0, 0, 2]], dtype=np.float32)
    gain = np.array([2, 1, 3, 4], dtype=np.float32)
    bias = np.array([1, 2, 3, 4], dtype=np.float32)
    for sign, folder, batch in ((1, "first", 3), (-1, "relocated", 1)):
        path = root / folder
        expected = path / "expected"
        expected.mkdir(parents=True)
        sample = np.arange(1, 4 * batch + 1, dtype=np.float32).reshape(batch, 4) * sign
        prediction = bias + sign * ((sample * gain) @ transform)
        result = (prediction * prediction).sum()
        upstream = (2 * sign * prediction) @ transform.T
        arrays = {"prediction": prediction, "loss": result, "gradient0": (upstream * sample).sum(axis=0),
                  "inputGradient0": upstream * gain}
        (path / "model.py").write_bytes(source)
        (path / "request.json").write_text(json.dumps(request, indent=2) + "\n", encoding="utf-8")
        for field, value in (("sample", sample), ("bias", bias)):
            np.save(path / (field + ".npy"), value, allow_pickle=False)
        for field, value in arrays.items():
            np.save(expected / (field + ".npy"), value, allow_pickle=False)
    print(json.dumps({"operator": f"probe_{suffix}::neighbors", "sha256": digest}))


if __name__ == "__main__":
    prepare(Path(sys.argv[1]))
