"""Offline PyTorch reference for denoising --audiovisual NEW_DIRECTORY.

Use Python -I -B DenoisingChecks.AudioVideoReference.py CHECKOUT NEW_DIRECTORY [SITE_PACKAGES].
The checkout contains the named NVlabs/Sana files at e32b52075825e1a770aa3b4fec7f2bbfa28bc0c1
and autoencoder_kl_ltx2.py from huggingface/diffusers at 275869dcae4ebcfee6a80253fdabc56033335020.
Packages: torch 2.4.1 CPU, timm 1.0.22, transformers 4.57.3, huggingface_hub 0.36.0,
tokenizers 0.22.2, safetensors 0.7.0. No external model, tokenizer or code is fetched.
"""
import ast
from dataclasses import dataclass
from functools import partial
import hashlib
import json
import math
import os
from pathlib import Path
import re
import sys
from typing import Dict, List, Optional, Sequence, Tuple, Union

os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["TRANSFORMERS_OFFLINE"] = "1"
if len(sys.argv) == 4:
    sys.path.insert(0, str(Path(sys.argv[3]).resolve(strict=True)))

import numpy as np
from safetensors.torch import save_file
from timm.layers import DropPath, to_3tuple
from timm.models.vision_transformer import Attention as TimmAttention, Mlp
from tokenizers import Tokenizer, models, pre_tokenizers
import torch
from torch import nn
import torch.nn.functional as F
from transformers import PreTrainedTokenizerFast
from transformers.models.qwen3_vl.modeling_qwen3_vl import Qwen3VLTextConfig, Qwen3VLTextModel

SOURCES = {
    "autoencoder_kl_ltx2.py": "102fe2a448969a030dc223dc5b499fa5ffdc4f43e209c129105146660d6050b9",
    "diffusion/model/norms.py": "d33aab4735d4e0629d9e45550be6678373a2f1d53c917b5b9f46e7084a5ceec4",
    "diffusion/scheduler/sana_video25_sampler.py": "8e710e938dd8d733f3918921cb19b18bdc389bd760d588ab27fb4ba9ba92b82b",
    "diffusion/utils/av_prompt.py": "1503327f386df26fe26427674be54401ef014425c76ac7455237fd1b49b2914b",
    "diffusion/model/nets/sana_blocks.py": "6f4c7ab878150a6e30d805a4a1cf60381f89f05a436e8d7238f9e5604554b878",
    "diffusion/model/nets/sana_video2.py": "45a24ab97c265116a1a0eeb064ff581910786650107ff514a1b4411d36bf5a01",
    "diffusion/model/nets/sana_video25.py": "cd686457b9c5c0cdc78b5035f999c4fe9beb2d5f464423a379b9aeb9959c4433",
    "diffusion/model/nets/sana_video2_blocks.py": "aea2e2a39fa67f12ee99439f9065f71d9c4145ed175f006b987105e68eef7ef0",
    "diffusion/model/qwen/qwen3_vl_text.py": "b8966762aafe2d174896c16361a1091acc49fae3577eb7c5f8287a1751efa105"
}


def load_reference(root):
    # Only the listed neural operators and sampler run. No model bootstrap,
    # plugin, remote import, training or filesystem code is evaluated.
    env = dict(globals(), get_rank=lambda: 1, _xformers_available=False,
               get_same_padding=lambda shape: tuple(k // 2 for k in shape), get_activation=lambda _: nn.SiLU())

    def load(name, operations, constants=()):
        source = (root / name).read_text(encoding="utf-8").rstrip().encode("utf-8") + b"\n"
        if hashlib.sha256(source).hexdigest() != SOURCES[name]:
            raise ValueError(f"{name} differs from the pinned test source")
        tree = ast.parse(source, filename=name)
        tree.body = [node for node in tree.body
                     if (isinstance(node, (ast.ClassDef, ast.FunctionDef)) and node.name in operations)
                     or (isinstance(node, ast.Assign) and isinstance(node.targets[0], ast.Name)
                         and node.targets[0].id in constants)]
        exec(compile(tree, filename=name, mode="exec"), env)

    load("autoencoder_kl_ltx2.py", {"PerChannelRMSNorm", "LTX2VideoCausalConv3d", "LTX2VideoResnetBlock3d",
         "LTX2VideoUpsampler3d", "LTX2VideoMidBlock3d", "LTX2VideoUpBlock3d", "LTX2VideoDecoder3d"})
    load("diffusion/model/qwen/qwen3_vl_text.py", {"Qwen3VLTextEncoder"})
    load("diffusion/utils/av_prompt.py", {"parse_av_prompt", "format_av_prompt"}, {"FIELDS", "_FIELD"})
    load("diffusion/model/norms.py", {"RMSNorm"})
    load("diffusion/model/nets/sana_blocks.py", {"MultiHeadCrossAttention", "t2i_modulate", "CaptionEmbedder",
         "PatchEmbedMS3D", "T2IFinalLayer", "TimestepEmbedder", "WanRotaryPosEmbed", "get_1d_rotary_pos_embed"})
    load("diffusion/model/nets/sana_video2_blocks.py", {"_apply_rope_channel_first", "_apply_rope_token_first",
         "SwiGLU", "GatedLinearAttention", "GatedSoftmaxAttention", "SanaVideo2Block"})
    load("diffusion/model/nets/sana_video2.py", {"get_softmax_layer_indices", "DepthRMSNorm",
         "BlockAttentionResidual", "SanaVideo2"})
    load("diffusion/model/nets/sana_video25.py", {"AudioTransformerConfig", "time_rope", "time_features",
         "video_token_seconds", "GatedAttention", "AVCrossAttention", "AudioBlock", "AudioTransformer",
         "TextProjection", "SanaVideo25Vision", "SanaVideo25Model"})
    load("diffusion/scheduler/sana_video25_sampler.py", {"AVSamplerConfig", "shift_sigma", "initial_noise",
         "rescale_cfg", "sample_av"})
    return env


def text_encoder(env, folder):
    config = Qwen3VLTextConfig(hidden_size=16, num_attention_heads=4, num_key_value_heads=2,
                              head_dim=8, num_hidden_layers=6, vocab_size=32, intermediate_size=32,
                              rope_scaling={"rope_type": "default", "mrope_section": [2, 1, 1],
                                            "mrope_interleaved": True})
    tower = Qwen3VLTextModel(config).eval()
    tokens = ["[UNK]", "[PAD]", "v1", "v4", "v8", "integrated_multimodal_description"]
    tokenizer = Tokenizer(models.WordLevel({key: i for i, key in enumerate(tokens)}, unk_token="[UNK]"))
    tokenizer.pre_tokenizer = pre_tokenizers.Whitespace()
    tokenizer.save(str(folder / "tokenizer.json"))
    (folder / "config.json").write_text(json.dumps({"text_config": config.to_dict()}))
    weights = {"model.language_model." + k: v for k, v in tower.state_dict().items()}
    weights["model.visual.unused.weight"] = torch.randn(4, 4)
    save_file(weights, folder / "model.safetensors")
    # Replace the published constructor with local-only synthetic components.
    cls = env["Qwen3VLTextEncoder"]
    encoder = cls.__new__(cls)
    encoder.layers, encoder.max_length, encoder.device = list(range(1, 7)), 12, "cpu"
    encoder.model = tower
    encoder.tokenizer = PreTrainedTokenizerFast(tokenizer_object=tokenizer, pad_token="[PAD]")
    encoder.tokenizer.padding_side = "left"
    encoder.prefix_length = len(encoder.tokenizer(encoder.template.split("{}")[0],
                                                 add_special_tokens=False).input_ids)
    return encoder


def decoder(env, vae, audio):
    from runpy import run_path
    shared = run_path(str(Path(__file__).with_name("DenoisingChecks.SubpixelReference.py")))
    decode = shared["decoder"](env["LTX2VideoDecoder3d"], vae)
    (audio / "config.json").write_text(json.dumps({"_class_name": "AutoencoderKLMiniMaxH3Audio",
                                                    "latent_channels": 2}))
    save_file({"dec_in_proj.weight": torch.randn(12, 2, 1)}, audio / "diffusion_pytorch_model.safetensors")
    return decode


@torch.no_grad()
def generate(root, target):
    env = load_reference(root)
    torch.manual_seed(110)
    torch.set_num_threads(1)
    model = target / "model"
    text = model / "language"
    vae = target / "visual" / "vae"
    sound = target / "audio" / "audio_vae"
    for folder in (text, vae, sound):
        folder.mkdir(parents=True)
    (model / "config.json").write_text(json.dumps(dict(architecture="SanaVideo25", text_encoder="language",
        checkpoints={"base": "model.safetensors"}, video_vae="local/visual/vae", audio_vae="local/audio/audio_vae")))
    encoder = text_encoder(env, text)
    decode = decoder(env, vae, sound)
    video = env["SanaVideo25Vision"](depth=12, hidden_size=32, num_heads=4, patch_size=(1, 1, 1),
             in_channels=4, caption_channels=32, linear_head_dim=8, softmax_head_dim=16,
             class_dropout_prob=0, text_channels=96, text_group_channels=16)
    audio = env["AudioTransformerConfig"](depth=12, hidden_size=16, num_heads=2, video_hidden_size=32,
                                          text_channels=96, latent_channels=4)
    transformer = env["SanaVideo25Model"](video, audio).eval()
    for parameter in transformer.video.attn_res.parameters():
        nn.init.normal_(parameter, std=.12)
    save_file(transformer.state_dict(), model / "model.safetensors")
    prompt = env["format_av_prompt"]("v1 v4 v8")
    features, mask = encoder(prompt)
    null, null_mask = encoder("")
    v, a = env["initial_noise"]((1, 4, 2, 1, 2), (1, 40, 4), 42, "cpu")
    v, a = env["sample_av"](transformer, v, a, features, mask, null, null_mask, 8,
                            env["AVSamplerConfig"](steps=5), 42)
    for name, value in (("text", features[:, :int(mask.sum())]), ("null", null[:, :int(null_mask.sum())]),
                        ("text.latents", v), ("audio.latents", a), ("text.frames", decode(v))):
        print(name, value.shape, float(value.abs().max()))
        value.contiguous().numpy().tofile(target / (name + ".f32"))


if __name__ == "__main__":
    generate(Path(sys.argv[1]), Path(sys.argv[2]))
