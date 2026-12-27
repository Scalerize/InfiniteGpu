"""Direct pixel readout with independent dense attention masks and random weights.

The form of the reference follows Lakonik/LakonLab, Apache-2.0,
c379a26a5748feea5d709bdff00b75662c72a9ae, SolH3DWDHead and
MiniMaxH3DWDAdaLayerNormOut. The three-step sampling constants are the
published single-resolution grid for the direct pixel adapter.
Invoke via PACKED_DIRECT=1 and DenoisingChecks.PackedReference.py.
"""
import json

import torch
import torch.nn.functional as F
from diffusers.modular_pipelines.minimax_h3.before_denoise import (
    MiniMaxH3PrepareLayoutStep, MiniMaxH3SetTimestepsStep, patchify_video_latents,
)
from diffusers.modular_pipelines.minimax_h3.modular_pipeline import (
    align_num_frames, audio_latent_num_frames, video_latent_num_frames,
)
from safetensors.torch import save_file


def direct_block(x, grid, shifted, state):
    # A full mask over all local and global queries is practical on a miniature.
    # This reference shares neither the worker's gather tables nor its row tiles.
    t, h, w = grid
    n, clips, extra = t * h * w, (t + 4) // 5, 3
    coords = torch.cartesian_prod(torch.arange(t), torch.arange(h), torch.arange(w))
    bucket = coords + torch.tensor([2, 8, 8] if shifted else [0, 0, 0])
    sizes = torch.tensor([5, 16, 16])
    windows = bucket // sizes
    local = (windows[:, None] == windows[None]).all(-1)
    blocks = torch.arange(clips).repeat_interleave(extra)
    own = coords[:, :1] // 5 == blocks
    cross = (local.float() @ own.float()) > 0
    shared = blocks[:, None] == blocks
    mask = torch.cat([torch.cat([local, cross], dim=1), torch.cat([own.T, shared], dim=1)], dim=0)

    def norm(a, name):
        return F.rms_norm(a, [a.shape[-1]], state.get(name + ".weight"), eps=1e-5)

    def linear(a, name):
        return F.linear(a, state[name + ".weight"], state[name + ".bias"])

    angles = 2 * torch.pi * (2 * ((bucket % sizes) + .5) / sizes - 1)
    angles = (angles[:, :, None] * torch.tensor([1., .1])).flatten(1)
    phase = torch.exp(torch.complex(torch.zeros_like(angles), angles))[:, None, :]

    def rotate(a):
        a = norm(a, "affine_free")
        z = torch.complex(a[:n, :, :6], a[:n, :, 6:12]) * phase
        return torch.cat([torch.cat([z.real, z.imag, a[:n, :, 12:]], -1), a[n:]], 0)

    q, k, v = linear(norm(x, "norm1"), "attn.to_qkv").view(-1, 2, 3, 16).unbind(2)
    a = F.scaled_dot_product_attention(rotate(q).transpose(0, 1), rotate(k).transpose(0, 1),
                                       v.transpose(0, 1), mask)
    x = x + linear(a.transpose(0, 1).flatten(1), "attn.to_out") * state["scale1"]
    gate, up = linear(norm(x, "norm2"), "ff.w1").chunk(2, -1)
    return x + linear(F.silu(gate) * up, "ff.w2") * state["scale2"]


def decode(features, grid, weights):
    frames, h, w = grid
    layers = {key.removeprefix("dwd_pixel_refiner."): value for key, value in weights.items()}

    def linear(x, layer):
        return F.linear(x, layers[layer + ".weight"], layers[layer + ".bias"])

    patches = linear(features, "feature_expand").view(frames, h, w, 2, 2, 32)
    image = patches.permute(0, 1, 3, 2, 4, 5).reshape(-1, 32)
    start = torch.cat([layers["register_tokens"][0], torch.zeros(1, 32)], 0)
    x = torch.cat([image, start.repeat((frames + 4) // 5, 1)], 0)
    for i in range(2):
        prefix = f"blocks.{i}."
        params = {name[len(prefix):]: tensor for name, tensor in layers.items() if name.startswith(prefix)}
        x = direct_block(x, (frames, 2 * h, 2 * w), i == 1, params)
    x = F.layer_norm(x[:image.shape[0]], [32], layers["norm_out.weight"], layers["norm_out.bias"], eps=1e-5)
    pixels = []
    for i, frame in enumerate(x.view(frames, 2 * h, 2 * w, 32)):
        y = linear(frame, "first_frame_proj_out" if i % 5 == 0 else "proj_out")
        frame = y.view(2 * h, 2 * w, 3, -1, 16, 16).permute(2, 3, 0, 4, 1, 5)
        pixels.append(frame.reshape(1, 3, -1, 32 * h, 32 * w))
    raw = torch.cat(pixels, 2)
    mean = torch.tensor([-.03, -.088, -.188]).view(1, 3, 1, 1, 1)
    std = torch.tensor([.458, .448, .45]).view(1, 3, 1, 1, 1)
    return (raw * std + mean).clamp(-1, 1)


def parameters(net, pruned, calibrate):
    weights = {}

    def add(name, *shape):
        weights[name] = torch.randn(shape) * .15

    def linear(name, left, right):
        add(name + ".weight", left, right)
        add(name + ".bias", left)

    for i, block in enumerate(net.transformer_blocks):
        for op, matrix in (("attn.out_proj", block.attn.to_out[0].weight), ("mlp.fc1", block.ff.net[0].proj.weight),
                           ("mlp.fc2", block.ff.net[2].weight)):
            path = f"blocks.{i}." + op
            if i == 0:
                rows, columns = matrix.shape
                add(path + ".lora_A.weight", 3, columns)
                add(path + ".lora_B.weight", rows, 3)
                update = weights[path + ".lora_B.weight"] @ weights[path + ".lora_A.weight"]
                dense = pruned[path + ".weight"] + update
            else:
                parts, dense, config = calibrate(torch.randn_like(matrix) * .05, "int8")
                for key, value in parts.items():
                    weights[path + "." + key] = value.contiguous()
                marker = json.dumps(config).encode("utf-8")
                weights[path + ".comfy_quant"] = torch.tensor(list(marker), dtype=torch.uint8)
            matrix.copy_(torch.cat(dense.chunk(2)[::-1]) if op == "mlp.fc1" else dense)
    for key, value in pruned.items():
        if ".adaln_proj.linear." in key or key.startswith(("final_layer.norm.", "final_layer.video_out.")):
            # These unsplit tensors are references to the original PyTorch module.
            value.add_(torch.randn_like(value) * .35)
            weights[key] = value.clone()

    linear("dwd_norm_out.linear", 128, 8)
    base = "dwd_pixel_refiner."
    add(base + "register_tokens", 1, 2, 32)
    linear(base + "feature_expand", 128, 64)
    add(base + "norm_out.weight", 32)
    add(base + "norm_out.bias", 32)
    linear(base + "first_frame_proj_out", 768, 32)
    linear(base + "proj_out", 3072, 32)
    for i in range(2):
        path = base + f"blocks.{i}."
        for name in ("scale1", "scale2", "norm1.weight", "norm2.weight"):
            add(path + name, 32)
            weights[path + name].add_(.7)
        linear(path + "attn.to_qkv", 96, 32)
        linear(path + "attn.to_out", 32, 32)
        linear(path + "ff.w1", 128, 32)
        linear(path + "ff.w2", 32, 64)
    return weights


def render(root, net, prompt, weights):
    requested, h, w = 37, 2, 10
    n = align_num_frames(requested, 17, 5)
    frames, samples = video_latent_num_frames(n, 17, 5), audio_latent_num_frames(n)
    rng = torch.Generator(device="cpu").manual_seed(42)
    video = patchify_video_latents(torch.randn((1, 2, frames, h, w), generator=rng), (1, 2, 2))
    audio = torch.randn((samples * 2, 4), generator=rng)
    positions, tags, vi, ai, ti, _, _ = MiniMaxH3PrepareLayoutStep.build_packed_sequence(
        torch.ones(prompt.shape[1], dtype=torch.long), frames, h, w, samples, (1, 2, 2), 2, 2, 0)

    raw = torch.linspace(.96, .96 * .45 / 2.45, 3)
    v = torch.cat([12 * raw / (1 + 11 * raw), torch.zeros(1)])
    a = torch.cat([6 * raw / (1 + 5 * raw), torch.zeros(1)])
    torch.testing.assert_close(v[:-1], torch.tensor([.996540, .940435, .719800]), atol=1e-6, rtol=0.)
    capture = []
    handle = net.transformer_blocks[-1].register_forward_hook(lambda _, inputs, outputs: capture.append(outputs))
    for i in range(3):
        levels, rows = MiniMaxH3SetTimestepsStep.build_row_timesteps(
            vi, ai, 0, 0, ti.numel(), float(1 - v[i]), float(1 - a[i]), 0., 0.)
        image_delta, audio_delta = net(video[None], audio[None], prompt, levels, rows, tags, positions, vi, ai, ti,
                                       return_dict=False)
        video += image_delta[0] * (v[i] - v[i + 1])
        audio += audio_delta[0] * (a[i] - a[i + 1])
    handle.remove()
    scale, bias = F.linear(F.silu(net.time_embedder.rows[rows[vi]]),
                           weights["dwd_norm_out.linear.weight"], weights["dwd_norm_out.linear.bias"]).chunk(2, -1)
    features = F.layer_norm(capture[-1][0, vi], [64], eps=1e-5) * (1 + scale) + bias
    pixels = decode(features, (frames, h // 2, w // 2), weights)
    assert pixels.shape == (1, 3, n, 32, 160)
    readout = features.view(1, frames, h // 2, w // 2, 64).permute(0, 4, 1, 2, 3)
    for name, value in (("text", prompt), ("audio.latents", audio), ("text.latents", readout),
                        ("text.frames", pixels[:, :, :requested])):
        print("direct", name, value.shape, float(value.abs().max()))
        value.contiguous().numpy().tofile(root / (name + ".f32"))


def generate(root, net, pruned, prompt, calibrate):
    folder = root / "pruned" / "diffusion_models"
    folder.mkdir(parents=True)
    file = "minimax_h3_ref2va_pruned_bf16.safetensors"
    save_file(pruned, folder / file)
    overlay = root / "direct"
    overlay.mkdir()
    weights = parameters(net, pruned, calibrate)
    mode = {"mode": "grid", "type": "DX"}
    attrs = dict(policy_config=json.dumps({"image": mode, "audio": mode}),
                 pih3_perfected_base=file, dwd_perfected_export_mode="mixed_fp16_dwd",
                 dwd_perfected_quantized_layers="3")
    save_file(weights, overlay / "pixels.safetensors", metadata=attrs)
    save_file(weights, overlay / "wrong.safetensors", metadata={**attrs, "pih3_perfected_base": "../other.safetensors"})
    save_file(weights, overlay / "policy.safetensors", metadata={**attrs, "policy_config": "{}"})
    save_file({key: value for key, value in weights.items() if key != "blocks.0.mlp.fc1.lora_B.weight"},
              overlay / "partial.safetensors", metadata=attrs)
    render(overlay, net, prompt, weights)
