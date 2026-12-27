"""Generate a small, independent diffusion reference from random CPU weights.

The reference trajectory follows CogVideoXPipeline and CogVideoXDDIMScheduler at
https://github.com/huggingface/diffusers/tree/cd4d0d8ffba6a434344c8836f3eebda96e5c49fe
Use diffusers 0.32.0, transformers 4.47.1, tokenizers 0.21.0, huggingface_hub
0.27.1 and PyTorch. No pretrained files, network access or model code are used.
Run python -I -B DenoisingChecks.CogReference.py NEW_DIRECTORY [SITE_PACKAGES]
then InfiniteGPU.NativeTests denoising --cog NEW_DIRECTORY.
"""
import json
import os
import pathlib
import sys

os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["TRANSFORMERS_OFFLINE"] = "1"
if len(sys.argv) == 3:
    sys.path.insert(0, str(pathlib.Path(sys.argv[2]).resolve(strict=True)))

import torch
from diffusers import CogVideoXTransformer3DModel, AutoencoderKLCogVideoX, CogVideoXDDIMScheduler
from diffusers.pipelines.cogvideo.pipeline_cogvideox import CogVideoXPipeline
from tokenizers import Tokenizer, models, pre_tokenizers, processors
from transformers import T5EncoderModel, T5Config, PreTrainedTokenizerFast


@torch.inference_mode()
def generate(folder):
    torch.manual_seed(47)
    torch.set_num_threads(1)
    source = folder / "source"
    source.mkdir(parents=True)
    vocab = {"<unk>": 0, "</s>": 1, **{f"v{i}": i + 2 for i in range(30)}}
    tokens = Tokenizer(models.WordLevel(vocab, unk_token="<unk>"))
    tokens.pre_tokenizer = pre_tokenizers.WhitespaceSplit()
    tokens.post_processor = processors.TemplateProcessing(single="$A </s>", special_tokens=[("</s>", 1)])
    tokenizer = PreTrainedTokenizerFast(tokenizer_object=tokens, unk_token="<unk>", eos_token="</s>", pad_token="<unk>")
    (source / "tokenizer").mkdir()
    tokens.save(str(source / "tokenizer" / "tokenizer.json"))
    encoder = T5EncoderModel(T5Config(vocab_size=32, d_model=16, d_kv=8, num_heads=2,
                                      num_layers=2, d_ff=24, relative_attention_num_buckets=8,
                                      feed_forward_proj="gated-gelu", dropout_rate=0)).eval()
    model = CogVideoXTransformer3DModel(num_attention_heads=2, attention_head_dim=16,
                                        in_channels=4, out_channels=4, time_embed_dim=16,
                                        text_embed_dim=16, num_layers=2, max_text_seq_length=12,
                                        sample_width=12, sample_height=12, sample_frames=17,
                                        use_rotary_positional_embeddings=True).eval()
    vae = AutoencoderKLCogVideoX(block_out_channels=(32, 32, 64, 64), layers_per_block=1,
                                latent_channels=4, sample_width=64, sample_height=32, scaling_factor=0.7).eval()
    schedule = CogVideoXDDIMScheduler(clip_sample=False, prediction_type="v_prediction",
                                    timestep_spacing="trailing", rescale_betas_zero_snr=True,
                                    snr_shift_scale=1.0)
    for name, component in (("text_encoder", encoder), ("transformer", model),
                            ("vae", vae), ("scheduler", schedule)):
        component.save_pretrained(source / name)

    description = {
        "_class_name": "CogVideoXPipeline",
        "scheduler": ["diffusers", "CogVideoXDDIMScheduler"],
        "text_encoder": ["transformers", "T5EncoderModel"],
        "tokenizer": ["transformers", "T5TokenizerFast"],
        "transformer": ["diffusers", "CogVideoXTransformer3DModel"],
        "vae": ["diffusers", "AutoencoderKLCogVideoX"]
    }
    (source / "model_index.json").write_text(json.dumps(description))
    pipeline = CogVideoXPipeline(tokenizer, encoder, vae, model, schedule)
    prompt = "v1 v4 v8"
    positive, negative = pipeline.encode_prompt(prompt, max_sequence_length=12)
    text = torch.cat((negative, positive))
    video = pipeline(prompt_embeds=positive, negative_prompt_embeds=negative, max_sequence_length=12,
                     width=64, height=32, num_frames=17, num_inference_steps=5, guidance_scale=5,
                     generator=torch.Generator().manual_seed(42), output_type="latent")
    latents = video.frames.permute(0, 2, 1, 3, 4)
    decoded = vae.decode(latents / vae.config.scaling_factor, return_dict=False)[0]
    for name, tensor in (("text", text), ("text.latents", latents), ("text.frames", decoded)):
        print(name, tensor.shape)
        tensor.contiguous().numpy().tofile(folder / (name + ".f32"))


if __name__ == "__main__":
    generate(pathlib.Path(sys.argv[1]))
