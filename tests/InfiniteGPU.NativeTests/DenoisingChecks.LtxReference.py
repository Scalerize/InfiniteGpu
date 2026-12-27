"""Generate a small, fully offline LTX-2.3 PyTorch regression.

python -I -B DenoisingChecks.LtxReference.py NEW_DIRECTORY [SITE_PACKAGES...]
PyTorch 2.4.1 CPU, transformers 4.57.3, huggingface-hub 0.36.0,
diffusers 0.38.0 (275869dcae4ebcfee6a80253fdabc56033335020). All weights
and the entire tokenizer are generated locally. No checkpoint is downloaded.
Set WORLDFLOW_REFERENCE_ROOT to a local source tree (see LtxStateReference)
for the single-file variants and WorldFlow fd9d8abfc014771ce07a239b8179a206096d86b0.
LTX_ADAPTERS=1 checks a dense PyTorch merge over both modalities.
LTX_CHECKPOINT_ADAPTERS=1 checks native adapter pairs on full, distilled and mixed-FP8 exports.
LTX_UNIFIED=1 uses torch 2.10.0, diffusers 0.43.0 (423ab90580b2847998591669b8326f47b6d14d8b),
transformers 5.11.0 (e7b5b964e6f64923f2770208178f3ed367978895) and the component
layout in diffusers scripts/convert_ltx2_to_diffusers.py at 0fe91f0368fa636e43701120873fd4270a2e0915.
"""
import json
import os
from pathlib import Path
from runpy import run_path
import sys
from unittest.mock import patch

os.environ.update({"HF_HUB_OFFLINE": "1", "TRANSFORMERS_OFFLINE": "1", "DIFFUSERS_OFFLINE": "1", "OMP_NUM_THREADS": "1"})
unified = os.environ.get("LTX_UNIFIED") == "1"
sys.path[:0] = [str(Path(site).resolve(strict=True)) for site in sys.argv[2:]]
import numpy as np
from safetensors.torch import save_file
from tokenizers import Tokenizer, models, pre_tokenizers, processors
import torch
from transformers import Gemma3TextConfig, Gemma3TextModel


def cuda_guard(register):
    # Torch 2.4 cannot infer a schema from CUDA FlashAttention 3's deferred
    # annotations. This CPU reference exclusively uses PyTorch's built-in SDPA.
    def wrapped(name, *args, **kwargs):
        if str(name).startswith("_diffusers_flash_attn_3::"):
            return lambda method: method
        return register(name, *args, **kwargs)
    return wrapped


with patch.object(torch.library, "custom_op", cuda_guard(torch.library.custom_op)), \
        patch.object(torch.library, "register_fake", cuda_guard(torch.library.register_fake)):
    import diffusers.models.attention_dispatch
from diffusers.models.transformers.transformer_ltx2 import LTX2VideoTransformer3DModel
if unified:
    from diffusers.models.condition_embedders.condition_embedder_ltx2 import LTX2TextConnectors
    from transformers.models.gemma4_unified.modeling_gemma4_unified import Gemma4UnifiedTextModel, Gemma4UnifiedTextConfig
else:
    from diffusers.pipelines.ltx2.connectors import LTX2TextConnectors
from diffusers.models.autoencoders.autoencoder_kl_ltx2 import LTX2VideoDecoder3d
from diffusers.schedulers.scheduling_flow_match_euler_discrete import FlowMatchEulerDiscreteScheduler


def config(folder, **settings):
    (folder / "config.json").write_text(json.dumps(settings), encoding="utf-8")


def encoder(folder):
    tokens = ["[PAD]", "[UNK]", "<bos>"] + [f"v{x}" for x in range(29)]
    tokenizer = Tokenizer(models.WordLevel({key: i for i, key in enumerate(tokens)}, unk_token="[UNK]"))
    tokenizer.pre_tokenizer = pre_tokenizers.Whitespace()
    tokenizer.post_processor = processors.TemplateProcessing(single="<bos> $A", special_tokens=[("<bos>", 2)])
    tokenizer.save(str(folder / "tokenizer" / "tokenizer.json"))
    common = dict(hidden_size=16, intermediate_size=40, num_attention_heads=2, head_dim=8,
        num_key_value_heads=1, max_position_embeddings=2048, vocab_size=len(tokens), sliding_window=3)
    if unified:
        settings = Gemma4UnifiedTextConfig(**common, num_hidden_layers=4, global_head_dim=16,
            layer_types=["sliding_attention", "full_attention"] * 2, attention_k_eq_v=True,
            num_global_key_value_heads=1, num_kv_shared_layers=2, use_double_wide_mlp=True)
    else:
        settings = Gemma3TextConfig(**common, num_hidden_layers=3,
            layer_types=["sliding_attention", "full_attention", "sliding_attention"],
            query_pre_attn_scalar=8, rope_scaling={"rope_type": "linear", "factor": 4.0})
    settings._attn_implementation = "eager"
    text = (Gemma4UnifiedTextModel if unified else Gemma3TextModel)(settings).eval()
    folder = folder / "text_encoder"
    if unified:
        for i, block in enumerate(text.layers):
            block.layer_scalar.fill_(1.03 + i / 13)
            block.self_attn.q_norm.weight.mul_(.81)
        config(folder, model_type="gemma4_unified", architectures=["Gemma4UnifiedForConditionalGeneration"],
               text_config=settings.to_dict())
    else:
        config(folder, model_type="gemma3", architectures=["Gemma3ForConditionalGeneration"], text_config=settings.to_dict())
    prefix = "model.language_model." if unified else "language_model.model."
    save_file({prefix + key: value for key, value in text.state_dict().items()}, folder / "model.safetensors")
    prompts = [tokenizer.encode(t).ids for t in ("v1 v4 v8", "")]
    ids = torch.tensor([[0] * (12 - len(prompt)) + prompt for prompt in prompts])
    mask = (ids != 0).long()
    layers = text(input_ids=ids, attention_mask=mask, output_hidden_states=True).hidden_states
    return torch.stack(layers, dim=-1), mask


@torch.no_grad()
def generate(root):
    root.mkdir(exist_ok=False)
    torch.manual_seed(138)
    torch.set_num_threads(1)
    model = root / "library"
    for role in ("transformer", "connectors", "vae", "audio_vae", "text_encoder", "tokenizer", "scheduler"):
        (model / role).mkdir(parents=True)
    index = dict(_class_name="LTX2Pipeline", text_encoder=["transformers", "Gemma3ForConditionalGeneration"],
        tokenizer=["transformers", "GemmaTokenizerFast"], vae=["diffusers", "AutoencoderKLLTX2Video"],
        audio_vae=["diffusers", "AutoencoderKLLTX2Audio"], connectors=["diffusers", "LTX2TextConnectors"],
        transformer=["diffusers", "LTX2VideoTransformer3DModel"], scheduler=["diffusers", "FlowMatchEulerDiscreteScheduler"])
    if unified:
        index.update(text_encoder=["transformers", "Gemma4UnifiedForConditionalGeneration"],
            tokenizer=["transformers", "Gemma4Tokenizer"], processor=["transformers", "Gemma4UnifiedProcessor"])
    (model / "model_index.json").write_text(json.dumps(index))
    config(model / "audio_vae", _class_name="AutoencoderKLLTX2Audio", sample_rate=16000, mel_hop_length=160,
           latent_channels=8, mel_bins=4)
    shared = run_path(str(Path(__file__).with_name("DenoisingChecks.SubpixelReference.py")))
    decode = shared["decoder"](LTX2VideoDecoder3d, model / "vae")
    text, mask = encoder(model)
    bridge = LTX2TextConnectors(caption_channels=16, text_proj_in_factor=text.size(-1), video_connector_num_attention_heads=2,
        video_connector_attention_head_dim=16, video_connector_num_layers=2, video_connector_num_learnable_registers=4,
        video_gated_attn=True, audio_connector_num_attention_heads=2, audio_connector_attention_head_dim=8,
        audio_connector_num_layers=2, audio_connector_num_learnable_registers=4, audio_gated_attn=True, rope_type="split",
        per_modality_projections=True, video_hidden_dim=32, audio_hidden_dim=16, proj_bias=True).eval()
    transformer = LTX2VideoTransformer3DModel(in_channels=4, out_channels=4, num_attention_heads=2,
        attention_head_dim=16, cross_attention_dim=32, gated_attn=True, cross_attn_mod=True,
        audio_in_channels=8, audio_out_channels=8, audio_num_attention_heads=2, audio_attention_head_dim=8,
        audio_cross_attention_dim=16, audio_gated_attn=True, audio_cross_attn_mod=True, num_layers=2,
        caption_channels=3840 if unified else 16, rope_type="split", use_prompt_embeddings=False, perturbed_attn=True,
        **(dict(ff_bias=False, use_keyframes_abs_pos_embedding=True) if unified else {})).eval()
    for module, name in ((bridge, "connectors"), (transformer, "transformer")):
        module.save_config(str(model / name))
        save_file(module.state_dict(), model / name / "diffusion_pytorch_model.safetensors")

    video_prompt, audio_prompt, attention = bridge(text, mask)
    scheduler = FlowMatchEulerDiscreteScheduler(base_shift=.95, max_shift=2.05, base_image_seq_len=1024,
        max_image_seq_len=4096, shift_terminal=None if unified else .1, use_dynamic_shifting=not unified)
    scheduler.save_config(str(model / "scheduler"))
    if unified:
        scheduler.set_timesteps(sigmas=[1., .99375, .9875, .98125, .975, .909375, .725, .421875])
    else:
        scheduler.set_timesteps(sigmas=np.linspace(1., .2, 5), mu=2.05)
    inputs = (transformer, text, video_prompt, audio_prompt, attention, scheduler, decode)
    render(root, *inputs)
    if source := os.environ.get("WORLDFLOW_REFERENCE_ROOT"):
        native = run_path(str(Path(__file__).with_name("DenoisingChecks.LtxStateReference.py")))
        native["generate_states"](root, source, transformer, bridge, (video_prompt, audio_prompt), decode)
    if os.environ.get("LTX_ADAPTERS") == "1":
        factors = {}
        for path, module in transformer.named_modules():
            if not path.startswith("transformer_blocks.") or not path.endswith((".to_q", ".to_k", ".to_v", ".to_out.0")):
                continue
            a, b = torch.randn(3, module.in_features) * .05, torch.randn(module.out_features, 3) * .08
            factors["diffusion_model." + path + ".lora_A.weight"] = a
            factors["diffusion_model." + path + ".lora_B.weight"] = b
            module.weight.add_(b @ a, alpha=.75 * 4 / 3)
        assert len(factors) == 96
        (root / "adapters").mkdir()
        save_file(factors, root / "adapters" / "audio.safetensors")
        (root / "adapted").mkdir()
        render(root / "adapted", *inputs)


def render(root, transformer, text, video_prompt, audio_prompt, attention, scheduler, decode):
    rng = torch.Generator().manual_seed(42)
    video = torch.randn((1, 4, 2, 1, 2), generator=rng).flatten(2).transpose(1, 2)
    frames = round(9 / 8 * 25)
    sound = torch.randn((1, 8, frames, 1), generator=rng).transpose(1, 2).flatten(2)
    for i, timestep in enumerate(scheduler.timesteps):
        v, a = transformer(video.expand(2, -1, -1), sound.expand(2, -1, -1), video_prompt, audio_prompt,
            timestep.expand(2), sigma=timestep.expand(2), num_frames=2, height=1, width=2, fps=8,
            audio_num_frames=frames, encoder_attention_mask=attention, audio_encoder_attention_mask=attention,
            return_dict=False)
        def advance(x, velocity):
            sigma = scheduler.sigmas[i]
            positive, negative = (x - sigma * velocity).chunk(2)
            predicted = positive if unified else positive + 4 * (positive - negative)
            return x + (scheduler.sigmas[i + 1] - sigma) * ((x - predicted) / sigma)
        video, sound = advance(video, v), advance(sound, a)
    video = video.transpose(1, 2).reshape(1, 4, 2, 1, 2)
    for name, value in (("gemma", text[0:1, -4:]), ("text", video_prompt), ("audio", audio_prompt),
                        ("text.latents", video), ("audio.latents", sound), ("text.frames", decode(video))):
        print(name, value.shape, float(value.abs().max()))
        value.contiguous().numpy().tofile(root / (name + ".f32"))


if __name__ == "__main__":
    sdpa = torch.nn.functional.scaled_dot_product_attention

    def compatible_attention(*args, **kwargs):
        # The equal-head attention used here never requests GQA. The keyword
        # itself was added to torch after the CPU version used for this check.
        if kwargs.get("enable_gqa") is False:
            del kwargs["enable_gqa"]
        return sdpa(*args, **kwargs)

    with patch.object(torch.nn.functional, "scaled_dot_product_attention", compatible_attention):
        generate(Path(sys.argv[1]))
