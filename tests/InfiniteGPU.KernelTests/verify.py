"""Recompute the two tested SmolLM2 layers in PyTorch, with explicit causal attention and full cross entropy."""
import argparse
import ctypes
import hashlib
import json
import math
import os
from pathlib import Path
import platform

os.environ["OPENBLAS_NUM_THREADS"] = os.environ["OMP_NUM_THREADS"] = os.environ["MKL_NUM_THREADS"] = "1"

import safetensors
from safetensors import safe_open
from safetensors.torch import load_file
import torch
from torch.nn import functional as F


MODEL_HASH = "80521b40281d6ce74e35c9282c22539e75aa0ac8578892b2a59955ef78d55da1"


def peak_working_bytes():
    if os.name == "nt":
        class Counters(ctypes.Structure):
            _fields_ = [("size", ctypes.c_uint32), ("faults", ctypes.c_uint32),
                        ("peak", ctypes.c_size_t), ("rest", ctypes.c_size_t * 7)]

        counters = Counters()
        counters.size = ctypes.sizeof(counters)
        if not ctypes.windll.psapi.GetProcessMemoryInfo(ctypes.c_void_p(-1), ctypes.byref(counters), counters.size):
            raise OSError("Unable to read working set.")
        return counters.peak
    import resource
    return resource.getrusage(resource.RUSAGE_SELF).ru_maxrss * (1 if platform.system() == "Darwin" else 1024)


def sequence(length):
    return [(i * 331 + i * i * 7 + 34) % 49152 for i in range(length)]


def read_weights(model):
    source = model / "model.safetensors"
    with source.open("rb") as stream:
        if hashlib.file_digest(stream, "sha256").hexdigest() != MODEL_HASH:
            raise ValueError("Unexpected SmolLM2 weights.")
    with safe_open(source, framework="pt", device="cpu") as data:
        return {key: data.get_tensor(key).float() for key in data.keys() if key.startswith(
            ("model.layers.0.", "model.layers.1.", "model.embed_tokens.", "model.norm."))}


def norm(value, scale):
    return value * (value.square().mean(dim=-1, keepdim=True) + 1e-5).rsqrt() * scale


def rotate(tensor, cos, sin):
    lower, upper = tensor.chunk(2, dim=-1)
    return torch.cat((lower * cos - upper * sin, upper * cos + lower * sin), dim=-1)


def attention(q, k, v, start):
    # Explicit repetition and matrix softmax, independent of SDPA, its GQA layout and its causal flag.
    k = k.repeat_interleave(3, dim=0)
    v = v.repeat_interleave(3, dim=0)
    keys = torch.arange(k.size(1))
    output = []
    for offset in range(0, q.size(1), 96):
        rows = q[:, offset:offset + 96]
        positions = torch.arange(start + offset, start + offset + rows.size(1))
        logits = torch.bmm(rows, k.transpose(1, 2)) / 8.
        logits = logits.masked_fill(positions[:, None] < keys[None, :], -torch.inf)
        output.append(torch.bmm(logits.softmax(dim=-1), v))
    return torch.cat(output, dim=1).transpose(0, 1).reshape(q.size(1), 576)


def forward(weights, ids, params=None, cache=None, start=0):
    x = F.embedding(torch.tensor(ids), weights["model.embed_tokens.weight"])
    inverse = (100000. ** (-torch.arange(32, dtype=torch.float64) / 32.)).float()
    angles = torch.outer(torch.arange(start, start + len(ids), dtype=torch.float32), inverse)
    cos, sin = angles.cos(), angles.sin()
    for index in range(2):
        prefix = f"model.layers.{index}."
        z = norm(x, weights[prefix + "input_layernorm.weight"])

        def projection(key, heads):
            name = prefix + "self_attn." + key + "_proj"
            result = F.linear(z, weights[name + ".weight"])
            if params is not None and key != "k":
                base = "base_model.model." + name
                result = result + F.linear(F.linear(z, params[base + ".lora_A.weight"]), params[base + ".lora_B.weight"])
            return result.view(len(ids), heads, 64).transpose(0, 1)

        q = rotate(projection("q", 9), cos, sin)
        k = rotate(projection("k", 3), cos, sin)
        v = projection("v", 3)
        if cache is not None:
            if index in cache:
                old_k, old_v = cache[index]
                k = torch.cat((old_k, k), dim=1)
                v = torch.cat((old_v, v), dim=1)
            cache[index] = k, v
        x = x + F.linear(attention(q, k, v, start), weights[prefix + "self_attn.o_proj.weight"])
        z = norm(x, weights[prefix + "post_attention_layernorm.weight"])
        gate = F.silu(F.linear(z, weights[prefix + "mlp.gate_proj.weight"]))
        x = x + F.linear(gate * F.linear(z, weights[prefix + "mlp.up_proj.weight"]), weights[prefix + "mlp.down_proj.weight"])
    return x


def head(weights, hidden):
    return F.linear(norm(hidden, weights["model.norm.weight"]), weights["model.embed_tokens.weight"])


def read(folder, mode):
    data = json.loads((folder / f"{mode}.json").read_text(encoding="utf-8"))
    if data["layers"] != 2 or not data["reports"]:
        raise ValueError("Incomplete stage benchmark.")
    return data


@torch.inference_mode()
def check_decode(weights, folder, mode):
    data = read(folder, mode)
    count = data["prefix"]
    hidden = forward(weights, sequence(count + data["generated"]))
    first = (hidden[count - 1] - torch.tensor(data["first"])).abs().max().item()
    last = (hidden[-1] - torch.tensor(data["last"])).abs().max().item()
    if not first <= 2e-4 or not last <= 2e-4:
        raise ValueError(f"{mode}: hidden state mismatch {first}, {last}")
    return dict(firstError=first, lastError=last)


@torch.inference_mode()
def check_generation(weights, folder):
    data = read(folder, "generation")
    cache, tokens, error = {}, [], 0.
    prompt = sequence(data["prefix"])
    state = forward(weights, prompt, cache=cache)
    for position, row in enumerate(data["reference"]):
        scores = head(weights, state[-1])
        token = scores.argmax().item()
        if row["id"] != token or not math.isfinite(row["score"]):
            raise ValueError(f"Different greedy prediction at position {position}.")
        error = max(error, abs(row["score"] - scores[token].item()))
        tokens.append(token)
        state = forward(weights, [token], cache=cache, start=len(prompt) + position)
    if len(tokens) != data["generated"] + 1 or not error <= 1e-3:
        raise ValueError(f"Generation error {error}")
    return dict(matchedTokens=len(tokens), maximumScoreError=error)


def check_training(weights, folder):
    data = read(folder, "training")
    params = {name: value.clone().requires_grad_(True) for name, value in load_file(folder / "initial.safetensors").items()}
    targets = sum(len(row) - 1 for row in data["rows"])
    maximum_loss = maximum_norm = 0.
    for index, row in enumerate(data["reports"]):
        loss = 0.
        for ids in data["rows"]:
            # Entire projection per sequence, one backward graph, summed loss over every supervised token.
            hidden = forward(weights, ids[:-1], params=params)
            value = F.cross_entropy(head(weights, hidden), torch.tensor(ids[1:]), reduction="sum") / targets
            value.backward()
            loss += value.item()
        norm = math.sqrt(sum(x.grad.double().square().sum().item() for x in params.values()))
        step = row["step"]
        if not math.isfinite(norm) or not math.isfinite(loss) or step["examples"] != targets or step["version"] != index + 1:
            raise ValueError("Invalid training step.")
        maximum_loss = max(maximum_loss, abs(loss - step["loss"]))
        maximum_norm = max(maximum_norm, abs(norm - step["gradientNorm"]))
        rate = data["learningRate"] * min(1., data["clip"] / norm)
        with torch.no_grad():
            for value in params.values():
                value.add_(value.grad, alpha=-rate)
                value.grad = None
    final = load_file(folder / "final.safetensors")
    if final.keys() != params.keys():
        raise ValueError("Unexpected LoRA adapter keys.")
    with torch.no_grad():
        maximum_weight = max((x - final[name]).abs().max().item() for name, x in params.items())
    if not (maximum_loss < 2e-5 and maximum_norm < 2e-5 and maximum_weight < 2e-6):
        raise ValueError(f"Training drift {maximum_loss}, {maximum_norm}, {maximum_weight}")
    return dict(steps=len(data["reports"]), targets=targets, maximumLossError=maximum_loss,
                maximumNormError=maximum_norm, maximumWeightError=maximum_weight)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("model", type=Path)
    parser.add_argument("folder", type=Path)
    args = parser.parse_args()
    torch.set_num_threads(1)
    torch.set_num_interop_threads(1)
    weights = read_weights(args.model)
    result = dict(python=platform.python_version(), torch=torch.__version__, safetensors=safetensors.__version__,
                  sha256=MODEL_HASH, decode=check_decode(weights, args.folder, "decode"),
                  stability=check_decode(weights, args.folder, "stability"), generation=check_generation(weights, args.folder),
                  training=check_training(weights, args.folder), peakWorkingBytes=peak_working_bytes())
    print(json.dumps(result))
    if result["peakWorkingBytes"] > 1 << 30:
        raise MemoryError("PyTorch reference exceeded its one GiB working set target.")
