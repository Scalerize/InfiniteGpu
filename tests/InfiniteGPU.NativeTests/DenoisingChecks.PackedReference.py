"""Generate a local random-weight reference for packed multimodal diffusion.

python -I -B DenoisingChecks.PackedReference.py NEW_DIRECTORY
Set PACKED_SINGLE_STATES=1 to cover independently generated standalone,
sampled and quantized projections. All parameters are local random tensors.
Set PACKED_ADAPTERS=1 for four independently merged low-rank references.
Set PACKED_LOSSLESS=1 for flat BF16 and FP16 compressed projections.
Set PACKED_FITQ_SPEC to a pinned local FITQ 1.0 reference for trellis decoding.
Set PACKED_DIRECT=1 for a pruned backbone and a mixed direct pixel adapter.
Tested with torch 2.10.0, transformers 5.8.0 and the Apache-2.0 Diffusers
0.43.0 implementation (423ab90580b2847998591669b8326f47b6d14d8b).
No model repository, downloaded parameters, custom pipeline or remote code.
"""
from pathlib import Path
import json
import os
import runpy
import sys

os.environ.update({"HF_HUB_OFFLINE": "1", "TRANSFORMERS_OFFLINE": "1", "DIFFUSERS_OFFLINE": "1",
                   "OMP_NUM_THREADS": "1", "MKL_NUM_THREADS": "1"})
import torch
from diffusers import AutoencoderKLMiniMaxH3, MiniMaxH3Scheduler, MiniMaxH3Transformer3DModel
from diffusers.modular_pipelines.minimax_h3.before_denoise import (
    MiniMaxH3PrepareLayoutStep, MiniMaxH3SetTimestepsStep, patchify_video_latents,
)
from diffusers.modular_pipelines.minimax_h3.modular_pipeline import (
    align_num_frames, audio_latent_num_frames, video_latent_num_frames,
)
from safetensors.torch import save_file
from tokenizers import Tokenizer, models, pre_tokenizers
from transformers.models.qwen3_vl.modeling_qwen3_vl import Qwen3VLTextConfig, Qwen3VLTextModel


def manifest(model):
    index = dict(_class_name="MiniMaxH3ModularPipeline", _blocks_class_name="MiniMaxH3Blocks")
    for role, name in (("text_encoder", "Qwen3VLForConditionalGeneration"), ("tokenizer", "Qwen2TokenizerFast"),
                       ("processor", "Qwen3VLProcessor"), ("transformer", "MiniMaxH3Transformer3DModel"),
                       ("vae", "AutoencoderKLMiniMaxH3"), ("audio_vae", "AutoencoderKLMiniMaxH3Audio"),
                       ("scheduler", "MiniMaxH3Scheduler"), ("audio_scheduler", "MiniMaxH3Scheduler")):
        descriptor = ["transformers" if name.startswith("Qwen") else "diffusers", name]
        part = dict(type_hint=descriptor, pretrained_model_name_or_path="offline-tests/packed-video",
                    subfolder=role, variant=None, revision=None)
        index[role] = [*descriptor, part]
        (model / role).mkdir()
    for filename in ["model_index.json", "modular_model_index.json"]:
        (model / filename).write_text(json.dumps(index), encoding="utf-8")
    config = dict(_class_name="AutoencoderKLMiniMaxH3Audio", latent_channels=4, sampling_rate=32000)
    (model / "audio_vae" / "config.json").write_text(json.dumps(config))


def text(model):
    tokens = ["[UNK]", "[PAD]", "v1", "v4", "v8"]
    tokenizer = Tokenizer(models.WordLevel({key: i for i, key in enumerate(tokens)}, unk_token="[UNK]"))
    tokenizer.pre_tokenizer = pre_tokenizers.Whitespace()
    tokenizer.save(str(model / "tokenizer" / "tokenizer.json"))
    cfg = Qwen3VLTextConfig(hidden_size=16, num_attention_heads=4, num_key_value_heads=2,
                            head_dim=8, num_hidden_layers=51, vocab_size=32, intermediate_size=32,
                            rope_parameters=dict(rope_type="default", rope_theta=5000000.,
                                                 mrope_section=[2, 1, 1], mrope_interleaved=True))
    cfg._attn_implementation = "eager"
    encoder = Qwen3VLTextModel(cfg).eval()
    language = cfg.to_dict()
    language["rope_scaling"] = language.pop("rope_parameters")
    language["rope_theta"] = language["rope_scaling"].pop("rope_theta")
    description = dict(model_type="qwen3_vl", architectures=["Qwen3VLForConditionalGeneration"], text_config=language)
    (model / "text_encoder" / "config.json").write_text(json.dumps(description))
    weights = {"model.language_model." + k: v for k, v in encoder.state_dict().items()}
    weights["model.visual.unused.weight"] = torch.randn(4, 4)
    save_file(weights, model / "text_encoder" / "model.safetensors")
    ids = torch.tensor([tokenizer.encode("v1 v4 v8", add_special_tokens=False).ids])
    return encoder(input_ids=ids, attention_mask=torch.ones_like(ids), use_cache=False,
                   output_hidden_states=True).hidden_states[50]


def decoder(model):
    vae = AutoencoderKLMiniMaxH3(latent_channels=2, block_out_channels=(4, 4, 4, 4), layers_per_block=1,
        spatial_downsample_factors=(2, 2, 2, 2), temporal_downsample_factors=(1, 2, 2, 1),
        norm_num_groups=1, decoder_num_layers=2, decoder_num_attention_heads=2, decoder_attention_head_dim=16,
        decoder_num_register_tokens=2, decoder_ffn_mult=2, latents_mean=(.1, -.3), latents_std=(1.1, .9)).eval()
    for block in vae.decoder.transformer_blocks:
        for scale in [block.scale1, block.scale2]:
            scale.uniform_(-.6, .6)
    vae.decoder.register_tokens.normal_()
    vae.save_pretrained(model / "vae", safe_serialization=True)
    return vae


@torch.no_grad()
def generate(root):
    root.mkdir()
    torch.manual_seed(617)
    model = root / "library"
    model.mkdir()
    manifest(model)
    prompt = text(model)
    vae = decoder(model)
    denoiser = MiniMaxH3Transformer3DModel(num_attention_heads=4, attention_head_dim=16, hidden_size=64,
        num_layers=2, num_refiner_layers=1, ffn_dim=256, in_channels=2, audio_in_channels=4, patch_size=(1, 2, 2),
        text_dim=16, freq_dim=8, time_embed_hidden_dim=16, time_embed_dim=8, rope_freq_dim=2).eval()
    denoiser.save_pretrained(model / "transformer", safe_serialization=True)
    render(root, model, vae, prompt, denoiser)
    if os.environ.get("PACKED_ADAPTERS"):
        adapters = runpy.run_path(str(Path(__file__).with_name("DenoisingChecks.AdapterReference.py")))
        adapters["generate"](root, denoiser, vae, prompt, render)
    if os.environ.get("PACKED_LOSSLESS"):
        lossless = runpy.run_path(str(Path(__file__).with_name("DenoisingChecks.AmaReference.py")))
        lossless["generate"](root, denoiser, vae, prompt, render, joined)
    if path := os.environ.get("PACKED_FITQ_SPEC"):
        trellis = runpy.run_path(str(Path(__file__).with_name("DenoisingChecks.FitqReference.py")))
        trellis["generate"](root, denoiser, vae, prompt, render, joined, path)
    if os.environ.get("PACKED_SINGLE_STATES") or os.environ.get("PACKED_DIRECT"):
        states(root, vae, prompt, denoiser)


def joined(net):
    # Reverse the published single-export conversion, using the documented
    # contiguous q, k, v order and gate-first feed-forward weights.
    renamed = {}
    params = net.state_dict()
    for key, tensor in params.items():
        name = key
        if ".attn.to_q." in name:
            tensor = torch.cat([params[key.replace("to_q.", f"to_{op}.")] for op in ("q", "k", "v")])
            name = name.replace(".attn.to_q.", ".attn.qkv_proj.")
        if ".attn.to_k." in name or ".attn.to_v." in name:
            continue
        if ".ff.net.0.proj." in name:
            tensor = torch.cat(list(reversed(tensor.chunk(2))))
        name = name.replace("transformer_blocks.", "blocks.")
        for before, after in (
            ("time_embedder.linear_1.", "time_embedder.proj_in."), ("time_embedder.linear_2.", "time_embedder.proj_out."),
            ("token_refiner.refiner_blocks.", "token_refiner.blocks."), ("context_embedder.", "condition_proj."),
            ("norm_out.norm.", "final_layer.norm."), ("norm_out.linear.", "final_layer.adaln_proj.linear."),
            (".attn.norm_q.", ".attn.q_norm."), (".attn.norm_k.", ".attn.k_norm."),
            (".attn.to_out.0.", ".attn.out_proj."), (".ff.net.0.proj.", ".mlp.fc1."), (".ff.net.2.", ".mlp.fc2.")):
            name = name.replace(before, after)
        for before, after in (("audio_proj_in.", "audio_patch_proj."), ("proj_in.", "video_patch_proj."),
                              ("proj_out.", "final_layer.video_out."), ("audio_proj_out.", "final_layer.audio_out.")):
            if name.startswith(before):
                name = after + name[len(before):]
        renamed[name] = tensor.contiguous()
    renamed["rope.inv_freq"] = net.rope.inv_freq
    return renamed


def states(root, vae, prompt, denoiser):
    folder = root / "states"
    folder.mkdir(exist_ok=True)
    original = joined(denoiser)
    save_file(original, folder / "base.safetensors")
    # Standard table interpolation, as in InvokeAI's Apache-2.0 sampled
    # AdaLN basis d709ad6ba65c84221cdb57edfa60a75e7a6cf896.
    table = torch.randn((1025, 8)) * .25
    pruned = {k: v for k, v in original.items() if not k.startswith("time_embedder.")}
    pruned["adaln_t_table"] = table
    save_file(pruned, folder / "sampled.safetensors")

    class Clocks(torch.nn.Module):
        def __init__(self):
            super().__init__()
            self.register_buffer("values", table)

        def forward(self, t):
            z = t.clamp(0, 1) * (self.values.shape[0] - 1)
            i = z.floor().long().clamp_max(self.values.shape[0] - 2)
            self.rows = torch.lerp(self.values[i], self.values[i + 1], (z - i)[:, None])
            return self.rows

    denoiser.time_proj = torch.nn.Identity()
    denoiser.time_embedder = Clocks()
    # The sampled rows already include the SiLU normally preceding these projections.
    for layer in [denoiser.norm_out] + [block.adaln_proj for block in denoiser.transformer_blocks]:
        layer.linear.register_forward_pre_hook(lambda module, args: (denoiser.time_embedder.rows,))
    (root / "sampled").mkdir()
    render(root / "sampled", None, vae, prompt, denoiser)
    if os.environ.get("PACKED_SINGLE_STATES"):
        compressed(root, folder, denoiser, table, vae, prompt)
        gguf(root, denoiser, table, vae, prompt)
    if os.environ.get("PACKED_DIRECT"):
        direct = runpy.run_path(str(Path(__file__).with_name("DenoisingChecks.DirectReference.py")))
        direct["generate"](root, denoiser, pruned, prompt, calibrate)


def gguf(root, denoiser, table, vae, prompt):
    save_gguf = runpy.run_path(str(Path(__file__).with_name("DenoisingChecks.GgufReference.py")))["save_gguf"]
    given = {k: v.clone() for k, v in joined(denoiser).items() if not k.startswith("time_embedder.")}
    given["adaln_t_table"] = table
    save_gguf(root / "gguf" / "mixed.gguf", given, flatten=True)
    for i, block in enumerate(denoiser.transformer_blocks):
        block.ff.net[2].weight.copy_(given[f"blocks.{i}.mlp.fc2.weight"])
    render(root / "gguf", None, vae, prompt, denoiser)
    save_gguf(root / "gguf" / "bad.gguf", given, flatten=True, invalid=True)


def calibrate(weight, mode):
    # Independent dense reference for Comfy-Kitchen 17b0307fc0b02a16389321313943fe06114c36ab.
    rows, width = weight.shape
    assert width % 64 == 0
    if mode.startswith("nvfp4"):
        # The checkpoint places the first channel in the high nibble and
        # transposes groups of four scales into [32,4,4] tiles.
        table = torch.tensor([0., .5, 1., 1.5, 2., 3., 4., 6., 0., -.5, -1., -1.5, -2., -3., -4., -6.])
        groups = width // 16
        scales = weight.reshape(rows, groups, 16).abs().amax(dim=2).div(3).to(torch.float8_e4m3fn)
        gain = torch.tensor(.5)
        combined = scales.float().repeat_interleave(16, 1) * gain
        quant = ((weight / combined)[:, :, None] - table).abs().argmin(-1)
        packed = ((quant[:, ::2] << 4) + quant[:, 1::2]).to(torch.uint8)
        padded = torch.zeros(((rows + 127) // 128 * 128, groups), dtype=torch.uint8)
        padded[:rows] = scales.view(torch.uint8)
        tiles = padded.reshape(-1, 4, 32, groups // 4, 4).permute(0, 3, 2, 1, 4).reshape(padded.shape)
        parts = dict(weight=packed, weight_scale=tiles.view(scales.dtype), weight_scale_2=gain)
        return parts, table[quant] * combined, dict(format="nvfp4")

    h = torch.tensor([[1., 1, 1, -1], [1., 1, -1, 1], [1., -1, 1, 1], [-1., 1, 1, 1]]) * .5
    basis = torch.kron(h, torch.kron(h, h))
    rotated = (weight.reshape(-1, 64) @ basis.T).reshape_as(weight)
    factor = rotated.abs().amax(dim=1, keepdim=True).div(127)
    if mode == "int8":
        q = (rotated / factor).round().clamp(-127, 127).to(torch.int8)
        restored = q.float() * factor
        parts = dict(weight=q, weight_scale=factor)
        config = dict(format="int8_tensorwise", convrot=True, convrot_groupsize=64)
    else:
        grouped = (rotated / factor).reshape(rows, -1, 32)
        scale = grouped.abs().amax(2).div(31).to(torch.float8_e4m3fn)
        level = (grouped / scale.float()[:, :, None]).round().clamp(-31, 31)
        codes = (level.reshape_as(weight) + 32).to(torch.uint8)
        low = codes & 15
        high = codes >> 4
        low = low[:, ::2] | (low[:, 1::2] << 4)
        high = sum(high[:, i::4] << (2*i) for i in range(4))
        plane = torch.cat((low, high), 1).view(torch.int8)
        parts = dict(weight=plane, weight_s_rel=scale, weight_s_channel=factor.flatten())
        config = dict(format="w6a8_int8", group_size=32, convrot_groupsize=64)
        restored = (level * scale.float()[:, :, None]).round().clamp(-127, 127).reshape_as(weight) * factor
    return parts, (restored.reshape(-1, 64) @ basis).reshape_as(weight), config


def compressed(root, folder, denoiser, table, vae, prompt):
    initial = {k: v.clone() for k, v in denoiser.state_dict().items()}
    for mode in ("int8", "six", "nvfp4", "nvfp4_header"):
        denoiser.load_state_dict(initial)
        packed = {k: v.clone() for k, v in joined(denoiser).items() if not k.startswith("time_embedder.")}
        packed["adaln_t_table"] = table
        layers = {}
        for module, layer in denoiser.named_modules():
            if not module.endswith("attn") or not hasattr(layer, "to_q"):
                continue
            block = module[:-5]
            name = block.replace("transformer_blocks.", "blocks.").replace("token_refiner.refiner_blocks.",
                                                                          "token_refiner.blocks.")
            for op in ("attn.qkv_proj", "attn.out_proj", "mlp.fc1", "mlp.fc2"):
                path = name + "." + op
                parts, dense, config = calibrate(packed.pop(path + ".weight"), mode)
                if mode.endswith("_header"):
                    layers[path] = config
                else:
                    parts["comfy_quant"] = torch.tensor(list(json.dumps(config).encode("utf-8")), dtype=torch.uint8)
                for key, value in parts.items():
                    packed[path + "." + key] = value.contiguous()
                if op == "attn.qkv_proj":
                    for sub, value in zip([layer.to_q, layer.to_k, layer.to_v], dense.chunk(3)):
                        sub.weight.copy_(value)
                elif op == "attn.out_proj":
                    layer.to_out[0].weight.copy_(dense)
                elif op == "mlp.fc1":
                    denoiser.get_submodule(block + ".ff.net.0.proj").weight.copy_(torch.cat(dense.chunk(2)[::-1]))
                else:
                    denoiser.get_submodule(block + ".ff.net.2").weight.copy_(dense)
        assert any(v.dtype in (torch.int8, torch.uint8) for v in packed.values())
        metadata = {"_quantization_metadata": json.dumps({"format_version": "1.0", "layers": layers})} if layers else None
        save_file(packed, folder / (mode + ".safetensors"), metadata=metadata)
        (root / mode).mkdir()
        render(root / mode, None, vae, prompt, denoiser)
    denoiser.load_state_dict(initial)


def render(root, model, vae, prompt, denoiser):
    render_model(root, model, vae, prompt, denoiser)
    if model is None and os.environ.get("PACKED_CHECKPOINT_ADAPTERS"):
        adapters = runpy.run_path(str(Path(__file__).with_name("DenoisingChecks.AdapterReference.py")))
        adapters["checkpoint"](root, denoiser, vae, prompt, render_model)


def render_model(root, model, vae, prompt, denoiser):
    requested = 37
    n = align_num_frames(requested, 17, 5)
    frames, samples = video_latent_num_frames(n, 17, 5), audio_latent_num_frames(n)
    rng = torch.Generator(device="cpu").manual_seed(42)
    video = patchify_video_latents(torch.randn((1, 2, frames, 2, 4), generator=rng), (1, 2, 2))
    audio = torch.randn((samples * 2, 4), generator=rng)
    positions, tags, vi, ai, ti, _, _ = MiniMaxH3PrepareLayoutStep.build_packed_sequence(
        torch.ones(prompt.shape[1], dtype=torch.long), frames, 2, 4, samples, (1, 2, 2), 2, 2, 0)
    picture, sound = MiniMaxH3Scheduler(shift=12.), MiniMaxH3Scheduler(shift=3.)
    for sampler, name in ((picture, "scheduler"), (sound, "audio_scheduler")):
        if model is not None:
            sampler.save_pretrained(model / name)
        sampler.set_timesteps(5)
    for vt, at in zip(picture.timesteps, sound.timesteps):
        levels, rows = MiniMaxH3SetTimestepsStep.build_row_timesteps(vi, ai, 0, 0, ti.numel(), float(vt), float(at), 0., 0.)
        v, a = denoiser(video[None], audio[None], prompt, levels, rows, tags, positions, vi, ai, ti, return_dict=False)
        video = picture.step(v[0], vt, video, return_dict=False)[0]
        audio = sound.step(a[0], at, audio, return_dict=False)[0]
    video = video.view(1, frames, 1, 2, 2, 1, 2, 2).permute(0, 4, 1, 5, 2, 6, 3, 7).reshape(1, 2, frames, 2, 4)
    def channels(values):
        return torch.tensor(values).view(1, -1, 1, 1, 1)
    z = video * channels(vae.config.latents_std) + channels(vae.config.latents_mean)
    pixels = vae.decode(z, return_dict=False)[0]
    normalized = (pixels * channels((.229, .224, .225)) + channels((.485, .456, .406))).clamp(0, 1)
    rgb = normalized[:, :, :requested] * 2 - 1
    assert pixels.shape == (1, 3, n, 32, 64)
    for name, value in (("text", prompt), ("audio.latents", audio), ("text.latents", video), ("text.frames", rgb)):
        print(name, value.shape, float(value.abs().max()))
        value.contiguous().numpy().tofile(root / (name + ".f32"))


if __name__ == "__main__":
    generate(Path(sys.argv[1]))
