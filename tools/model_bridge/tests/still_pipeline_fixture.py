"""Random tiny image diffusion components shared by two numerical tests."""

from __future__ import annotations

import torch

from video_fixtures import words


def image_pipeline():
    from diffusers import AutoencoderKL, DDIMScheduler, StableDiffusionPipeline, UNet2DConditionModel
    from transformers import CLIPTextConfig, CLIPTextModel

    torch.manual_seed(348)
    tokenizer = words()
    tokenizer.model_max_length = 8
    config = CLIPTextConfig(vocab_size=len(tokenizer), hidden_size=8, intermediate_size=16,
                            num_hidden_layers=1, num_attention_heads=2, max_position_embeddings=8,
                            pad_token_id=0, bos_token_id=1, eos_token_id=1)
    config._attn_implementation = "eager"
    encoder = CLIPTextModel(config).eval()
    unet = UNet2DConditionModel(
        sample_size=8, in_channels=4, out_channels=4, cross_attention_dim=8,
        block_out_channels=(8,), layers_per_block=1, norm_num_groups=4, attention_head_dim=2,
        down_block_types=("CrossAttnDownBlock2D",), up_block_types=("CrossAttnUpBlock2D",),
    ).eval()
    vae = AutoencoderKL(
        sample_size=16, in_channels=3, out_channels=3, latent_channels=4, mid_block_add_attention=False,
        block_out_channels=(8, 8), layers_per_block=1, norm_num_groups=4,
        down_block_types=("DownEncoderBlock2D",) * 2, up_block_types=("UpDecoderBlock2D",) * 2,
    ).eval()
    scheduler = DDIMScheduler(num_train_timesteps=16, clip_sample=False, steps_offset=1)
    return StableDiffusionPipeline(vae=vae, text_encoder=encoder, tokenizer=tokenizer, unet=unet,
                                   scheduler=scheduler, safety_checker=None, feature_extractor=None,
                                   requires_safety_checker=False)
