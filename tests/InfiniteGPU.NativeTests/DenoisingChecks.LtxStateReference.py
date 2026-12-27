"""Optional monolithic and paired-state parity data for DenoisingChecks.LtxReference.py.

Reference versions are Diffusers 0.38.0 and WorldFlow fd9d8abfc014771ce07a239b8179a206096d86b0
with the latter's pinned LTX-2 attention convention (9377758131b1ffde4b7f766804590a6617bf2ab9).
Only the listed pure mathematical functions are evaluated, after digest verification.
The synthetic grid is 2x1x2 and all model, state and reference calculations are float32.
"""
import ast
import copy
import hashlib
import json
import math
import os
import re
from pathlib import Path
import shutil

from diffusers.schedulers.scheduling_flow_match_euler_discrete import FlowMatchEulerDiscreteScheduler
from safetensors.torch import load_file, save_file
from tokenizers import Tokenizer
import torch
from transformers import Gemma3TextConfig, Gemma3TextModel


def manifest():
    transformer = dict(_class_name="AVTransformer3DModel", activation_fn="gelu-approximate", attention_bias=True,
        attention_type="default", num_attention_heads=2, attention_head_dim=16, num_layers=2,
        audio_num_attention_heads=2, audio_attention_head_dim=8, in_channels=4, out_channels=4,
        audio_out_channels=8, caption_channels=16, cross_attention_dim=32, audio_cross_attention_dim=16,
        norm_eps=1e-6, norm_elementwise_affine=False, qk_norm="rms_norm", rope_type="split",
        frequencies_precision="float64", positional_embedding_theta=10000., positional_embedding_max_pos=[20, 2048, 2048],
        audio_positional_embedding_max_pos=[20], connector_positional_embedding_max_pos=[4096],
        text_encoder_norm_type="per_token_rms", connector_num_layers=2, connector_num_attention_heads=2,
        connector_attention_head_dim=16, connector_num_learnable_registers=4, audio_connector_num_attention_heads=2,
        audio_connector_attention_head_dim=8, timestep_scale_multiplier=1000, av_ca_timestep_scale_multiplier=1000,
        use_audio_video_cross_attention=True, apply_gated_attention=True, cross_attention_adaln=True,
        connector_apply_gated_attention=True, use_middle_indices_grid=True, causal_temporal_positioning=True)
    vae = dict(_class_name="CausalVideoAutoencoder", dims=3, norm_layer="pixel_norm", out_channels=3, latent_channels=4,
        patch_size=4, decoder_base_channels=4, use_quant_conv=False, timestep_conditioning=False, causal_decoder=False,
        spatial_padding_mode="zeros", scaling_factor=1.5, decoder_blocks=[])
    for kind, factor in zip(("space", "time", "all", "all"), (2, 1, 1, 2)):
        vae["decoder_blocks"].extend([["res_x", {"num_layers": 1}], ["compress_" + kind, {"multiplier": factor}]])
    vae["decoder_blocks"].append(["res_x", {"num_layers": 1}])
    audio = dict(model=dict(params=dict(ddconfig=dict(mel_bins=4, z_channels=8), sampling_rate=16000)),
                 preprocessing=dict(stft=dict(hop_length=160)))
    return json.dumps(dict(transformer=transformer, vae=vae, audio_vae=audio,
                           scheduler=dict(_class_name="RectifiedFlowScheduler", num_train_timesteps=1000)))


def convert(name):
    for before, after in (
        ("av_cross_attn_video_scale_shift", "av_ca_video_scale_shift_adaln_single"),
        ("av_cross_attn_audio_scale_shift", "av_ca_audio_scale_shift_adaln_single"),
        ("av_cross_attn_video_a2v_gate", "av_ca_a2v_gate_adaln_single"),
        ("av_cross_attn_audio_v2a_gate", "av_ca_v2a_gate_adaln_single"),
        ("video_a2v_cross_attn_scale_shift_table", "scale_shift_table_a2v_ca_video"),
        ("audio_a2v_cross_attn_scale_shift_table", "scale_shift_table_a2v_ca_audio"),
        ("time_embed.", "adaln_single."), ("proj_in.", "patchify_proj."), ("prompt_adaln.", "prompt_adaln_single."),
        (".norm_q.", ".q_norm."), (".norm_k.", ".k_norm.")):
        name = name.replace(before, after)
    return name


def native_weights(model, transformer, bridge):
    prefix = "model.diffusion_model."
    combined = {prefix + convert(k): v.clone() for k, v in transformer.state_dict().items()}
    for key, value in bridge.state_dict().items():
        if "_text_proj_in." in key:
            name = "text_embedding_projection." + key.replace("_text_proj_in.", "_aggregate_embed.")
        else:
            name = prefix + convert(key.replace("_connector.", "_embeddings_connector.")
                                      .replace("transformer_blocks.", "transformer_1d_blocks."))
        combined[name] = value.clone()
    for key, value in load_file(model / "vae" / "diffusion_pytorch_model.safetensors").items():
        def block(match):
            index = 2 * int(match[1]) + (1 if match[2] else 2)
            return "up_blocks." + str(index) + "."
        key = re.sub(r"up_blocks\.(\d+)\.(upsamplers\.0\.)?", block, key)
        key = key.replace("mid_block.", "up_blocks.0.").replace("resnets.", "res_blocks.")
        key = key.replace("latents_mean", "per_channel_statistics.mean-of-means")
        key = key.replace("latents_std", "per_channel_statistics.std-of-means")
        combined["vae." + key] = value
    return combined


def execute(dit, prompts, distil):
    rng = torch.Generator().manual_seed(42)
    video = torch.randn((1, 4, 2, 1, 2), generator=rng).flatten(2).transpose(1, 2)
    sound = torch.randn((1, 8, 28, 1), generator=rng).transpose(1, 2).flatten(2)
    if distil:
        sigmas = torch.tensor([1., .99375, .9875, .98125, .975, .909375, .725, .421875, 0.])
    else:
        scheduler = FlowMatchEulerDiscreteScheduler(shift_terminal=.1, use_dynamic_shifting=True)
        scheduler.set_timesteps(sigmas=torch.linspace(1., 0., 6)[:-1].numpy(), mu=.95 + (4 - 1024) * 1.1 / 3072)
        sigmas = scheduler.sigmas
    for i, t in enumerate(sigmas[:-1]):
        v, a = dit(video.expand(2, -1, -1), sound.expand(2, -1, -1), *prompts, (t * 1000).expand(2),
            sigma=(t * 1000).expand(2), num_frames=2, height=1, width=2, fps=8, audio_num_frames=28,
            return_dict=False)
        def advance(x, velocity):
            positive, negative = (x - t * velocity).chunk(2)
            predicted = positive if distil else positive + 4 * (positive - negative)
            return x + (sigmas[i + 1] - t) * (x - predicted) / t
        video, sound = advance(video, v), advance(sound, a)
    return video.transpose(1, 2).reshape(1, 4, 2, 1, 2), sound


def flow(source):
    scope = dict(math=math, torch=torch, Tensor=torch.Tensor, STEPS=5, STATE_SHIFT=.5 * math.log(4 * 12 / 4096),
                 VIDEO_SHIFT=.95 + (4 - 1024) * 1.1 / 3072)
    for name, digest, include in (
        ("core/flow.py", "e93735c671f8fce00a8006aa0be731ecf11509f8f98964d7bafecf5e47b1ca17",
         {"sphere", "tangent", "_sinc", "spherical_step"}),
        ("pipelines/sampling.py", "afee1aa67b515323b3622bbd71e8e2c0477375c8e99b8503ca843c292d1d1c19", {"schedule"})):
        content = (Path(source) / "worldflow" / name).read_bytes().replace(b"\r\n", b"\n")
        if hashlib.sha256(content).hexdigest() != digest:
            raise ValueError(f"Unexpected reference version of {name}")
        functions = [node for node in ast.parse(content).body if isinstance(node, ast.FunctionDef) and node.name in include]
        exec(compile(ast.Module(body=functions, type_ignores=[]), name, "exec"), scope)
    return scope


def world(model, root, source, transformer, bridge):
    folder = root / "world"
    folder.mkdir()
    raw = json.loads((model / "text_encoder" / "config.json").read_text())["text_config"]
    settings = Gemma3TextConfig(**raw)
    settings._attn_implementation = "eager"
    text = Gemma3TextModel(settings).eval()
    text.load_state_dict({k.removeprefix("language_model.model."): v for k, v in
                          load_file(model / "text_encoder" / "model.safetensors").items()})
    tok = Tokenizer.from_file(str(model / "tokenizer" / "tokenizer.json"))
    positive = tok.encode("v1 v4 v8").ids
    negative = tok.encode("worst quality, inconsistent motion, blurry, jittery, distorted").ids[:12]
    ids = torch.tensor([[0] * (12 - len(prompt)) + prompt for prompt in [positive, negative]])
    mask = (ids != 0).long()
    layers = text(input_ids=ids, attention_mask=mask, output_hidden_states=True).hidden_states
    features, _, _ = bridge(torch.stack(layers, dim=-1), mask)
    generator = type(transformer).from_config(transformer.config, in_channels=12, out_channels=12).eval()
    stage1 = {convert(k): v for k, v in generator.state_dict().items()
              if not any(x in k for x in ("audio_", "av_cross", "video_to_audio", "video_a2v"))}
    save_file(stage1, folder / "stage1.safetensors")
    renderer = copy.deepcopy(transformer)
    projection = torch.nn.Linear(12, 32)
    for block in renderer.transformer_blocks:
        for param in block.attn1.parameters():
            param.mul_(.82)
    stage2 = {convert(k): v for k, v in renderer.state_dict().items() if ".attn1." in k}
    stage2.update({"vjepa_patchify_proj." + k: v for k, v in projection.state_dict().items()})
    save_file(stage2, folder / "rgb.safetensors")
    ops = flow(source)
    videos = transformer.rope.prepare_video_coords(1, 2, 1, 2, "cpu", fps=8)
    states = videos.clone()
    states[:, 0] = torch.tensor([[0., .625], [0., .625], [1., 1.625], [1., 1.625]])
    def guided(module, x, sigma, rendering):
        stamp = sigma.reshape(1) * 1000
        times = torch.cat((stamp.expand(1, 4), torch.zeros((1, 4))), dim=1) if rendering else stamp
        coords = torch.cat((videos, states), dim=2) if rendering else states
        def predict(index, perturb=False):
            velocity, _ = module(x, torch.zeros((1, 1, 8)), features[index:index + 1], torch.zeros((1, 1, 16)),
                times, audio_timestep=stamp, sigma=stamp, audio_sigma=stamp, num_frames=2, height=1, width=2,
                fps=8, audio_num_frames=1, video_coords=coords, isolate_modalities=True,
                spatio_temporal_guidance_blocks=[1] if perturb else [], return_dict=False)
            return x - sigma * velocity[:, :4] if rendering else velocity
        positive, negative, skipped = predict(0), predict(1), predict(0, True)
        return positive + (3 if rendering else 2) * (positive - negative) + (positive - skipped)

    state = ops["sphere"](torch.randn((1, 4, 12), generator=torch.Generator().manual_seed(42)))
    levels = ops["schedule"](1, torch.device("cpu"))
    for i, t in enumerate(levels[:-1]):
        update = guided(generator, state, t, False)
        state = ops["spherical_step"](state, ops["tangent"](update, state), levels[i + 1] - t)
    state = ops["sphere"](state)
    renderer.proj_in.register_forward_hook(lambda module, args, out: torch.cat((out, projection(state)), dim=1))
    latent = torch.randn((1, 4, 4), generator=torch.Generator().manual_seed(42))
    levels = ops["schedule"](2, torch.device("cpu"))
    for i, t in enumerate(levels[:-1]):
        clean = guided(renderer, latent, t, True)
        latent = latent + (levels[i + 1] - t) * ((latent - clean) / t)
    return features, state, latent.transpose(1, 2).reshape(1, 4, 2, 1, 2)


def adapted(model, root):
    # The source program uses native names, including flattened ComfyUI
    # targets. Merge in float32 after the reference's mixed FP8 dequantizer.
    denoiser = copy.deepcopy(model)
    pairs = {}
    rng = torch.Generator().manual_seed(416)
    modules = ("proj_in", "audio_proj_in", "time_embed.linear", "audio_prompt_adaln.linear",
               "av_cross_attn_video_a2v_gate.linear", "transformer_blocks.1.attn1.to_q",
               "transformer_blocks.0.audio_ff.net.2")
    for index, key in enumerate(modules):
        layer = denoiser.get_submodule(key)
        a = torch.randn(3, layer.in_features, generator=rng) * .05
        b = torch.randn(layer.out_features, 3, generator=rng) * .08
        native = convert(key + ".weight").removesuffix(".weight")
        if index % 2:
            stem = "lora_unet_" + native.replace(".", "_")
            down, up = ".lora_down", ".lora_up"
        else:
            stem = "model.diffusion_model." + native
            down, up = ".lora_A", ".lora_B"
        pairs[stem + down + ".weight"] = a
        pairs[stem + up + ".weight"] = b
        layer.weight.add_(b @ a, alpha=.75 * 4 / 3)
    save_file(pairs, root / "adapter.safetensors")
    return denoiser


def generate_states(root, source, transformer, bridge, prompts, decode):
    model = root / "library"
    folder = root / "native"
    folder.mkdir()
    weights = native_weights(model, transformer, bridge)
    meta = {"config": manifest()}
    save_file(weights, folder / "ltx-2.3-22b-dev.safetensors", metadata=meta)
    save_file(weights, folder / "small-distilled.safetensors", metadata=meta)
    clock = json.loads(meta["config"])
    clock["scheduler"]["sigmas"] = [1., .99375, .9875, .98125, .975, .909375, .725, .421875]
    save_file(weights, folder / "arbitrary.safetensors", metadata={"config": json.dumps(clock)})
    packed = copy.deepcopy(transformer)
    layers = {}
    for key, value in packed.named_parameters():
        if key not in ("transformer_blocks.1.attn1.to_q.weight", "transformer_blocks.0.audio_ff.net.2.weight"):
            continue
        name = "model.diffusion_model." + convert(key).removesuffix(".weight")
        layers[name] = {"format": "float8_e4m3fn"}
        raw = torch.tensor(list(json.dumps(layers[name]).encode()), dtype=torch.uint8)
        scale = torch.tensor(.03125)
        byte = (value / scale).to(torch.float8_e4m3fn)
        value.copy_(byte.float() * scale)
        weights[name + ".weight"] = byte
        weights[name + ".weight_scale"] = scale
        weights[name + ".comfy_quant"] = raw
    meta["_quantization_metadata"] = json.dumps(dict(format_version="1.0", layers=layers))
    save_file(weights, folder / "small_fp8mixed.safetensors", metadata=meta)
    def render(target, net, distil):
        target.mkdir(exist_ok=True)
        video, sound = execute(net, prompts, distil)
        for part in ("text", "audio", "gemma"):
            shutil.copyfile(root / (part + ".f32"), target / (part + ".f32"))
        for part, tensor in (("text.latents", video), ("audio.latents", sound), ("text.frames", decode(video))):
            tensor.contiguous().numpy().tofile(target / (part + ".f32"))
        print(target.name, video.shape, video.abs().max().item())

    for name, net, distil in (("dev", transformer, False), ("distilled", transformer, True), ("fp8", packed, False)):
        render(root / name, net, distil)
        if os.environ.get("LTX_CHECKPOINT_ADAPTERS") == "1":
            extra = root / "composed" / name
            extra.mkdir(parents=True)
            render(extra, adapted(net, extra), distil)
    context, states, video = world(model, root, source, transformer, bridge)
    target = root / "world"
    shutil.copyfile(root / "gemma.f32", target / "gemma.f32")
    for part, tensor in (("text", context), ("world", states), ("text.latents", video), ("text.frames", decode(video))):
        tensor.contiguous().numpy().tofile(target / (part + ".f32"))
    print("world", video.shape, video.abs().max().item())
