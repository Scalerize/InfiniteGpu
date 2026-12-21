"""Independent FP32 comparison of per-token LoRA SGD against locally exported C# checkpoints."""
import argparse
import hashlib
import json
import math
import os
from pathlib import Path

os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["TRANSFORMERS_OFFLINE"] = "1"
os.environ["TOKENIZERS_PARALLELISM"] = "false"
os.environ["OMP_NUM_THREADS"] = "1"

import torch
from torch.nn import functional as F
from safetensors.torch import load_file
from transformers import AutoModelForCausalLM, AutoTokenizer


def read_weights(path: Path) -> dict[str, torch.Tensor]:
    weights = {}
    for file in sorted(path.glob("stage-*.safetensors")):
        for name, value in load_file(file, device="cpu").items():
            if name in weights or value.dtype != torch.float32 or not torch.isfinite(value).all():
                raise ValueError(f"Invalid parameter {name}")
            weights[name] = value
    if not weights:
        raise ValueError(f"Missing adapter tensors in {path.name}")
    return weights


def attach(linear, a, b):
    # Both matrices belong to an external dictionary. The base module stays frozen.
    def delta(module, args, output):
        return output + F.linear(F.linear(args[0], a), b)
    linear.register_forward_hook(delta)


def run(directory: Path, folder: Path, results: Path):
    torch.set_num_threads(1)
    job = json.loads((folder / "validation.json").read_text(encoding="utf-8"))
    with (directory / "model.safetensors").open("rb") as file:
        if hashlib.file_digest(file, "sha256").hexdigest().upper() != job["sha256"]:
            raise ValueError("The reference model does not match the benchmark.")
    model = AutoModelForCausalLM.from_pretrained(
        directory, local_files_only=True, trust_remote_code=False, use_safetensors=True,
        torch_dtype=torch.float32, attn_implementation="eager"
    ).eval().requires_grad_(False)
    tokenizer = AutoTokenizer.from_pretrained(directory, local_files_only=True, trust_remote_code=False)
    initial = read_weights(folder / "initial")
    params = {name: tensor.clone().requires_grad_(True) for name, tensor in initial.items()}
    for index, layer in enumerate(model.model.layers):
        for projection in ["q_proj", "v_proj"]:
            key = f"base_model.model.model.layers.{index}.self_attn.{projection}"
            attach(getattr(layer.self_attn, projection), params[key + ".lora_A.weight"], params[key + ".lora_B.weight"])

    def loss(rows, backward=False):
        tokens = sum(len(row) - 1 for row in rows)
        total = 0.
        with torch.set_grad_enabled(backward):
            for row in rows:
                ids = torch.tensor(row, dtype=torch.long)
                logits = model(input_ids=ids[:-1].unsqueeze(0), use_cache=False).logits[0]
                value = F.cross_entropy(logits, ids[1:], reduction="sum") / tokens
                if backward:
                    value.backward()
                total += value.item()
        return total

    steps = []
    initial_validation = loss(job["validation"])
    for _ in range(job["steps"]):
        train = loss(job["sequences"], backward=True)
        norm = math.sqrt(sum(value.grad.square().sum().item() for value in params.values()))
        if not math.isfinite(norm) or norm <= 0:
            raise ValueError("Expected finite nonzero gradients.")
        rate = job["rate"] * min(1., job["maxNorm"] / norm)
        with torch.no_grad():
            for value in params.values():
                value.add_(value.grad, alpha=-rate)
                value.grad = None
        steps.append(dict(loss=train, norm=norm))
    final = loss(job["sequences"])
    held = loss(job["validation"])
    with torch.inference_mode():
        scores = model(input_ids=torch.tensor([job["prompt"]]), use_cache=False).logits[0, -1]
        generated = tokenizer.decode([scores.argmax().item()], skip_special_tokens=True)
    print(json.dumps(dict(torch=torch.__version__, reports=steps, postLoss=final,
                          initialValidationLoss=initial_validation, validationLoss=held,
                          generated=generated, parameters=sum(v.numel() for v in params.values()))))
    rows = [json.loads(line) for line in results.read_text(encoding="utf-8-sig").splitlines() if line.strip()]
    seen = set()
    for row in rows:
        if "trial" not in row:
            continue
        key = f"result-{row['chunk']}-{row['id']}"
        if len(row["reports"]) != len(steps) or row["generated"] != generated:
            raise ValueError(f"Inconsistent step count or prediction in {key}")
        loss_error = max(abs(row["postLoss"] - final), abs(row["validationLoss"] - held),
                         *(abs(r["loss"] - s["loss"]) for r, s in zip(row["reports"], steps)))
        norm_error = max(abs(r["gradientNorm"] - s["norm"]) for r, s in zip(row["reports"], steps))
        if not (loss_error <= 2e-5 and norm_error <= 2e-5):
            raise ValueError(f"Loss or norm mismatch on {key}: {loss_error}, {norm_error}")
        if row["trial"] != 0:
            continue
        weights = read_weights(folder / key)
        if params.keys() != weights.keys() or key in seen:
            raise ValueError(f"Inconsistent adapter set for {key}")
        seen.add(key)
        with torch.no_grad():
            error = max((value - weights[name]).abs().max().item() for name, value in params.items())
        if not error <= 2e-6:
            raise ValueError(f"Excessive weight error for {key}: {error}")
        print(json.dumps(dict(checkpoint=key, maximumWeightError=error,
                              maximumLossError=loss_error, maximumNormError=norm_error)))
    if not seen or len(seen) != len(list(folder.glob("result-*"))):
        raise ValueError("Missing or incomplete set of results.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("model", type=Path)
    parser.add_argument("folder", type=Path)
    parser.add_argument("benchmark", type=Path)
    args = parser.parse_args()
    run(args.model, args.folder, args.benchmark)
