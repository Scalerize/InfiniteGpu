"""Tiny offline patch denoiser and independently initialized video components."""

from __future__ import annotations

import os
import shutil
import sys
from pathlib import Path

os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["DIFFUSERS_OFFLINE"] = "1"
os.environ["TRANSFORMERS_OFFLINE"] = "1"
os.environ["OMP_NUM_THREADS"] = "1"
os.environ["MKL_NUM_THREADS"] = "1"

import numpy as np
import torch

sys.path.insert(0, str(Path(__file__).resolve().parent))
from fixtures import expected, header_snapshot, save


def examples(batch: int, expanded: bool) -> dict:
    generator = torch.Generator(device="cpu").manual_seed(74)
    time = torch.linspace(15, 5, batch)
    if expanded:
        time = time[:, None] * torch.tensor([[0., 0., 0., 0., 1., 1., 1., 1.]])
    return {"hidden_states": torch.randn(batch, 4, 2, 4, 4, generator=generator),
            "timestep": time, "encoder_hidden_states": torch.randn(batch, 8, 24, generator=generator)}


def denoiser():
    from diffusers import WanTransformer3DModel

    return WanTransformer3DModel(
        patch_size=(1, 2, 2), num_attention_heads=2, attention_head_dim=12,
        in_channels=4, out_channels=4, text_dim=24, freq_dim=8, ffn_dim=48, num_layers=1,
        rope_max_seq_len=16,
    ).eval()


def words():
    from tokenizers import Tokenizer, models, pre_tokenizers
    from transformers import PreTrainedTokenizerFast

    vocabulary = {"[PAD]": 0, "[EOS]": 1, "[UNK]": 2, "yellow": 3, "cube": 4, "gray": 5}
    backend = Tokenizer(models.WordLevel(vocabulary, unk_token="[UNK]"))
    backend.pre_tokenizer = pre_tokenizers.Whitespace()
    return PreTrainedTokenizerFast(tokenizer_object=backend, pad_token="[PAD]",
                                   eos_token="[EOS]", unk_token="[UNK]")


def pipeline(two_stages=False):
    from diffusers import AutoencoderKLWan, FlowMatchEulerDiscreteScheduler, WanPipeline
    from transformers import UMT5Config, UMT5EncoderModel

    tokenizer = words()
    torch.manual_seed(348)
    config = UMT5Config(vocab_size=len(tokenizer), d_model=24, d_kv=8, d_ff=48,
                        num_layers=1, num_heads=3, dropout_rate=0.)
    config._attn_implementation = "eager"
    text = UMT5EncoderModel(config).eval()
    codec = AutoencoderKLWan(base_dim=4, z_dim=4, num_res_blocks=1,
                             latents_mean=[0.] * 4, latents_std=[1.] * 4).eval()
    result = WanPipeline(tokenizer, text, codec, FlowMatchEulerDiscreteScheduler(num_train_timesteps=16),
                         transformer=denoiser(), transformer_2=denoiser() if two_stages else None,
                         boundary_ratio=.5 if two_stages else None, expand_timesteps=not two_stages)
    result.set_progress_bar_config(disable=True)
    return result


def video_request():
    return {"prompt": "yellow cube", "negative_prompt": "gray", "guidance_scale": 2.,
            "height": 16, "width": 16, "num_frames": 5, "num_inference_steps": 3,
            "max_sequence_length": 8, "output_type": "pt"}


def create(root: Path, expanded: bool = True):
    torch.manual_seed(345)
    model = denoiser()
    root.mkdir()
    reference = root / "reference"
    model.save_pretrained(reference / "transformer", safe_serialization=True)
    index = {"_class_name": "WanPipeline", "transformer": ["diffusers", type(model).__name__],
             "expand_timesteps": expanded}
    save(reference / "model_index.json", index)
    snapshot = root / "snapshot"
    snapshot.mkdir()
    save(snapshot / "model_index.json", index)
    headers = header_snapshot(reference / "transformer", snapshot / "transformer")
    for item in headers:
        shutil.move(snapshot / "transformer" / item["file"], snapshot / item["file"])
    save(root / "request.json", {
        "version": 1, "source": {"kind": "diffusers", "path": "snapshot", "component": "transformer",
                                 "task": "text-to-video", "revision": "6" * 40, "externalWeights": headers},
    })
    inputs = examples(2, expanded)
    for name, value in inputs.items():
        np.save(root / f"{name}.npy", value.numpy(), allow_pickle=False)
    with torch.no_grad():
        expected(root, {"sample": model(**inputs).sample})
    return model


def attach_payload(root: Path, out: Path) -> None:
    for i, file in enumerate(sorted((root / "reference/transformer").glob("*.safetensors"))):
        shutil.copyfile(file, out / f"state-{i:05d}.safetensors")


if __name__ == "__main__":
    create(Path(sys.argv[1]).resolve())
