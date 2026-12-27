"""Numerical parity of a synthetic video pipeline using its three exported networks."""

from __future__ import annotations

import shutil
import sys
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from video_fixtures import pipeline, video_request
from fixtures import expected, header_snapshot, save
from interop import session
from test_interop import capture

import numpy as np
import torch


PORTS = {
    "text_encoder": {"input_ids": (8,), "attention_mask": (8,)},
    "transformer": {"hidden_states": (4, 2, 2, 2), "timestep": (2,), "encoder_hidden_states": (8, 24)},
    "vae": {"latents": (4, 2, 2, 2)},
}


def _export_component(root: Path, key: str):
    reference, stage = root / "reference", root / key
    original = reference / key
    snapshot = stage / "snapshot"
    stage.mkdir()
    headers = header_snapshot(original, snapshot, config=None)
    (snapshot / key).mkdir()
    shutil.copyfile(original / "config.json", snapshot / key / "config.json")
    shutil.copyfile(reference / "model_index.json", snapshot / "model_index.json")
    source = {"kind": "diffusers", "path": "snapshot", "component": key, "task": "text-to-video",
              "revision": "b" * 40, "externalWeights": headers}
    if key == "vae":
        source["operation"] = "decode"
    dtype = "int64" if key == "text_encoder" else "float32"
    inputs = [{"name": name, "dtype": dtype, "shape": ["batch", *shape]} for name, shape in PORTS[key].items()]
    save(stage / "request.json", {"version": 1, "source": source, "inputs": inputs,
                                  "dimensions": {"batch": {"min": 1, "max": 8}}})
    print(f"Capturing {key}", flush=True)
    capture(stage, "out")
    out = stage / "out"
    for payload, header in zip(sorted(original.glob("*.safetensors")), headers, strict=True):
        shutil.copyfile(payload, out / header["file"])
    return session(out)[0]


def _run(pipe, latents):
    states = {}

    def record(_pipeline, i, _t, tensors):
        states[f"step{i}"] = tensors["latents"].clone()
        return tensors

    states["frames"] = pipe(**video_request(), latents=latents.clone(), callback_on_step_end=record).frames
    return states


def create(root: Path):
    torch.set_num_threads(1)
    root.mkdir()
    video = pipeline()
    video.save_pretrained(root / "reference", safe_serialization=True)
    inputs = torch.randn(1, *PORTS["vae"]["latents"], generator=torch.Generator().manual_seed(411))
    np.save(root / "latents.npy", inputs.numpy(), allow_pickle=False)
    reference = _run(video, inputs)
    expected(root, reference)
    save(root / "trajectory.json", {
        "constants": video_request(), "timesteps": video.scheduler.timesteps.tolist(),
        "sigmas": video.scheduler.sigmas.tolist(),
    })
    engines = {key: _export_component(root, key) for key in PORTS}
    calls = dict.fromkeys(PORTS, 0)
    originals = {"text_encoder": video.text_encoder.forward, "transformer": video.transformer.forward,
                 "vae": video.vae.decode}

    def invoke(key, values):
        args = {name: values[name] for name in PORTS[key]}
        feed = {name: value.detach().cpu().numpy() for name, value in args.items()}
        prediction, = engines[key].run(None, feed)
        if not calls[key]:
            # Keep each first invocation independently replayable on the host.
            stage = root / key
            for name, array in feed.items():
                np.save(stage / f"{name}.npy", array, allow_pickle=False)
            output, = engines[key].get_outputs()
            eager = originals[key](args["latents"]) if key == "vae" else originals[key](**args)
            target = eager[output.name]
            expected(stage, {output.name: target})
            torch.testing.assert_close(torch.from_numpy(prediction), target, rtol=5e-5, atol=2e-5, msg=key)
        calls[key] += 1
        return torch.from_numpy(prediction)

    def encode(ids, mask):
        result = invoke("text_encoder", {"input_ids": ids, "attention_mask": mask})
        return SimpleNamespace(last_hidden_state=result)

    def denoise(**kwargs):
        return (invoke("transformer", kwargs),)

    def decode(latents, **_):
        return (invoke("vae", {"latents": latents}),)

    # Keep the tokenizer, schedules, masking, guidance, latent scaling and
    # postprocessing of the installed library. All three learned functions are
    # replaced by independently loaded ORT sessions for the second execution.
    with (patch.object(video.text_encoder, "forward", encode),
          patch.object(video.transformer, "forward", denoise),
          patch.object(video.vae, "decode", decode)):
        actual = _run(video, inputs)
    if calls != {"text_encoder": 2, "transformer": 6, "vae": 1}:
        raise AssertionError(calls)
    errors = {}
    for key, target in reference.items():
        errors[key] = (target - actual[key]).abs().max().item()
        torch.testing.assert_close(actual[key], target, rtol=5e-5, atol=2e-5, msg=key)
    save(root / "parity.json", {"calls": calls, "maxAbsError": errors})
    return errors


if __name__ == "__main__":
    print(create(Path(sys.argv[1]).resolve()))
