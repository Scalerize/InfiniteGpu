"""Validate a bounded, single-sample generation request before loading any ML library."""

from __future__ import annotations

from .contract import fields, number, require


def profile(task: str, values: dict) -> dict:
    require(task in ("text-to-video", "image-to-video", "text-to-image"), "unsupported_model")
    fields(values, "prompt negative_prompt height width num_frames num_inference_steps "
                   "max_sequence_length guidance_scale", "prompt")
    prompt = values["prompt"]
    negative = values.get("negative_prompt", "")
    require(type(prompt) is str and 0 < len(prompt) <= 4096 and prompt.strip()
            and type(negative) is str and len(negative) <= 4096)
    require(not any(0xD800 <= ord(c) <= 0xDFFF for c in prompt + negative))
    scale = values.get("guidance_scale", 2.)
    require(type(scale) in (float, int) and 1 <= scale <= 30 and (scale > 1 or not negative))
    height = number(values.get("height", 256), 16, 2048)
    width = number(values.get("width", 256), 16, 2048)
    still = task == "text-to-image"
    require(not still or "num_frames" not in values)
    frames = 1 if still else number(values.get("num_frames", 5), 1, 129)
    require(height % 16 == 0 and width % 16 == 0, "invalid_signature")
    require(frames * height * width <= 16_777_216, "limit_exceeded")
    result = {
        "prompt": prompt, "negative_prompt": negative, "height": height, "width": width,
        "guidance_scale": float(scale),
        "num_inference_steps": number(values.get("num_inference_steps", 3), 1, 16),
    }
    if not still:
        result["num_frames"] = frames
    if not still or "max_sequence_length" in values:
        result["max_sequence_length"] = number(values.get("max_sequence_length", 128), 1, 512)
    return result


def latent_shape(pipe, options: dict) -> tuple[int, ...]:
    """Recognize channels-first latents only when all factors are declared."""
    codec = getattr(getattr(pipe, "vae", None), "config", None)
    channels = getattr(codec, "z_dim", None) or getattr(codec, "latent_channels", None)
    if "num_frames" not in options:
        stride = getattr(pipe, "vae_scale_factor", None)
        height, width = options["height"], options["width"]
        require(all(type(v) is int and 0 < v <= 1024 for v in (channels, stride)), "unsupported_model")
        require(height % stride == width % stride == 0, "invalid_signature")
        return (1, channels, height // stride, width // stride)
    stride = getattr(pipe, "vae_scale_factor_spatial", None)
    temporal = getattr(pipe, "vae_scale_factor_temporal", None)
    require(all(type(v) is int and 0 < v <= 1024 for v in (channels, stride, temporal)), "unsupported_model")
    height, width, frames = options["height"], options["width"], options["num_frames"]
    require(height % stride == width % stride == (frames - 1) % temporal == 0, "invalid_signature")
    extent = ((frames - 1) // temporal + 1, height // stride, width // stride)
    for slot in ("transformer", "transformer_2"):
        network = getattr(pipe, slot, None)
        if network is not None:
            patch = getattr(network.config, "patch_size", None)
            require(type(patch) in (list, tuple) and len(patch) == len(extent)
                    and all(type(p) is int and p > 0 and size % p == 0
                            for p, size in zip(patch, extent, strict=True)), "invalid_signature")
    return (1, channels, *extent)
