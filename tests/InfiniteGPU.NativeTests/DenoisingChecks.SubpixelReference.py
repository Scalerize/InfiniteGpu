"""The same small, normalized causal video decoder is used by two family regressions."""
import json
from safetensors.torch import save_file
import torch


def decoder(block, vae):
    channels, depth = [8, 8, 8, 16], [1, 1, 1, 1, 1]
    scaling, noise = [True] * 4, [False] * 5
    types = ["spatiotemporal", "spatiotemporal", "temporal", "spatial"]
    factor, residual = [2, 1, 1, 2], [False] * 4
    module = block(in_channels=4, block_out_channels=channels,
             layers_per_block=depth, spatio_temporal_scaling=scaling, inject_noise=noise, upsample_type=types,
             upsample_factor=factor, upsample_residual=residual, spatial_padding_mode="zeros", is_causal=False).eval()
    config = dict(_class_name="AutoencoderKLLTX2Video", decoder_block_out_channels=channels,
                  decoder_layers_per_block=depth, decoder_spatio_temporal_scaling=scaling, patch_size=4,
                  patch_size_t=1, out_channels=3, latent_channels=4, decoder_causal=False, decoder_inject_noise=noise,
                  decoder_spatial_padding_mode="zeros", spatial_compression_ratio=32, temporal_compression_ratio=8,
                  upsample_factor=factor, upsample_residual=residual, upsample_type=types, scaling_factor=1.5)
    (vae / "config.json").write_text(json.dumps(config))
    weights = {"decoder." + key: value for key, value in module.state_dict().items()}
    mean = torch.tensor([.1, -.2, .4, .3])
    std = torch.tensor([1.3, .7, .85, .95])
    weights.update(latents_mean=mean, latents_std=std)
    save_file(weights, vae / "diffusion_pytorch_model.safetensors")
    return lambda x: module(x * std.view(1, 4, 1, 1, 1) / 1.5 + mean.view(1, 4, 1, 1, 1))
