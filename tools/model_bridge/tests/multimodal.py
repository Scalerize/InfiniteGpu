"""Novel CPU program with audio, tokens, pixels, video and tabular features."""

from __future__ import annotations

import hashlib
from pathlib import Path

import numpy as np
import torch
from safetensors.torch import save_file
from torch.nn import functional as F

from fixtures import expected, save

FUSION = """import torch
from torch import nn

class SensorFusion(nn.Module):
    def __init__(self):
        super().__init__()
        self.gain = nn.Parameter(torch.empty(2))
        self.embedding = nn.Embedding(23, 2)
        self.waveform = nn.Conv1d(1, 2, 3, bias=False)
        self.image = nn.Conv2d(3, 2, 3, bias=False)
        self.motion = nn.Conv3d(1, 2, 3, bias=False)
        self.numeric = nn.Linear(3, 2, bias=False)

    def forward(self, tokens, wave, pixels, frames, features, target):
        text = self.embedding(tokens).mean(dim=1)
        audio = self.waveform(wave).mean(dim=-1)
        vision = self.image(pixels).mean(dim=(-2, -1))
        video = self.motion(frames).mean(dim=(-3, -2, -1))
        data = self.numeric(features)
        latent = text + audio + vision + video + data
        prediction = (self.gain * latent).tanh()
        return {"latent": (text, audio, vision, video, data), "prediction": prediction,
                "loss": (prediction - target).square().mean()}

def build():
    return SensorFusion()
"""

BRANCH = """import torch
from torch import nn

class Routed(nn.Module):
    def __init__(self):
        super().__init__()
        self.scale = nn.Parameter(torch.tensor([2., -.5]))
        self.tied = self.scale

    def forward(self, x):
        if x.sum() > 0:
            prediction = (x * self.scale).sin()
        else:
            prediction = (x * self.tied).square()
        return prediction, prediction.mean()

def build():
    return Routed()
"""

LATENTS = ["text", "audio", "vision", "video", "data"]


def weights() -> dict:
    generator = torch.Generator(device="cpu").manual_seed(49)
    return {key: torch.randn(*shape, generator=generator) / 5 for key, shape in (
        ("gain", (2,)), ("embedding.weight", (23, 2)), ("waveform.weight", (2, 1, 3)),
        ("image.weight", (2, 3, 3, 3)), ("motion.weight", (2, 1, 3, 3, 3)), ("numeric.weight", (2, 3)),
    )}


def examples(batch: int) -> dict:
    gen = torch.Generator(device="cpu").manual_seed(238)
    return {"tokens": torch.randint(0, 23, (batch, 6), generator=gen)} | {
        key: torch.randn(batch, *shape, generator=gen) for key, shape in (
            ("wave", (1, 9)), ("pixels", (3, 6, 6)), ("frames", (1, 4, 5, 5)),
            ("features", (3,)), ("target", (2,)),
        )
    }


def reference(args: dict, activated=True, override=None, all_gradients=False) -> dict:
    state = weights()
    if override is not None:
        state["gain"] = override
    args = {k: v.detach().clone() for k, v in args.items()}
    keys = list(state) if all_gradients else ["gain"]
    differentiated = ["wave", "pixels", "frames", "features"] if all_gradients else ["features"]
    parameters = [state[key].requires_grad_(True) for key in keys]
    inputs = [args[key].requires_grad_(True) for key in differentiated]
    features = {
        "text": F.embedding(args["tokens"], state["embedding.weight"]).mean(dim=1),
        "audio": F.conv1d(args["wave"], state["waveform.weight"]).mean(dim=2),
        "vision": F.conv2d(args["pixels"], state["image.weight"]).flatten(2).mean(dim=2),
        "video": F.conv3d(args["frames"], state["motion.weight"]).flatten(2).mean(dim=2),
        "data": args["features"] @ state["numeric.weight"].T,
    }
    value = sum(features.values()) * state["gain"]
    prediction = value.tanh() if activated else value
    loss = F.mse_loss(prediction, args["target"])
    gradients = torch.autograd.grad(loss, [*parameters, *inputs])
    return (features | {"prediction": prediction, "loss": loss}
            | {f"gradient{i}": v for i, v in enumerate(gradients[:len(keys)])}
            | {f"inputGradient{i}": v for i, v in enumerate(gradients[len(keys):])})


def create(directory: Path, activated=True) -> str:
    directory.mkdir()
    author = FUSION if activated else FUSION.replace("(self.gain * latent).tanh()", "self.gain * latent")
    (directory / "model.py").write_bytes(author.encode())
    save_file(weights(), directory / "state.safetensors")
    data = examples(4)
    for name, value in data.items():
        np.save(directory / f"{name}.npy", value.numpy(), allow_pickle=False)
    save(directory / "request.json", {
        "version": 1, "source": {"kind": "module", "path": "model.py", "weights": "state.safetensors"},
        "inputs": [{"name": key, "dtype": value.numpy().dtype.name, "shape": ["batch", *value.shape[1:]],
                    "file": f"{key}.npy"} for key, value in data.items()],
        "dimensions": {"batch": {"min": 1, "max": 16}},
        "outputs": [*LATENTS, "prediction", "loss"],
        "outputPaths": {key: f"latent.{i}" for i, key in enumerate(LATENTS)},
        "training": {"loss": "loss", "parameters": ["gain"], "inputs": ["features"]},
    })
    expected(directory, reference(data, activated=activated))
    return hashlib.sha256(author.encode()).hexdigest()


def routed(directory: Path, positive: bool) -> str:
    directory.mkdir()
    (directory / "model.py").write_bytes(BRANCH.encode())
    x = torch.tensor([[.2, 1.4], [.3, -.1]]) * (1 if positive else -1)
    np.save(directory / "x.npy", x.numpy(), allow_pickle=False)
    save(directory / "request.json", {
        "version": 1, "source": {"kind": "module", "path": "model.py"},
        "inputs": [{"name": "x", "dtype": "float32", "shape": ["batch", 2], "file": "x.npy"}],
        "dimensions": {"batch": {"min": 1, "max": 16}},
        "outputs": ["prediction", "loss"], "training": {"loss": "loss", "inputs": ["x"]},
    })
    scale = torch.tensor([2., -.5], requires_grad=True)
    arg = x.requires_grad_(True) * scale
    prediction = torch.sin(arg) if positive else arg * arg
    loss = prediction.mean()
    w, dx = torch.autograd.grad(loss, (scale, x))
    expected(directory, {"prediction": prediction, "loss": loss, "gradient0": w, "inputGradient0": dx})
    return hashlib.sha256(BRANCH.encode()).hexdigest()
