"""Cross-library encoder + decoder whose vision checkpoint has no auxiliary pooler."""

from __future__ import annotations

import os
import shutil
import sys
import tempfile
from pathlib import Path

os.environ.update(HF_HUB_OFFLINE="1", TRANSFORMERS_OFFLINE="1", OMP_NUM_THREADS="1", MKL_NUM_THREADS="1")
HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import numpy as np
import torch

from fixtures import expected, header_snapshot, save
from interop import compare, session
from test_interop import capture


def make(root: Path):
    from transformers import TrOCRConfig, TrOCRForCausalLM, VisionEncoderDecoderModel, ViTConfig, ViTModel

    torch.manual_seed(7091)
    vision = ViTConfig(image_size=16, patch_size=4, hidden_size=16, num_hidden_layers=2,
                       num_attention_heads=2, intermediate_size=32, num_channels=3)
    text = TrOCRConfig(vocab_size=29, d_model=16, decoder_layers=2, decoder_attention_heads=2,
                       decoder_ffn_dim=32, max_position_embeddings=32, is_decoder=True,
                       add_cross_attention=True, decoder_start_token_id=2, use_cache=False)
    vision._attn_implementation = text._attn_implementation = "eager"
    model = VisionEncoderDecoderModel(encoder=ViTModel(vision, add_pooling_layer=False),
                                      decoder=TrOCRForCausalLM(text)).eval()
    root.mkdir()
    model.save_pretrained(root / "reference", safe_serialization=True)
    headers = header_snapshot(root / "reference", root / "snapshot")
    save(root / "request.json", {
        "version": 1, "source": {"kind": "transformers", "path": "snapshot", "task": "auto",
                                 "revision": "8" * 40, "externalWeights": headers}
    })
    return model


def examples(batch, length):
    data = torch.linspace(-1, 1, batch * 3 * 16 * 16).reshape(batch, 3, 16, 16)
    prefix = torch.arange(batch * length).reshape(batch, length).remainder(26) + 2
    prefix[:, 0] = 2
    return {"pixel_values": data, "decoder_input_ids": prefix}


def reference(model, data):
    with torch.no_grad():
        result = model(**data, use_cache=False)
    return {"logits": result.logits, "encoder_last_hidden_state": result.encoder_last_hidden_state}


def generate(root: Path):
    model = make(root)
    proof = capture(root, "out")
    absent = proof["capture"]["omittedState"]["parameters"]
    assert {item["name"] for item in absent} == {"encoder.pooler.dense.bias", "encoder.pooler.dense.weight"}
    assert proof["dimensions"]["decoder_sequence"] == {"min": 1, "max": 32}
    with tempfile.TemporaryDirectory() as working:
        folder = Path(working) / "out"
        shutil.copytree(root / "out", folder)
        shutil.copyfile(root / "reference" / "model.safetensors", folder / "state-00000.safetensors")
        engine, _ = session(folder)
        errors = []
        for batch, length in [(1, 1), (2, 4), (5, 7), (3, 32)]:
            data = examples(batch, length)
            gold = reference(model, data)
            if length == 7:
                expected(root, gold)
                for key, tensor in data.items():
                    np.save(root / f"{key}.npy", tensor.numpy(), allow_pickle=False)
            diff = compare(engine, {k: v.numpy() for k, v in data.items()},
                           {k: v.numpy() for k, v in gold.items()}, atol=1e-5)
            errors.append({"batch": batch, "steps": length, "errors": diff})
        del engine
    save(root / "parity.json", errors)
    return errors


if __name__ == "__main__":
    print(generate(Path(sys.argv[1]).resolve()))
