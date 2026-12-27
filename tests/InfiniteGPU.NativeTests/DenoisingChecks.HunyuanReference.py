"""Offline parity data for both a Diffusers and a packed torch.save dual-stream pipeline.

Generate with Python -I -B DenoisingChecks.HunyuanReference.py NEW_DIRECTORY [SITE_PACKAGES].
Use the dependencies of DenoisingChecks.CogReference.py. The independent reference is
https://github.com/huggingface/diffusers/tree/cd4d0d8ffba6a434344c8836f3eebda96e5c49fe
Only local, randomly initialized parameters are used.
"""
import json
import os
import pathlib
import sys
import torch

os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["TRANSFORMERS_OFFLINE"] = "1"
if len(sys.argv) == 3:
    sys.path.insert(0, str(pathlib.Path(sys.argv[2]).resolve(strict=True)))

from diffusers import HunyuanVideoTransformer3DModel, AutoencoderKLHunyuanVideo, FlowMatchEulerDiscreteScheduler
from diffusers.pipelines.hunyuan_video.pipeline_hunyuan_video import HunyuanVideoPipeline
from transformers import LlamaModel, LlamaConfig, CLIPTextModel, CLIPTextConfig, PreTrainedTokenizerFast
from tokenizers import Tokenizer, models, pre_tokenizers, processors
from safetensors.torch import save_file


def pack(module, *, glyph=False):
    result = {}
    weights = module.state_dict()
    roots = {
        "x_embedder.proj": "img_in.proj",
        "context_embedder.proj_in": "txt_in.input_embedder",
        "time_text_embed.text_embedder.linear_1": "vector_in.in_layer",
        "time_text_embed.text_embedder.linear_2": "vector_in.out_layer",
        "proj_out": "final_layer.linear"
    }
    for i, index in enumerate(("0", "2"), 1):
        for label, source in [("guidance", "guidance_in"), ("timestep", "time_in")]:
            roots[f"time_text_embed.{label}_embedder.linear_{i}"] = f"{source}.mlp.{index}"
        roots[f"context_embedder.time_text_embed.timestep_embedder.linear_{i}"] = "txt_in.t_embedder.mlp." + index
        roots[f"context_embedder.time_text_embed.text_embedder.linear_{i}"] = f"txt_in.c_embedder.linear_{i}"

    def transfer(original, target):
        for suffix in (".weight", ".bias"):
            if original + suffix in weights:
                result[target + suffix] = weights.pop(original + suffix)

    def fuse(origin, target, prefixes):
        for suffix in (".weight", ".bias"):
            result[target + suffix] = torch.cat([weights.pop(origin + p + suffix) for p in prefixes])

    if glyph:
        roots["cond_type_embed"] = "cond_type_embedding"
        roots["context_embedder_2.norm"] = "byt5_in.layernorm"
        for i in range(1, 4):
            roots[f"context_embedder_2.linear_{i}"] = f"byt5_in.fc{i}"
        for i, index in enumerate(("0", "2"), 1):
            roots[f"time_embed.timestep_embedder.linear_{i}"] = f"time_in.mlp.{index}"
        for name, idx in [("norm_in", 0), ("linear_1", 1), ("linear_2", 3), ("norm_out", 4)]:
            roots["image_embedder." + name] = f"vision_in.proj.{idx}"
    for original, target in roots.items():
        transfer(original, target)
    for suffix in (".weight", ".bias"):
        scale, shift = weights.pop("norm_out.linear" + suffix).chunk(2)
        result["final_layer.adaLN_modulation.1" + suffix] = torch.cat((shift, scale))

    for i in range(module.config.num_refiner_layers):
        original = f"context_embedder.token_refiner.refiner_blocks.{i}."
        target = f"txt_in.individual_token_refiner.blocks.{i}."
        fuse(original, target + "self_attn_qkv", ["attn.to_" + q for q in "qkv"])
        for src, dst in (("norm1", "norm1"), ("norm2", "norm2"), ("ff.net.0.proj", "mlp.fc1"),
                         ("ff.net.2", "mlp.fc2"), ("norm_out.linear", "adaLN_modulation.1"),
                         ("attn.to_out.0", "self_attn_proj")):
            transfer(original + src, target + dst)
    for i in range(module.config.num_layers):
        original = f"transformer_blocks.{i}."
        for context in (False, True):
            target = f"double_blocks.{i}." + ("txt_" if context else "img_")
            suffix = "_context" if context else ""
            projections = [("attn.add_" + q + "_proj" if context else "attn.to_" + q) for q in "qkv"]
            if glyph:
                for q, op in zip("qkv", projections, strict=True):
                    transfer(original + op, target + "attn_" + q)
            else:
                fuse(original, target + "attn_qkv", projections)
            for q in "qk":
                transfer(original + ("attn.norm_added_" if context else "attn.norm_") + q,
                         target + f"attn_{q}_norm")
            transfer(original + ("attn.to_add_out" if context else "attn.to_out.0"), target + "attn_proj")
            transfer(original + "norm1" + suffix + ".linear", target + "mod.linear")
            transfer(original + "ff" + suffix + ".net.0.proj", target + "mlp.fc1")
            transfer(original + "ff" + suffix + ".net.2", target + "mlp.fc2")
    for i in range(getattr(module.config, "num_single_layers", 0)):
        original = f"single_transformer_blocks.{i}."
        target = f"single_blocks.{i}."
        fuse(original, target + "linear1", ["attn.to_q", "attn.to_k", "attn.to_v", "proj_mlp"])
        for src, dst in (("attn.norm_q", "q_norm"), ("attn.norm_k", "k_norm"),
                         ("norm.linear", "modulation.linear"), ("proj_out", "linear2")):
            transfer(original + src, target + dst)
    assert not weights
    return result


def tokenizer(folder):
    folder.mkdir(exist_ok=True)
    vocab = {"<unk>": 0, "</s>": 1, "<s>": 2, **{f"v{i}": i + 3 for i in range(125)}}
    tokens = Tokenizer(models.WordLevel(vocab, unk_token="<unk>"))
    tokens.pre_tokenizer = pre_tokenizers.Whitespace()
    tokens.post_processor = processors.TemplateProcessing(single="<s> $A </s>", special_tokens=[("<s>", 2), ("</s>", 1)])
    tokens.save(str(folder / "tokenizer.json"))
    return PreTrainedTokenizerFast(tokenizer_object=tokens, unk_token="<unk>", eos_token="</s>", pad_token="<unk>")


@torch.inference_mode()
def generate(folder):
    torch.manual_seed(58)
    torch.set_num_threads(1)
    encoder=LlamaModel(LlamaConfig(vocab_size=128,hidden_size=16,num_attention_heads=2,num_key_value_heads=1,
                            num_hidden_layers=4,intermediate_size=32,rope_theta=500000.,max_position_embeddings=512)).eval()
    clip=CLIPTextModel(CLIPTextConfig(vocab_size=128,hidden_size=16,num_attention_heads=2,num_hidden_layers=2,
                             intermediate_size=32,max_position_embeddings=77,eos_token_id=1)).eval()
    model=HunyuanVideoTransformer3DModel(num_attention_heads=1,attention_head_dim=32,in_channels=4,out_channels=4,
                           text_embed_dim=16,pooled_projection_dim=16,num_layers=1,num_single_layers=1,
                           num_refiner_layers=2,rope_axes_dim=(4,14,14)).eval()
    vae=AutoencoderKLHunyuanVideo(block_out_channels=(32,32,64,64),layers_per_block=1,latent_channels=4,
                                  norm_num_groups=8).eval()
    scheduler=FlowMatchEulerDiscreteScheduler(shift=7.)
    source = folder / "source"
    source.mkdir(parents=True)
    for role, part in (("transformer", model), ("vae", vae), ("scheduler", scheduler),
                       ("text_encoder", encoder), ("text_encoder_2", clip)):
        part.save_pretrained(source / role)
    description = {
        "_class_name": "HunyuanVideoPipeline",
        "scheduler": ["diffusers", "FlowMatchEulerDiscreteScheduler"],
        "text_encoder": ["transformers", "LlamaModel"],
        "text_encoder_2": ["transformers", "CLIPTextModel"],
        "tokenizer": ["transformers", "LlamaTokenizerFast"],
        "tokenizer_2": ["transformers", "CLIPTokenizer"],
        "transformer": ["diffusers", "HunyuanVideoTransformer3DModel"],
        "vae": ["diffusers", "AutoencoderKLHunyuanVideo"]
    }
    (source / "model_index.json").write_text(json.dumps(description))
    tokens, tokens_2 = tokenizer(source / "tokenizer"), tokenizer(source / "tokenizer_2")

    original = folder / "native"
    group = original / "video"
    (group / "transformers").mkdir(parents=True)
    (group / "vae").mkdir()
    (original / "config.json").write_text('{"Name":["HunyuanVideo"],}')
    torch.save({"module": pack(model)}, group / "transformers" / "mp_rank_00_model_states.pt")
    torch.save(vae.state_dict(), group / "vae" / "pytorch_model.pt")
    codec = dict(vae.config)
    codec.update(_class_name="AutoencoderKLCausal3D", time_compression_ratio=4)
    (group / "vae" / "config.json").write_text(json.dumps(codec))
    for role, component in (("llava", encoder), ("clip", clip)):
        path = folder / role
        path.mkdir()
        (path / "config.json").write_text(json.dumps({"text_config": component.config.to_dict()}))
        tokenizer(path)
        values = {("language_model.model." if role == "llava" else "") + k: v
                  for k, v in component.state_dict().items()}
        values["vision_model.unused.weight"] = torch.ones(8, 8)
        save_file(values, path / "model.safetensors")

    pipeline = HunyuanVideoPipeline(encoder, tokens, model, vae, scheduler, clip, tokens_2)
    prompt = "v1 v4 v8"
    text, pooled, mask = pipeline.encode_prompt(prompt=prompt, max_sequence_length=12)
    print("valid tokens", int(mask.sum()))
    assert mask.sum() > 0
    video = pipeline(prompt=prompt, max_sequence_length=12, width=64, height=32, num_frames=9,
                     num_inference_steps=5, guidance_scale=5, generator=torch.Generator().manual_seed(42),
                     output_type="latent")
    latents = video.frames
    decoded = vae.decode(latents / vae.config.scaling_factor, return_dict=False)[0]
    for name, value in (("text", text[:, :int(mask.sum())]), ("pooled", pooled),
                        ("text.latents", latents), ("text.frames", decoded)):
        print(name, value.shape)
        value.contiguous().numpy().tofile(folder / (name + ".f32"))


if __name__ == "__main__":
    generate(pathlib.Path(sys.argv[1]))
