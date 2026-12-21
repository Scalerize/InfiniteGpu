"""Recompute the complete batch with teacher forcing and a streamed FP32 SmolLM2 reference."""
import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import platform

os.environ["OPENBLAS_NUM_THREADS"] = os.environ["OMP_NUM_THREADS"] = os.environ["MKL_NUM_THREADS"] = "1"
os.environ["TOKENIZERS_PARALLELISM"] = "false"

import safetensors
from safetensors import safe_open
from tokenizers import Tokenizer
import torch
from torch.nn import functional as F
from verify import MODEL_HASH, norm, peak_working_bytes, rotate


def check_run(source):
    records = [json.loads(line) for line in source.read_text(encoding="utf-8-sig").splitlines() if line.strip()]
    header, *measurements, memory = records
    if header["sha256"].lower() != MODEL_HASH or sum(header["layers"]) != 30:
        raise ValueError("Unexpected decoder or revision.")
    expected = {(trial, window) for trial in range(header["trials"]) for window in header["windows"]}
    if {(row["trial"], row["window"]) for row in measurements} != expected or len(measurements) != len(expected):
        raise ValueError("Incomplete set of measurements.")
    if memory["residualTensors"] != 0 or memory["peakWorkingBytes"] > 1 << 30:
        raise ValueError("The decoder did not release its tensors or exceeded its test budget.")
    count = sum(len(row["output"]) for row in header["reference"])
    for row in measurements:
        if row["produced"] != count or not 0 <= row["maximumScoreError"] <= 1e-4:
            raise ValueError("Inconsistent observed outputs.")
    return header


@torch.inference_mode()
def run(model, measurements):
    header = check_run(measurements)
    source = model / "model.safetensors"
    with source.open("rb") as stream:
        if hashlib.file_digest(stream, "sha256").hexdigest() != MODEL_HASH:
            raise ValueError("Unexpected SmolLM2 weights.")
    tokenizer = Tokenizer.from_file(str(model / "tokenizer.json"))
    sequences, targets, scores, positions = [], [], [], []
    for row in header["reference"]:
        prompt = tokenizer.encode(row["prompt"], add_special_tokens=True).ids
        output = row["output"]
        if prompt != row["input"] or not output or len(output) != len(row["scores"]):
            raise ValueError("Tokenizer mismatch or missing generated values.")
        if len(output) > header["tokens"] or 0 in output[:-1] or len(output) < header["tokens"] and output[-1] != 0:
            raise ValueError("Invalid terminal token placement.")
        sequences.append(prompt + output[:-1])
        positions.append(slice(len(prompt) - 1, len(prompt) - 1 + len(output)))
        targets.extend(output)
        scores.extend(row["scores"])

    batch = len(sequences)
    length = max(map(len, sequences))
    # Right padding never enters the prefix of a scored position. Recompute the whole causal matrix
    # directly, without using the cache, folded groups, pipeline schedule or scored tokens as targets.
    ids = torch.tensor([seq + [0] * (length - len(seq)) for seq in sequences])
    mask = torch.ones(length, length, dtype=torch.bool).triu(diagonal=1)
    frequencies = (100000. ** (-torch.arange(32, dtype=torch.float64) / 32.)).float()
    angles = torch.outer(torch.arange(length, dtype=torch.float32), frequencies)
    cos, sin = angles.cos(), angles.sin()

    with safe_open(source, framework="pt", device="cpu") as data:
        embedding = data.get_tensor("model.embed_tokens.weight").float()
        hidden = F.embedding(ids, embedding)
        for layer in range(30):
            # Keep only the current projection in FP32, not a second resident model.
            def weight(name):
                return data.get_tensor(f"model.layers.{layer}.{name}.weight").float()

            x = norm(hidden, weight("input_layernorm"))

            def heads(name, count):
                linear = F.linear(x, weight("self_attn." + name + "_proj"))
                return linear.view(batch, length, count, 64).transpose(1, 2)

            query = rotate(heads("q", 9), cos, sin)
            key = rotate(heads("k", 3), cos, sin).repeat_interleave(3, dim=1)
            value = heads("v", 3).repeat_interleave(3, dim=1)
            raw = (query @ key.transpose(-2, -1)) / 8.
            attended = raw.masked_fill(mask, -torch.inf).softmax(dim=-1) @ value
            hidden = hidden + F.linear(attended.transpose(1, 2).reshape(batch, length, 576), weight("self_attn.o_proj"))
            x = norm(hidden, weight("post_attention_layernorm"))
            mix = F.silu(F.linear(x, weight("mlp.gate_proj"))) * F.linear(x, weight("mlp.up_proj"))
            hidden = hidden + F.linear(mix, weight("mlp.down_proj"))
        selected = torch.cat([hidden[i, span] for i, span in enumerate(positions)])
        values, tokens = F.linear(norm(selected, data.get_tensor("model.norm.weight").float()), embedding).max(dim=-1)
    exact = tokens.tolist() == targets
    error = (values - torch.tensor(scores)).abs().max().item()
    if not exact or not math.isfinite(error) or error > 3e-4:
        raise ValueError(f"Different greedy predictions or excessive score error. Exact={exact}, error={error}")
    return dict(python=platform.python_version(), torch=torch.__version__, safetensors=safetensors.__version__,
                rows=batch, matchedTokens=len(targets), maximumScoreError=error, peakWorkingBytes=peak_working_bytes())


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("model", type=Path)
    parser.add_argument("results", type=Path)
    args = parser.parse_args()
    torch.set_num_threads(1)
    torch.set_num_interop_threads(1)
    reference = run(args.model, args.results)
    print(json.dumps(reference))
    if reference["peakWorkingBytes"] > 1 << 30:
        raise MemoryError("The PyTorch reference exceeded its test budget.")
