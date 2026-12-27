"""Independent references for explicitly selected gradients from three sources."""

from __future__ import annotations

import hashlib
import json
import shutil
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import numpy as np
from safetensors.torch import save_file
import torch
from torch.nn.functional import linear

from engine.training_runtime import training_runtime
from fixtures import checkpoint_identity, header_snapshot, save
from frozen_fixtures import _pass, check, select
from frozen_source import APPROVAL, CODE
from paired_fixtures import reference_steps

CASES = ("module", "module-mse", "diffusers", "tokens")


def _signature(data: dict[str, torch.Tensor]) -> dict:
    return {"inputs": [{"name": key, "dtype": value.numpy().dtype.name, "shape": ["batch", *value.shape[1:]]}
                       for key, value in data.items()],
            "dimensions": {"batch": {"min": 1, "max": 8}}}


def _request(source: dict, keys: list[str], *, native=False) -> dict:
    objective = {"loss": "loss"} if native else {
        "objective": {"kind": "mse", "output": "logits", "target": "labels"},
    }
    return {
        "version": 1, "source": source, "outputs": ["logits", "loss"] if native else ["logits"],
        "training": {
            "artifacts": "sgd", "frozen": {"version": 1, "selection": "explicit"},
            "parameters": keys, **objective,
        },
    }


def _module(root: Path, *, native: bool):
    reference, author = root / "reference", root / "author"
    reference.mkdir()
    author.mkdir()
    state = {
        "features.weight": torch.randn(7, 4) * .3, "features.bias": torch.randn(7) * .1,
        "readout.weight": torch.randn(3, 7) * .25, "readout.bias": torch.randn(3) * .2,
    }
    path = reference / "state.safetensors"
    save_file(state, path, metadata={"format": "pt"})
    raw = path.read_bytes()
    header = raw[:8 + int.from_bytes(raw[:8], "little")]
    alias = "state-00000.safetensors"
    (root / alias).write_bytes(header)
    (root / "model.py").write_bytes(CODE)
    (author / "model.py").write_bytes(CODE)
    revision = "d" * 40
    entries = [["module", len(CODE), APPROVAL], [alias, len(raw), hashlib.sha256(header).hexdigest()]]
    fingerprint = hashlib.sha256(json.dumps(entries, separators=(",", ":")).encode()).hexdigest()
    save(root / "identity.json", checkpoint_identity(reference, APPROVAL, revision, state)
         | {"source": fingerprint, "entries": entries})
    x, labels = torch.randn(4, 4) * .5, torch.randn(4, 3) * .2
    params = {name: state[name].requires_grad_(True) for name in ("readout.weight", "readout.bias")}
    inputs = {"x": x}
    request = _request({"kind": "module", "path": "model.py", "entry": "build"}, list(params), native=native)
    request.update(_signature(inputs | ({"labels": labels} if native else {})))
    save(author / "request.json", request)
    request["source"].update(revision=revision, externalWeights=[{"file": alias, "bytes": len(raw)}])

    # The reference does not execute any code from the staged model.
    hidden = torch.tanh(linear(x, state["features.weight"], state["features.bias"]))
    return request, inputs, labels, params, lambda: linear(hidden, *params.values())


def _diffusers(root: Path):
    from diffusers import DDPMPipeline, DDPMScheduler, UNet2DModel

    model = UNet2DModel(
        sample_size=8, in_channels=3, out_channels=3, layers_per_block=1, block_out_channels=(8,),
        down_block_types=("DownBlock2D",), up_block_types=("UpBlock2D",), norm_num_groups=4,
        add_attention=False,
    ).eval()
    original, snapshot = root / "reference", root / "snapshot"
    pipeline = DDPMPipeline(unet=model, scheduler=DDPMScheduler(num_train_timesteps=4))
    pipeline.save_config(original)
    model.save_pretrained(original / "unet", safe_serialization=True)
    snapshot.mkdir()
    shutil.copyfile(original / "model_index.json", snapshot / "model_index.json")
    headers = header_snapshot(original / "unet", snapshot / "unet")
    for item in headers:
        (snapshot / "unet" / item["file"]).rename(snapshot / item["file"])
    inputs = {"sample": torch.randn(4, 3, 8, 8) * .4, "timestep": torch.tensor([3, 1, 0, 2])}
    labels = torch.randn_like(inputs["sample"]) * .3
    params = {name: model.get_parameter(name) for name in ("conv_out.weight", "conv_out.bias")}
    request = _request({"kind": "diffusers", "path": "snapshot", "component": "unet", "task": "auto",
                        "revision": "e" * 40, "externalWeights": headers}, list(params))
    request.update(_signature(inputs), outputPaths={"logits": "sample"})
    return request, inputs, labels, params, lambda: model(**inputs).sample


def _tokens(root: Path):
    from transformers import BertConfig, BertForTokenClassification

    config = BertConfig(vocab_size=31, hidden_size=12, num_hidden_layers=1,
                        num_attention_heads=3, intermediate_size=20, max_position_embeddings=32,
                        num_labels=3, hidden_dropout_prob=0, attention_probs_dropout_prob=0)
    config._attn_implementation = "eager"
    model = BertForTokenClassification(config).eval()
    model.save_pretrained(root / "reference", safe_serialization=True)
    headers = header_snapshot(root / "reference", root / "snapshot")
    ids = torch.arange(20).reshape(4, 5) % 31
    inputs = {"input_ids": ids, "attention_mask": (ids != 0).long()}
    labels = torch.randn(4, 5, 3) * .25
    params = {name: model.get_parameter(name) for name in ("classifier.weight", "classifier.bias")}
    request = _request({"kind": "transformers", "path": "snapshot", "task": "auto",
                        "revision": "f" * 40, "externalWeights": headers}, list(params))
    # A second length exercises the symbolic token axis and target shape.
    with torch.no_grad():
        short = model(**{name: value[:2, :3] for name, value in inputs.items()}).logits
    np.save(root / "short-logits.npy", short.numpy(), allow_pickle=False)
    return request, inputs, labels, params, lambda: model(**inputs).logits


def create(root: Path, case: str):
    training_runtime()
    torch.set_num_threads(1)
    torch.manual_seed(553)
    root.mkdir()
    if case in ("module", "module-mse"):
        request, inputs, labels, params, model = _module(root, native=case == "module")
    elif case == "diffusers":
        request, inputs, labels, params, model = _diffusers(root)
    elif case == "tokens":
        request, inputs, labels, params, model = _tokens(root)
    else:
        raise ValueError(case)
    save(root / "request.json", request)
    for name, value in (inputs | {"labels": labels}).items():
        np.save(root / f"{name}.npy", value.numpy(), allow_pickle=False)
    mutable = select(root)
    assert list(mutable) == list(params)
    for key in params:
        torch.testing.assert_close(mutable[key], params[key], rtol=0, atol=0)
    report = _pass(root)
    assert report == {"ok": True, "manifest": "manifest.json", "model": "model.onnx"}
    save(root / "reply.json", report)
    reference_steps(root, params, model, labels, save_expected=True)
    if request["source"]["kind"] == "module":
        identity = json.loads((root / "identity.json").read_bytes())
        proof = json.loads((root / "out" / "manifest.json").read_bytes())
        assert proof["source"]["sha256"] == identity["source"]
    return root


if __name__ == "__main__":
    workspace = Path(sys.argv[1]).resolve()
    workspace.mkdir(parents=True, exist_ok=True)
    for profile in sys.argv[2:] or CASES:
        if profile not in CASES:
            raise ValueError(profile)
        directory = create(workspace / ("frozen-" + profile), profile)
        print(profile, check(directory), flush=True)
