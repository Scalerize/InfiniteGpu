"""Tiny offline vision fixtures with real library preprocessing and synthetic RGB data."""

from __future__ import annotations

import hashlib
import json
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import numpy as np
from PIL import Image

from library_fixtures import attach_payload, checkpoint
from processor_fixtures import capture
from fixtures import expected, save
from interop import compare, session
import torch


def picture(root: Path, format="PNG", offset=0, **options) -> None:
    rgb = np.arange(11 * 19 * 3, dtype=np.uint16).reshape(11, 19, 3)
    image = Image.fromarray(((17 * rgb + offset) % 256).astype(np.uint8))
    image.save(root / "image.bin", format=format, **options)


def expected_pixels(root: Path, nested=False):
    from transformers.image_utils import load_image
    from transformers.models.clip.image_processing_pil_clip import CLIPImageProcessorPil
    from transformers.models.vit.image_processing_pil_vit import ViTImageProcessorPil

    factory = CLIPImageProcessorPil if nested else ViTImageProcessorPil
    kwargs = {"size": {"height": 8, "width": 8}, "image_mean": [0.47, 0.44, 0.41],
              "image_std": [0.23, 0.22, 0.21]}
    if nested:
        kwargs.update(size={"shortest_edge": 10}, crop_size={"height": 8, "width": 8})
    with Image.open(root / "image.bin") as original:
        return factory(**kwargs)(images=load_image(original), return_tensors="pt")["pixel_values"]


def make(root: Path, nested=False, format="PNG"):
    model = checkpoint(root, "vision")
    processor = root / "processor"
    processor.mkdir()
    settings = {"image_processor_type": "ViTImageProcessor", "size": {"height": 8, "width": 8},
                "image_mean": [0.47, 0.44, 0.41], "image_std": [0.23, 0.22, 0.21]}
    save(processor / "preprocessor_config.json", settings)
    if nested:
        nested_settings = settings | {"image_processor_type": "CLIPImageProcessor", "size": {"shortest_edge": 10},
                                      "crop_size": {"height": 8, "width": 8}}
        save(processor / "processor_config.json", {"image_processor": nested_settings})
    request = json.loads((root / "request.json").read_bytes())
    request["source"]["processor"] = {"image": "image.bin"}
    save(root / "request.json", request)
    picture(root, format)
    pixels = expected_pixels(root, nested)
    np.save(root / "pixel_values.npy", pixels.numpy(), allow_pickle=False)
    with torch.no_grad():
        expected(root, {"logits": model(pixel_values=pixels).logits})
    return model, pixels


def generate(root: Path, nested=False, format="PNG"):
    model, pixels = make(root, nested, format)
    manifest, reply = capture(root)
    entry = reply["processor"]["tensors"]["pixel_values"]
    assert entry["shape"] == [1, 3, 8, 8] and entry["bytes"] == 768 and entry["dtype"] == "float32"
    body = (root / "out" / entry["file"]).read_bytes()
    assert entry["sha256"] == hashlib.sha256(body).hexdigest()
    np.testing.assert_array_equal(np.frombuffer(body, "<f4").reshape(entry["shape"]), pixels.numpy())
    save(root / "reply.json", reply)
    attach_payload(root)
    engine, _ = session(root / "out")
    errors = []
    for batch in (pixels, torch.cat([pixels, pixels.neg()])):
        with torch.no_grad():
            logits = model(pixel_values=batch).logits.numpy()
        errors.append(compare(engine, {"pixel_values": batch.numpy()}, {"logits": logits}))
    save(root / "parity.json", errors)
    return manifest, reply


if __name__ == "__main__":
    generate(Path(sys.argv[1]).resolve() / "processor-vision")
