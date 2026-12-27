"""Replay a guided, decoded pipeline against a single ONNX built from headers only."""

from __future__ import annotations

import argparse
import json
import shutil
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from video_fixtures import pipeline, video_request
from fixtures import expected, save
from test_interop import capture
from interop import compare, session

import numpy as np
import torch

TASKS = ("text-to-video", "image-to-video", "text-to-image")


def prepare(root: Path, task: str, guided=True):
    torch.set_num_threads(1)
    root.mkdir()
    if task == "text-to-image":
        from still_pipeline_fixture import image_pipeline
        model = image_pipeline()
    else:
        model = pipeline()
    model.save_pretrained(root / "reference", safe_serialization=True)
    prepare_snapshot(root, model, task, guided)
    return model


def prepare_snapshot(root: Path, model, task: str, guided=True):
    original = root / "reference"
    snapshot = root / "snapshot"
    shutil.copytree(original, snapshot, ignore=shutil.ignore_patterns("*.safetensors"))
    headers = []
    for role in sorted(k for k, v in model.components.items() if isinstance(v, torch.nn.Module)):
        for file in sorted((original / role).glob("*.safetensors")):
            alias = f"state-{len(headers):05d}.safetensors"
            with file.open("rb") as stream:
                prefix = stream.read(8)
                data = stream.read(int.from_bytes(prefix, "little"))
            (snapshot / alias).write_bytes(prefix + data)
            headers.append({"component": role, "file": alias, "bytes": file.stat().st_size})
    options = video_request()
    del options["output_type"]
    if task == "text-to-image":
        del options["num_frames"], options["max_sequence_length"]
        options["num_inference_steps"] = 2
    if not guided:
        options["guidance_scale"] = 1
        del options["negative_prompt"]
    save(root / "request.json", {
        "version": 1, "source": {"kind": "diffusers", "path": "snapshot", "task": task,
                                  "revision": "c" * 40, "externalWeights": headers},
        "constants": options,
    })


def verify(root: Path):
    torch.set_num_threads(1)
    from diffusers import StableDiffusionPipeline, WanImageToVideoPipeline, WanPipeline

    request = json.loads((root / "request.json").read_text())
    source, options = request["source"], request["constants"]
    image = source["task"] == "image-to-video"
    still = source["task"] == "text-to-image"
    cls = StableDiffusionPipeline if still else WanImageToVideoPipeline if image else WanPipeline
    reference = cls.from_pretrained(root / "reference", local_files_only=True, use_safetensors=True)
    reference.set_progress_bar_config(disable=True)
    out = root / "out"
    for record in source["externalWeights"]:
        file, = (root / "reference" / record["component"]).glob("*.safetensors")
        shutil.copyfile(file, out / record["file"])
    engine, manifest = session(out)
    info = manifest["capture"]["pipeline"]
    assert info["className"] == cls.__name__
    assert set(info["components"]) == {h["component"] for h in source["externalWeights"]}
    assert options["prompt"] not in json.dumps(manifest)
    assert options["prompt"].encode() not in (out / "model.onnx").read_bytes()
    assert all(w["name"].startswith("infinitegpu.component.") for w in manifest["externalWeights"])
    tokens = info["tokens"]
    errors = []
    for i in range(2):
        kwargs = dict(options)
        if i:
            kwargs["prompt"] = "cube"
            if "negative_prompt" in kwargs:
                kwargs["negative_prompt"] = "gray cube"
        feed = {}
        for prefix in ("", "negative_"):
            if prefix + "prompt" not in kwargs:
                continue
            examples = reference.tokenizer(kwargs[prefix + "prompt"], padding="max_length",
                                           max_length=info["profile"]["max_sequence_length"],
                                           truncation=True, return_tensors="pt")
            for key in ("input_ids", "attention_mask"):
                port = prefix + key
                if port not in tokens:
                    assert key == "attention_mask" and still
                    continue
                if not i:
                    assert tokens[port] == examples[key][0].tolist()
                feed[port] = examples[key].numpy()
        shape = (1, 4, 8, 8) if still else (1, 4, 2, 2, 2)
        latents = torch.randn(shape, generator=torch.Generator().manual_seed(411 + i))
        feed["latents"] = latents.numpy()
        if image:
            pixels = torch.linspace(i, 1 - i, 3 * 16 * 16).view(1, 3, 16, 16)
            kwargs["image"] = pixels
            feed["image"] = pixels.numpy()
        output = "images" if still else "frames"
        oracle = reference(**kwargs, output_type="pt", latents=latents.clone())[output]
        if not i:
            for name, value in feed.items():
                np.save(root / f"{name}.npy", value, allow_pickle=False)
            expected(root, {output: oracle})
        errors.append(compare(engine, feed, {output: oracle.numpy()}, atol=2e-5, rtol=5e-5)[output])
    save(root / "parity.json", {"maxAbsError": errors})
    return errors


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("folder", type=Path)
    parser.add_argument("--task", choices=TASKS, default="text-to-video")
    parser.add_argument("--stage", choices=("all", "prepare", "check"), default="all")
    args = parser.parse_args()
    folder = args.folder.resolve()
    if args.stage in ("prepare", "all"):
        prepare(folder, args.task)
    if args.stage == "all":
        capture(folder, "out")
    if args.stage in ("check", "all"):
        print(verify(folder))
