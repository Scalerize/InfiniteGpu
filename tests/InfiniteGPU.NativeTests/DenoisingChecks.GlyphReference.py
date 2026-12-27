"""Build offline glyph-conditioned video fixtures for denoising --glyph DIRECTORY.

Use the bridge venv (torch 2.10, Transformers 5.8, Diffusers 0.43).
All parameters and tokenizer data are local and generated under a fixed seed.
"""
import inspect
import json
import os
from pathlib import Path
import runpy
import sys

os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["TOKENIZERS_PARALLELISM"] = "false"

import numpy as np
import torch
from diffusers import AutoencoderKLHunyuanVideo15, FlowMatchEulerDiscreteScheduler, HunyuanVideo15Transformer3DModel
from diffusers.pipelines.hunyuan_video1_5.pipeline_hunyuan_video1_5 import HunyuanVideo15Pipeline
from safetensors.torch import save_file
from tokenizers import Tokenizer, models, normalizers, pre_tokenizers
from transformers import ByT5Tokenizer, PreTrainedTokenizerFast, T5Config, T5EncoderModel
from transformers.models.qwen2_5_vl.configuration_qwen2_5_vl import Qwen2_5_VLTextConfig
from transformers.models.qwen2_5_vl.modeling_qwen2_5_vl import Qwen2_5_VLTextModel


def write(folder, name, obj):
    folder.mkdir(parents=True, exist_ok=True)
    (folder / name).write_text(json.dumps(obj), encoding="utf-8")


def vocabulary(source):
    prompt = inspect.signature(HunyuanVideo15Pipeline._get_mllm_prompt_embeds).parameters["system_message"].default
    # Allocate exactly 108 tokens to the header, as with the public tokenizer.
    start = "<|im_start|>system\n" + prompt + "<|im_end|>\n<|im_start|>user\n"
    vocab = ["[PAD]", "[UNK]", "s", "v1", '"îlot"', "v8", "“îlot”", "<|im_end|>", "<|im_start|>assistant"]
    raw = Tokenizer(models.WordLevel({token: i for i, token in enumerate(vocab)}, unk_token="[UNK]"))
    raw.normalizer = normalizers.Replace(start, "s " * 108)
    raw.pre_tokenizer = pre_tokenizers.WhitespaceSplit()
    chat = "{% for m in messages %}{{ '<|im_start|>' + m['role'] + '\\n' + m['content'] + '<|im_end|>\\n' }}{% endfor %}"
    chat += "{% if add_generation_prompt %}{{ '<|im_start|>assistant\\n' }}{% endif %}"
    tok = PreTrainedTokenizerFast(tokenizer_object=raw, pad_token="[PAD]", unk_token="[UNK]", chat_template=chat)
    (source / "tokenizer").mkdir()
    raw.save(str(source / "tokenizer/tokenizer.json"))
    return tok


def original(folder, model, vae):
    pack = runpy.run_path(str(Path(__file__).with_name("DenoisingChecks.HunyuanReference.py")))["pack"]
    transformer = folder / "transformer/480p_t2v"
    write(folder, "config.json", dict(_class_name="HunyuanVideo_1_5_Pipeline", glyph_byT5_v2=True, byt5_max_length=256))
    write(transformer, "config.json", dict(
        _class_name="HunyuanVideo_1_5_DiffusionTransformer", ideal_task="t2v", ideal_resolution="480p",
        glyph_byT5_v2=True, guidance_embed=False, heads_num=2, hidden_size=32, concat_condition=True,
        in_channels=4, out_channels=4, is_reshape_temporal_channels=False, mlp_act_type="gelu_tanh",
        mlp_width_ratio=4, mm_double_blocks_depth=2, mm_single_blocks_depth=0, patch_size=[1, 1, 1],
        qk_norm=True, qk_norm_type="rms", qkv_bias=True, rope_dim_list=[4, 6, 6], rope_theta=256,
        text_pool_type=None, text_projection="single_refiner", text_states_dim=32, use_attention_mask=True,
        use_cond_type_embedding=True, use_meanflow=False, vision_states_dim=8))
    save_file(pack(model, glyph=True), transformer / "diffusion_pytorch_model.safetensors")
    codec = dict(vae.config)
    codec.update(_class_name="AutoencoderKLConv3D", ffactor_spatial=16, ffactor_temporal=4, shift_factor=None)
    write(folder / "vae", "config.json", codec)
    mapping = [(".mid_block.resnets.0.", ".mid.block_1."), (".mid_block.resnets.1.", ".mid.block_2."),
               (".mid_block.attentions.0.", ".mid.attn_1."), (".up_blocks.", ".up."),
               (".resnets.", ".block."), (".upsamplers.0.", ".upsample."),
               (".to_q.", ".q."), (".to_k.", ".k."), (".to_v.", ".v.")]
    state = {}
    for key, tensor in vae.state_dict().items():
        for before, after in mapping:
            key = key.replace(before, after)
        state[key] = tensor
    save_file(state, folder / "vae/diffusion_pytorch_model.safetensors")
    write(folder / "scheduler", "scheduler_config.json", dict(_class_name="FlowMatchDiscreteScheduler",
          reverse=True, num_train_timesteps=1000, shift=7.0, solver="euler", use_flux_shift=False))


@torch.no_grad()
def generate(folder):
    folder.mkdir(parents=True)
    torch.manual_seed(720)
    torch.set_num_threads(1)
    source = folder / "source"
    source.mkdir()
    tokenizer = vocabulary(source)
    encoder = Qwen2_5_VLTextModel(Qwen2_5_VLTextConfig(
        vocab_size=32, hidden_size=32, intermediate_size=48, num_hidden_layers=4,
        num_attention_heads=4, num_key_value_heads=2, max_position_embeddings=2048,
        rope_parameters={"rope_type": "default", "rope_theta": 1000000.0, "mrope_section": [2, 1, 1]})).eval()
    glyph = T5EncoderModel(T5Config(vocab_size=384, d_model=24, d_kv=4, d_ff=40, num_heads=3,
                                    num_layers=2, feed_forward_proj="gated-gelu")).eval()
    dit = HunyuanVideo15Transformer3DModel(in_channels=9, out_channels=4, num_attention_heads=2,
        attention_head_dim=16, num_layers=2, num_refiner_layers=2, text_embed_dim=32, text_embed_2_dim=24,
        image_embed_dim=8, rope_axes_dim=(4, 6, 6), task_type="t2v").eval()
    vae = AutoencoderKLHunyuanVideo15(latent_channels=4, block_out_channels=(8, 8, 16, 16, 16),
                                      layers_per_block=1).eval()
    for role, part in (("text_encoder", encoder), ("text_encoder_2", glyph), ("transformer", dit), ("vae", vae)):
        part.save_pretrained(source / role)
    tokenizer_2 = ByT5Tokenizer()
    FlowMatchEulerDiscreteScheduler(shift=5.0).save_pretrained(source / "scheduler")
    write(source, "model_index.json", dict(
        _class_name="HunyuanVideo15Pipeline", transformer=["diffusers", type(dit).__name__],
        vae=["diffusers", type(vae).__name__], scheduler=["diffusers", "FlowMatchEulerDiscreteScheduler"],
        guider=["diffusers", "ClassifierFreeGuidance"], text_encoder=["transformers", "Qwen2_5_VLTextModel"],
        text_encoder_2=["transformers", "T5EncoderModel"], tokenizer=["transformers", "Qwen2TokenizerFast"],
        tokenizer_2=["transformers", "ByT5Tokenizer"]))
    original(folder / "native", dit, vae)
    captions = ['v1 "îlot" v8 “îlot”', ""]
    embeddings, mask = HunyuanVideo15Pipeline._get_mllm_prompt_embeds(
        encoder, tokenizer, captions, torch.device("cpu"), tokenizer_max_length=12)
    shapes, bits = HunyuanVideo15Pipeline._get_byt5_prompt_embeds(
        tokenizer_2, glyph, captions, torch.device("cpu"), tokenizer_max_length=32)
    assert mask.sum(1).min() > 0 and bits.sum(1)[0] > 1 and bits.sum(1)[1] == 0
    for kind, shift in [("native", 7.0), ("source", 5.0)]:
        out = folder / (kind + "-reference")
        out.mkdir()
        schedule = FlowMatchEulerDiscreteScheduler(shift=shift)
        schedule.set_timesteps(sigmas=np.linspace(1.0, 0.0, 6)[:-1])
        latents = torch.randn((1, 4, 3, 2, 4), generator=torch.Generator().manual_seed(42))
        for t in schedule.timesteps:
            pixels = torch.cat((latents, torch.zeros((1, 5, 3, 2, 4))), dim=1)
            pred, null = dit(hidden_states=pixels.repeat(2, 1, 1, 1, 1), timestep=t.expand(2),
                encoder_hidden_states=embeddings, encoder_attention_mask=mask,
                encoder_hidden_states_2=shapes, encoder_attention_mask_2=bits,
                image_embeds=torch.zeros((2, 7, 8))).sample.chunk(2)
            latents = schedule.step(null + 5 * (pred - null), t, latents).prev_sample
        decoded = vae.decode(latents / vae.config.scaling_factor).sample
        for key, data in [("text", embeddings[:1, :mask[0].sum()]), ("pooled", shapes[:1, :bits[0].sum()]),
                          ("negative", embeddings[1:, :mask[1].sum()]), ("text.latents", latents), ("text.frames", decoded)]:
            assert torch.isfinite(data).all()
            data.float().contiguous().numpy().tofile(out / (key + ".f32"))
            print(kind, key, tuple(data.shape))


if __name__ == "__main__":
    generate(Path(sys.argv[1]))
