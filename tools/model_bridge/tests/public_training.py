"""Offline SGD on a published FP32 classifier with the desktop training capture.

The public ONNX graph used by public_pair.py ends before the classifier. Use
the task's exact SafeTensors subset instead. Keep every other head out of the
local test snapshot, give it its own identity, and retain the original files.
"""

import argparse
import json
import os
from pathlib import Path
import shutil
import sys

os.environ.update(HF_HUB_OFFLINE="1", TRANSFORMERS_OFFLINE="1", OMP_NUM_THREADS="1", MKL_NUM_THREADS="1")
HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import numpy as np
from safetensors.torch import load_file, save_file
import torch

from engine.contract import hashed
from engine.training_runtime import training_runtime
from engine.weights import fingerprint
from fixtures import save
from frozen_fixtures import _pass
from paired_fixtures import reference_steps
from public_pair import FILES, REPO, REV, SHAPES, collect

PARAMETERS = ("classifier.weight", "classifier.bias")
FILES_USED = ("config.json", "model.safetensors")


def prepare(source: Path, folder: Path):
    from transformers import BertConfig, BertForSequenceClassification

    config = BertConfig.from_json_file(source / "config.json")
    config._attn_implementation = "eager"
    # Same deterministic evaluation forward as worker._python_model before
    # differentiation. Autograd stays enabled for both real head parameters.
    model = BertForSequenceClassification(config).eval().requires_grad_(False)
    checkpoint = load_file(source / "model.safetensors")
    state = {name: checkpoint[name] for name in model.state_dict()}
    if not all(t.dtype == torch.float32 and torch.isfinite(t).all() for t in state.values()):
        raise ValueError("Expected finite FP32 checkpoint tensors")
    model.load_state_dict(state, strict=True)
    for name in PARAMETERS:
        model.get_parameter(name).requires_grad_(True)

    folder.mkdir()
    shutil.copyfile(source / "config.json", folder / "config.json")
    save_file(state, folder / "model.safetensors", metadata={"format": "pt"})
    digest = fingerprint([(name, (folder / name).stat().st_size, hashed(folder / name)) for name in FILES_USED])
    return model, state, digest, sorted(checkpoint.keys() - state.keys())


def batch(source: Path, ports: list, pad_id: int):
    # Reuse the four token rows from the inference comparison. Capture fixes
    # the token count, so truncate or add masked padding on the right only.
    inputs = {p["name"]: p for p in ports if p["name"] != "labels"}
    if not {"input_ids", "attention_mask"} <= inputs.keys() <= {"input_ids", "attention_mask", "token_type_ids"}:
        raise ValueError("Unexpected captured signature")
    index = SHAPES.index((4, 7))
    width = inputs["input_ids"]["shape"][1]
    result = {}
    for name, port in inputs.items():
        if (type(width) is not int or not 1 <= width <= 512 or port["dtype"] != "int64"
                or port["shape"] != inputs["input_ids"]["shape"]):
            raise ValueError(f"Unexpected {name} port")
        file = source / f"{index}-{name}.npy"
        if file.stat().st_size > 1024:
            raise ValueError(f"Unexpected {name} input size")
        data = np.load(file, allow_pickle=False)
        if data.shape != SHAPES[index] or data.dtype != np.int64:
            raise ValueError(f"Unexpected {name} input")
        value = torch.full((len(data), width), pad_id if name == "input_ids" else 0, dtype=torch.int64)
        count = min(width, data.shape[1])
        value[:, :count] = torch.from_numpy(data[:, :count])
        result[name] = value
    # Test targets for a nonzero mean gradient, not a labelled benchmark.
    return result, torch.tensor([1, 0, 1, 1], dtype=torch.int64)


def create(source: Path, root: Path) -> None:
    if root.is_relative_to(source):
        raise ValueError("Use a new directory outside the published snapshot")
    for name in FILES_USED:
        collect(source / name, name, *FILES[name], allow=False)
    torch.set_num_threads(1)
    runtime = training_runtime()
    root.mkdir(parents=True)
    model, state, digest, excluded = prepare(source, root / "snapshot")
    request = {
        "version": 1,
        "source": {"kind": "transformers", "path": "snapshot", "revision": digest[:40],
                   "task": "text-classification", "className": type(model).__name__},
        "training": {"artifacts": "sgd", "objective": {
            "kind": "crossEntropy", "output": "logits", "target": "labels"}},
    }
    (root / "request.json").write_bytes(json.dumps(request, separators=(",", ":")).encode())
    response = _pass(root)
    head = response["supervised"]
    if (not response["ok"] or head["className"] != type(model).__name__ or head["selection"] != "automatic"
            or head["classes"] != 2 or head["parameters"] != list(PARAMETERS)):
        raise ValueError("Capture did not select the original classification head")
    inputs, labels = batch(source, head["inputs"], model.config.pad_token_id)
    for name, tensor in (inputs | {"labels": labels}).items():
        np.save(root / f"{name}.npy", tensor.numpy(), allow_pickle=False)

    # The oracle never reads the exported graph, gradients or optimizer.
    params = {name: model.get_parameter(name) for name in PARAMETERS}
    reference_steps(root, params, lambda: model(**inputs).logits, labels, save_expected=True, classification=True)
    for name, tensor in model.state_dict().items():
        if torch.equal(tensor, state[name]) == (name in params) or not torch.isfinite(tensor).all():
            raise ValueError(f"Unexpected parameter update for {name}")
    save(root / "provenance.json", {
        "repository": REPO, "revision": REV, "files": {name: FILES[name] for name in FILES_USED},
        "snapshotSha256": digest, "retained": len(state), "excluded": excluded,
        "torch": torch.__version__, "trainingRuntime": runtime.__version__, "supervised": head,
    })
    print(f"PASS {len(state)} pinned tensors, {sum(t.numel() for t in params.values())} trainable FP32 "
          f"values, {len(labels)} examples, 4 PyTorch reference updates. Run the .NET comparisons separately.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path, help="Local output of public_pair.py")
    parser.add_argument("output", type=Path, help="New directory for --sgd-plan and the partition test")
    args = parser.parse_args()
    create(args.source.resolve(), args.output.resolve())
