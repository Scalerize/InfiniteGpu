"""Generate the offline PyTorch reference for denoising --parallel VIDEO_FIXTURE.

Use Python -I -B DenoisingChecks.ParallelReference.py CHECKOUT NEW_DIRECTORY.
Use DenoisingChecks.Reference.py's Wan checkout and packages. Under CHECKOUT/pan,
place the specified FastVideo files from hao-ai-lab/FastVideo at
59bc24d5e2b18149eb507d0e030b5468937a7a3f and modeling_qwen3_5.py from transformers 5.8.0
(huggingface/transformers at 049d2bf1220747b6d39e2a978b9f5fe0defa1dca).
All parameters and tokens are synthetic. No network or third-party model is used.
"""
from __future__ import annotations

import ast
import contextlib
from dataclasses import dataclass
import functools
import hashlib
import math
from pathlib import Path
import runpy
import sys
from types import SimpleNamespace
import warnings

import numpy as np
from PIL import Image
from safetensors.torch import save_file
from tokenizers import Tokenizer, models, pre_tokenizers
import torch
from torch import nn
import torch.nn.functional as F

COMMON = runpy.run_path(str(Path(__file__).with_name("DenoisingChecks.Reference.py")))
save_json, save_tensor = COMMON["save_json"], COMMON["save_tensor"]
SOURCES = {
    "modeling_qwen3_5.py": "641da34484f6b9769e28615c680cc4e3202afbf5bdbf1da7d56d5a3d678918c7",
    "fastvideo/layers/pdd.py": "5d58d09a70748951dc025556fbe5888c20413efaf4378ab8eb3126ef9c021ae0",
    "fastvideo/layers/rotary_embedding.py": "f05e74cfc0313b3b22a6ba19e7f014ab183549c8cbcdd0d9f9f7df93122258c4",
    "fastvideo/layers/visual_embedding.py": "370748bb344f908305886bdf8d5807a33a3fe6778ac0072fef55791cecfa03f5",
    "fastvideo/attention/backends/video_sparse_attn.py": "6f05e429129bb131532f42e24aa868bd7752f6600bc958ea66934b6390157fc2",
    "fastvideo/attention/backends/video_sparse_attn_h3.py": "98703c8ac454072b6bbcd1d07b613163be9b3c1e421fe6016e90b542edc21cdd",
    "fastvideo/models/dits/pan2.py": "4a905cb4427611028bdffccb393afe0e354e2d035387fea8074e55644f23b0a0",
    "fastvideo/pipelines/basic/pan2/pdd_denoising.py": "6eab906822bb3266ea92956a27a1cd38a786ecdfaa7d68cd219c31d38a8e6be0",
    "fastvideo-kernel/vsa2_train/reference.py": "abddc95dc16b9421e5960cc8061b8804098d28e4351cd928170a116395c4a9c8",
}


# Single-rank CPU equivalents of the infrastructure surrounding the upstream graph.
class ReplicatedLinear(nn.Linear):
    def __init__(self, size, output, bias=True, skip_bias_add=False, **kwargs):
        super().__init__(size, output, bias=bias)
        self.quant_method = object()
        self.skip_bias_add = skip_bias_add

    def forward(self, x):
        return super().forward(x), None


class MLP(nn.Module):
    def __init__(self, size, inner, output=None, act_type=None, **kwargs):
        super().__init__()
        self.fc_in = nn.Linear(size, inner)
        self.fc_out = nn.Linear(inner, output or size)
        assert act_type in {"silu", "gelu_pytorch_tanh"}
        self.activation = nn.SiLU() if act_type == "silu" else nn.GELU(approximate="tanh")

    def forward(self, x):
        return self.fc_out(self.activation(self.fc_in(x)))


class BaseDiT(nn.Module):
    def __init__(self, config, **kwargs):
        super().__init__()
        self.config = config

    def __post_init__(self):
        pass


class LocalAttention(nn.Module):
    def __init__(self, **kwargs):
        super().__init__()

    def forward(self, q, k, v):
        return F.scaled_dot_product_attention(*(x.transpose(1, 2) for x in (q, k, v))).transpose(1, 2)


def sparse(q, k, v, gate, grid, reverse):
    text = q.size(1) - math.prod(grid)
    layout = Layout(text, grid)
    _, slots, offset, tiles = _vsa2_segment_geometry((grid, text), q.device, reverse)
    scale = q.size(-1) ** -0.5

    def pack(x):
        padded = torch.zeros(1, layout.seq, *x.shape[2:])
        padded[:, slots[:x.size(1)]] = x
        return padded.transpose(1, 2).unflatten(2, (layout.blocks, 128))

    a, b, c, g = (pack(x) for x in (q, k, v, gate))
    scores = router_scores(a[:, :, offset:], b[:, :, offset:], row_valid(layout)[offset:], scale)
    mask = select_blocks(scores, compute_topk(0.9, tiles))
    result, _ = forward(a, b, c, g, layout, mask, scale)
    return result.flatten(2, 3).transpose(1, 2)[:, slots]


class DistributedAttention_VSA(LocalAttention):
    def forward(self, q, k, v, length, freqs_cis, replicated_q, replicated_k, replicated_v, gate_compress):
        cos, sin = (a[None, :, None, :] for a in freqs_cis)

        def rotate(x):
            a, b = x.unflatten(-1, (-1, 2)).unbind(-1)
            return torch.stack((a * cos - b * sin, b * cos + a * sin), -1).flatten(-2)

        query, key, value = (torch.cat(pair, dim=1) for pair in (
            (rotate(q), replicated_q), (rotate(k), replicated_k), (v, replicated_v)))
        output = sparse(query, key, value, gate_compress, (3, 1, 2), True)
        return output[:, :length], output[:, length:]


def load_reference(root):
    # Read only hash-verified definitions. Skip all external imports, model loaders,
    # registry, distributed initialization and accelerated extensions.
    env = dict(globals(), causal_conv1d_fn=None, causal_conv1d_update=None, chunk_gated_delta_rule=None,
               fused_recurrent_gated_delta_rule=None, FusedRMSNormGated=None, is_fast_path_available=True,
               ACT2FN={"silu": F.silu}, dynamic_rope_update=lambda fn: fn, use_kernelized_func=lambda _: lambda fn: fn,
               ALL_ATTENTION_FUNCTIONS=SimpleNamespace(get_interface=lambda _, fn: fn),
               GradientCheckpointingLayer=nn.Module, maybe_autocast=torch.autocast, RMSNorm=nn.RMSNorm,
               get_attn_backend=lambda *a, **k: SimpleNamespace(get_name=lambda: "VIDEO_SPARSE_ATTN_H3"),
               PAN2VideoConfig=lambda: SimpleNamespace(_fsdp_shard_conditions=[], _compile_conditions=[],
                   _supported_attention_backends=[], param_names_mapping={}, reverse_param_names_mapping={},
                   lora_param_names_mapping={}), get_compute_dtype=lambda: torch.float32,
               get_sp_world_size=lambda: 1, UnquantizedLinearMethod=object, _VSA2_TILE_SHAPE=(4, 4, 8),
               sequence_model_parallel_shard=lambda x, dim: (x, x.size(dim)),
               sequence_model_parallel_all_gather_with_unpad=lambda x, *a, **k: x)

    def load(name, operations, constants=()):
        source = (root / "pan" / name).read_text(encoding="utf-8").rstrip().encode("utf-8") + b"\n"
        if hashlib.sha256(source).hexdigest() != SOURCES[name]:
            raise ValueError(f"{name} differs from the pinned test source")
        tree = ast.parse(source, filename=name)
        tree.body = [node for node in tree.body
                     if (isinstance(node, (ast.ClassDef, ast.FunctionDef)) and node.name in operations)
                     or (isinstance(node, ast.Assign) and isinstance(node.targets[0], ast.Name)
                         and node.targets[0].id in constants)]
        exec(compile(tree, filename=name, mode="exec"), env)

    load("modeling_qwen3_5.py", {"Qwen3_5TextRotaryEmbedding", "Qwen3_5RMSNormGated",
         "apply_mask_to_padding_states", "torch_causal_conv1d_update", "l2norm", "torch_chunk_gated_delta_rule",
         "torch_recurrent_gated_delta_rule", "Qwen3_5GatedDeltaNet", "rotate_half", "apply_rotary_pos_emb",
         "repeat_kv", "eager_attention_forward", "Qwen3_5Attention", "Qwen3_5MLP", "Qwen3_5RMSNorm",
         "Qwen3_5DecoderLayer"})
    load("fastvideo-kernel/vsa2_train/reference.py", {"Layout", "tile_positions", "row_valid", "window_of_slot",
         "block_means", "window_means", "coarse_branch", "router_scores", "select_blocks", "block_mask",
         "Recompute", "_attend", "fine_branch", "forward"}, {"TILE", "WINDOW", "ROWS", "FINE_BATCH_PAIRS",
         "ROUTER_CHUNK_ELEMENTS"})
    load("fastvideo/attention/backends/video_sparse_attn_h3.py", {"_vsa2_row_valid", "_vsa2_segment_geometry"})
    load("fastvideo/attention/backends/video_sparse_attn.py", {"compute_topk"})
    load("fastvideo/layers/visual_embedding.py", {"PatchEmbed", "TimestepEmbedder", "timestep_embedding"})
    load("fastvideo/layers/rotary_embedding.py", {"get_1d_rotary_pos_embed"})
    load("fastvideo/layers/pdd.py", {"validate_finite_nonzero", "validate_positive_int", "validate_pdd_steps",
         "shifted_noise_amount", "shifted_noise_delta", "PDDModalitySchedule", "pdd_fine_grid", "PDDSamplingPlan",
         "build_pdd_sampling_plan", "PDDReplicatedLinear", "fuse_pdd_heads"}, {"CHANNEL_LAYOUTS", "PDD_GRID_MAX_T"})
    load("fastvideo/pipelines/basic/pan2/pdd_denoising.py", {"pan2_pdd_transformer_timestep"}, {"_TIMESTEP_SCALE"})
    load("fastvideo/models/dits/pan2.py", {"PAN2SwiGLU", "PAN2RefinerAttention", "PAN2TokenRefinerBlock",
         "PAN2AdaLayerNormZero", "PAN2AdaLayerNormOut", "PAN2Attention", "PAN2TransformerBlock",
         "PAN2Transformer3DModel"})
    globals().update({name: value for name, value in env.items() if name not in globals()})


def prompt(root):
    text = dict(model_type="qwen3_5_text", vocab_size=64, hidden_size=32, num_hidden_layers=4,
                layer_types=["linear_attention", "full_attention"] * 2, intermediate_size=40,
                num_attention_heads=2, num_key_value_heads=1, head_dim=16, max_position_embeddings=2048,
                linear_num_key_heads=1, linear_num_value_heads=2, linear_key_head_dim=8,
                linear_value_head_dim=8, linear_conv_kernel_dim=4, hidden_act="silu", attention_bias=False,
                attn_output_gate=True, tie_word_embeddings=False, attention_dropout=0, rms_norm_eps=1e-6,
                rope_parameters=dict(rope_theta=10000000, rope_type="default", partial_rotary_factor=0.5,
                                     mrope_interleaved=True, mrope_section=[2, 1, 1]))
    config = SimpleNamespace(**text, _attn_implementation="eager")
    tower = nn.Module()
    tower.embed_tokens = nn.Embedding(config.vocab_size, config.hidden_size)
    tower.layers = nn.ModuleList(Qwen3_5DecoderLayer(config, i) for i in range(config.num_hidden_layers))
    tower.norm = Qwen3_5RMSNorm(config.hidden_size)
    for name, p in tower.named_parameters():
        if "norm" in name:
            nn.init.normal_(p, mean=1 if "linear_attn.norm" in name else 0, std=0.15)
    tower.eval()
    save_json(root / "text_encoder/config.json", text)
    save_file(tower.state_dict(), root / "text_encoder/model.safetensors")
    words = ["<unk>", "v1", "v4", "v8", "user", "system", "assistant", "<think>", "helpful"]
    tok = Tokenizer(models.WordLevel({w: i for i, w in enumerate(words)}, unk_token="<unk>"))
    tok.add_special_tokens(["<|im_start|>", "<|im_end|>"])
    tok.pre_tokenizer = pre_tokenizers.WhitespaceSplit()
    tok.save(str(root / "tokenizer/tokenizer.json"))
    header = "<|im_start|>system\nYou are a helpful assistant. Generate the video with the following instructions.<|im_end|>\n<|im_start|>user\n"
    ids = torch.tensor([tok.encode(header + "v1 v4 v8<|im_end|>\n<|im_start|>assistant\n<think>\n").ids])
    length = ids.size(1)
    hidden = tower.embed_tokens(ids)
    rotation = Qwen3_5TextRotaryEmbedding(config)(hidden, torch.arange(length)[None])
    mask = torch.full((1, 1, length, length), float("-inf")).triu(1)
    for i, layer in enumerate(tower.layers[:-2]):
        hidden = layer(hidden, position_embeddings=rotation, attention_mask=mask if i == 1 else None)
    return hidden[:, len(tok.encode(header).ids):]


def denoiser(root):
    settings = dict(_class_name="PAN2Transformer3DModel", num_layers=2, num_refiner_layers=2,
                    num_attention_heads=2, attention_head_dim=12, text_embed_dim=32, mlp_ratio=2,
                    context_mlp_ratio=1.5, refiner_mlp_ratio=2, in_channels=97, out_channels=48,
                    patch_size=[1, 2, 2], rope_temporal_scale=2/3, rope_theta=256, rope_axes_dim=[4, 4, 4],
                    pdd_steps=32)
    config = SimpleNamespace(**settings, num_channels_latents=48, prefix="")
    model = PAN2Transformer3DModel(config, settings).eval()
    for name, value in model.named_parameters():
        if "scale_shift" in name or "type_embedding" in name:
            nn.init.normal_(value, std=0.25)
    state = {}
    for key, value in model.state_dict().items():
        key = key.replace("x_embedder.proj.", "x_embedder.").replace("context_norm.", "context_embedder.0.")
        key = key.replace("context_proj.", "context_embedder.1.").replace("attn.to_out.", "attn.to_out.0.")
        key = key.replace("time_embedder.mlp.fc_in.", "time_embedder.linear_1.")
        key = key.replace("time_embedder.mlp.fc_out.", "time_embedder.linear_2.")
        key = key.replace(".fc_in.", ".net.0.proj.").replace(".fc_out.", ".net.2.")
        if "qkv" in key:
            for field, part in zip("qkv", value.chunk(3)):
                state[key.replace("qkv", field)] = part.clone()
        else:
            state[key] = value
    save_file(state, root / "transformer/model.safetensors")
    save_json(root / "transformer/config.json", settings)
    return model


@torch.inference_mode()
def generate(root, output):
    load_reference(root)
    refs = {name: COMMON["load_reference"](root, name) for name in COMMON["SOURCES"]}
    COMMON["generate"](refs, output, "ti2v")
    vae = refs["modules/vae2_2.py"]
    codec = vae.WanVAE_(dim=8, dec_dim=8, z_dim=48, temperal_downsample=[False, True, True]).eval()
    codec.load_state_dict(torch.load(output / "ti2v/source/aux_a.pth", map_location="cpu", weights_only=True))
    scale = [vae.mean, vae.std.reciprocal()]
    source = output / "model"
    modules = dict(transformer="PAN2Transformer3DModel", text_encoder="Qwen3_5TextModel", vae="AutoencoderKLWan",
                   scheduler="FlowMatchEulerDiscreteScheduler", tokenizer="Qwen2Tokenizer")
    manifest = dict(_class_name="PAN2ModularPipeline", _blocks_class_name="PAN2Blocks")
    for role, name in modules.items():
        descriptor = ["transformers" if role in {"tokenizer", "text_encoder"} else "diffusers", name]
        manifest[role] = [*descriptor, dict(type_hint=descriptor, subfolder=role,
                              pretrained_model_name_or_path="original/export", variant=None, revision=None)]
        (source / role).mkdir(parents=True)
    save_json(source / "modular_model_index.json", manifest)
    save_json(source / "scheduler/scheduler_config.json",
              dict(_class_name="FlowMatchEulerDiscreteScheduler", num_train_timesteps=1000, shift=9))
    indices = list(range(0, 33, 4))
    save_json(source / "fastvideo_inference.json", dict(
        schema="pan2-pdd-inference-contract-v1", model_type="pan2", transformer_component="transformer",
        conditioning="first_latent_frame", pdd_step_indices=indices, grid_max_t=0.999, pdd_steps=32,
        num_inference_steps=8, transformer_forwards=8, video_scheduler_shift=9, guidance_scale=1,
        precision_decoding="float32", attention_backend="VIDEO_SPARSE_ATTN_H3", vsa_variant="vsa2",
        vsa_tile_size=128, vsa_tile_policy=["first", "last", "last"], vsa_sparsity=0.9,
        vsa_compress_text_keys=True))
    torch.manual_seed(643)
    features = prompt(source)
    model = denoiser(source)
    save_tensor(output / "text.f32", features)
    # This resize creates an odd difference of three pixels. A floor crop
    # instead of round-to-even shifts the image by one pixel.
    image = Image.fromarray(torch.randint(256, (41, 86, 3), dtype=torch.uint8).numpy())
    image.save(output / "input.png")
    image = image.resize((67, 32), Image.Resampling.LANCZOS).crop((2, 0, 66, 32))
    frame = torch.from_numpy(np.array(image)).float().permute(2, 0, 1) / 255 * 2 - 1
    latent = codec.encode(frame[None, :, None], scale)
    save_tensor(output / "image.f32", latent)
    plan = build_pdd_sampling_plan(indices, {"video": PDDModalitySchedule(9)}, device="cpu")
    for name in ["text", "image"]:
        noise = torch.randn(1, 48, 3, 2, 4, generator=torch.Generator().manual_seed(42))
        state = noise * plan.node_sigmas["video"][:1].float()
        condition = torch.zeros(1, 49, 3, 2, 4)
        if name == "image":
            condition[:, :48, :1] = latent
            condition[:, 48:, :1] = 1
        for step in range(plan.num_steps):
            start, end = plan.block(step)
            time = pan2_pdd_transformer_timestep(plan.fine_grid[start:start+1], 9)
            with model.fuse_pdd_block(start, end, plan.integration_weights, torch.float32):
                pred = model(torch.cat((state, condition), dim=1), features, time)
            state += pred * plan.integration_weights["video"][start:end].sum().float()
        save_tensor(output / f"{name}.latents.f32", state)
        save_tensor(output / f"{name}.frames.f32", codec.decode(state, scale))
        print(name, features.shape, state.shape)
    # Multiple partial visual tiles (T,H,W), two text blocks and two heads.
    grid = (5, 5, 9)
    visual = math.prod(grid)
    samples = [torch.randn(1, visual + 131, 2, 8) for _ in range(3)]
    gate = torch.randn(1, visual, 2, 8)
    for name, value in zip("qkvg", [*samples, gate]):
        save_tensor(output / f"attention.{name}.f32", value)
    for reverse, key in [(True, "first"), (False, "last")]:
        save_tensor(output / f"attention.{key}.f32", sparse(*samples, gate, grid, reverse))


if __name__ == "__main__":
    torch.set_num_threads(1)
    warnings.filterwarnings("ignore", message=".*CUDA is not available.*")
    target = Path(sys.argv[2])
    target.mkdir(parents=True)
    generate(Path(sys.argv[1]), target)
