"""Capture the same packed Transformer separately and inside a guided diffusion program."""

from __future__ import annotations

import json
import shutil
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from conversion_fixtures import pack_qkv, reference
from fixtures import expected, header_snapshot, save
from still_pipeline_fixture import image_pipeline
from interop import compare, session
from pipeline_fixtures import prepare_snapshot, verify
from test_interop import capture

import numpy as np
import torch
from safetensors.torch import save_file

TASK = "text-to-image"
ROLE = "text_encoder"


def _prepare(root: Path):
    from transformers import NomicBertConfig, NomicBertModel

    root.mkdir()
    original = root / "reference"
    pipeline = image_pipeline()
    torch.manual_seed(427)
    config = NomicBertConfig(vocab_size=len(pipeline.tokenizer), hidden_size=8, intermediate_size=16,
                             num_hidden_layers=1, num_attention_heads=2,
                             max_position_embeddings=pipeline.tokenizer.model_max_length)
    config._attn_implementation = "eager"
    encoder = NomicBertModel(config).eval()
    pipeline.register_modules(text_encoder=encoder)
    pipeline.save_pretrained(original, safe_serialization=True)
    file = original / ROLE / "model.safetensors"
    # save_pretrained can already reverse the library's checkpoint mapping.
    # Start with live parameter paths to vary only the packed projection.
    state = dict(encoder.state_dict())
    pack_qkv(state, "layers.0.")
    save_file(state, file, metadata={"format": "pt"})
    prepare_snapshot(root, pipeline, TASK)
    return encoder


def _isolated(root: Path, pipeline: Path, encoder):
    root.mkdir()
    original, snapshot = root / "reference", root / "snapshot"
    original.mkdir()
    snapshot.mkdir()
    shutil.copytree(pipeline / "reference" / ROLE, original / ROLE)
    for folder in (original, snapshot):
        shutil.copyfile(pipeline / "reference" / "model_index.json", folder / "model_index.json")
    headers = header_snapshot(original / ROLE, snapshot / ROLE)
    for item in headers:
        (snapshot / ROLE / item["file"]).rename(snapshot / item["file"])
    save(root / "request.json", {
        "version": 1, "source": {"kind": "diffusers", "path": "snapshot", "component": ROLE,
                                 "task": TASK, "revision": "c" * 40, "externalWeights": headers}
    })
    report = capture(root, "out")
    shutil.copyfile(original / ROLE / "model.safetensors", root / "out" / headers[0]["file"])
    engine, _ = session(root / "out")
    errors = []
    for i, ids in enumerate(([[3, 4, 0, 0], [5, 4, 3, 2]], [[3]], [[5, 4, 3, 2, 1, 0, 0, 0]])):
        tokens = torch.tensor(ids)
        inputs = {"input_ids": tokens, "attention_mask": tokens.ne(0).long()}
        output = reference(encoder, inputs)
        if i == 0:
            for name, value in inputs.items():
                np.save(root / f"{name}.npy", value.numpy(), allow_pickle=False)
            expected(root, output)
        errors.append(compare(engine, {k: v.numpy() for k, v in inputs.items()},
                              {k: v.numpy() for k, v in output.items()}))
    save(root / "parity.json", errors)
    return report


def generate(folder: Path):
    torch.set_num_threads(1)
    root, component = folder / "conversion-pipeline", folder / "conversion-component"
    encoder = _prepare(root)
    isolated = _isolated(component, root, encoder)
    complete = capture(root, "out")
    verify(root)
    return isolated, complete


if __name__ == "__main__":
    folder = Path(sys.argv[1]).resolve()
    folder.mkdir(exist_ok=True, parents=True)
    for report in generate(folder):
        print(json.dumps(report["capture"]["weightConversions"]))
