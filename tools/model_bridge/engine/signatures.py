"""Infer a conservative tensor signature from installed model declarations."""

from __future__ import annotations

import inspect
import math
from dataclasses import replace

import torch
from torch import nn

from .contract import (
    Dimension, Limits, MIB, MultimodalProcessor, Request, TensorInput, TextProcessor,
    byte_count, name, require,
)
from .tensors import dtype_name
from .diffusion_index import pipeline_index
from .weights import Weight


def _template(*tail: int, dtype=torch.float32) -> torch.Tensor:
    require(all(type(size) is int and 0 < size < 2**31 for size in tail), "invalid_signature")
    return torch.empty((2, *tail), device="meta", dtype=dtype)


def _vision(config) -> torch.Tensor:
    shape = config.image_size
    channels = getattr(config, "num_channels", 3)
    require(type(shape) in (int, tuple, list), "invalid_signature")
    size = (shape, shape) if type(shape) is int else tuple(shape)
    frames = getattr(config, "num_frames", None)
    temporal = (frames,) if type(frames) is int and frames > 0 else ()
    return _template(*temporal, channels, *size)


def _waveform(config, budget: int) -> torch.Tensor:
    # Sixteen feature frames, going backward through the declared extractor.
    kernels = getattr(config, "conv_kernel", ())
    strides = getattr(config, "conv_stride", ())
    require(type(kernels) in (list, tuple) and type(strides) in (list, tuple)
            and len(kernels) == len(strides) <= 64, "invalid_signature")
    length = 16 if kernels else getattr(config, "sampling_rate", 16000)
    for kernel, stride in reversed(list(zip(kernels, strides, strict=True))):
        require(type(kernel) is int and kernel > 0 and type(stride) is int and stride > 0, "invalid_signature")
        length = kernel + (length - 1) * stride
    require(type(length) is int and 0 < length <= budget // 8, "limit_exceeded")
    return _template(length)


def _conditioning(config, dtype: torch.dtype) -> torch.Tensor:
    channels = getattr(config, "text_dim", None) or getattr(config, "cross_attention_dim", None)
    return _template(8, channels, dtype=dtype)


def _projection(model: nn.Module, layer: str, external: dict[str, Weight]):
    try:
        convolution = model.get_submodule(layer)
    except AttributeError:
        return None, None
    if hasattr(convolution, "get_base_layer"):
        convolution = convolution.get_base_layer()
        layer += ".base_layer"
    if not isinstance(convolution, (nn.Conv1d, nn.Conv2d, nn.Conv3d)):
        return None, None
    item = external.get(layer + ".weight")
    dtype = getattr(torch, item.dtype) if item else convolution.weight.dtype
    return convolution, dtype


def _sample(model: nn.Module, signature, external: dict[str, Weight]) -> dict:
    config = model.config
    sample = getattr(config, "sample_size", None)
    channels = getattr(config, "in_channels", None)
    convolution, dtype = _projection(model, "conv_in", external)
    if convolution is None or not sample or not channels:
        return {}
    rank = len(convolution.kernel_size)
    require(type(sample) in (list, tuple, int), "invalid_signature")
    spatial = (sample,) * rank if type(sample) is int else tuple(sample)
    require(len(spatial) == rank and channels == convolution.in_channels, "invalid_signature")
    values = {"sample": _template(channels, *spatial, dtype=dtype), "timestep": _template(dtype=torch.int64)}
    key = "encoder_hidden_states"
    if key in signature and signature[key].default is inspect.Parameter.empty:
        values[key] = _conditioning(config, dtype)
    return values


def _patches(model: nn.Module, request: Request, external: dict[str, Weight]) -> dict:
    # A non-overlapping patch projection gives an unambiguous channels-first
    # layout. Use a short grid for the example. Explicit inputs remain the
    # contract when callers need other extents or a different latent layout.
    config = model.config
    convolution, dtype = _projection(model, "patch_embedding", external)
    if not isinstance(convolution, (nn.Conv2d, nn.Conv3d)):
        return {}
    kernel = convolution.kernel_size
    size = getattr(config, "patch_size", None)
    if type(size) is int:
        size = (size,) * len(kernel)
    require(type(size) in (tuple, list) and tuple(size) == kernel == convolution.stride
            and not any(convolution.padding) and all(v == 1 for v in convolution.dilation)
            and convolution.in_channels == getattr(config, "in_channels", None), "invalid_signature")
    require(not getattr(config, "added_kv_proj_dim", None), "invalid_signature")
    grid = (2,) * len(kernel)
    spatial = tuple(k * n for k, n in zip(kernel, grid, strict=True))
    expanded = getattr(config, "expand_timesteps", False)
    if request.source.component:
        index = pipeline_index(request.source.path) or {}
        expanded = index.get("expand_timesteps", expanded)
    require(type(expanded) is bool, "invalid_signature")
    return {
        "hidden_states": _template(convolution.in_channels, *spatial, dtype=dtype),
        "timestep": _template(math.prod(grid)) if expanded else _template(),
        "encoder_hidden_states": _conditioning(config, dtype),
    }


def _sequence_limit(config) -> int | None:
    limit = getattr(config, "max_position_embeddings", None)
    if limit is None and callable(getattr(config, "get_text_config", None)):
        # Composite configurations may keep the limit on their language
        # submodel. Leave an ambiguous encoder/decoder choice to the caller.
        try:
            limit = getattr(config.get_text_config(), "max_position_embeddings", None)
        except ValueError:
            return None
    return limit if type(limit) is int and limit > 0 else None


def main_input(model, signature):
    """Match GenerationMixin for composites that delegate their primary input to an encoder."""
    primary = getattr(model, "main_input_name", "")
    if getattr(getattr(model, "config", None), "is_encoder_decoder", False):
        name = getattr(getattr(model, "encoder", None), "main_input_name", None)
        if name in signature:
            return name
    return primary


def _media_decoder(model, signature) -> bool:
    primary = main_input(model, signature)
    return (getattr(model.config, "is_encoder_decoder", False) is True
            and primary in ("pixel_values", "input_values", "input_features")
            and primary in signature and "decoder_input_ids" in signature)


def _uncached(request, signature):
    if "use_cache" not in signature:
        return request
    require(request.constants.get("use_cache") is not True, "invalid_signature")
    return replace(request, constants={**request.constants, "use_cache": False})


def _templates(model, request, limits, external, signature) -> dict:
    try:
        dummy = model.dummy_inputs
    except (AttributeError, NotImplementedError, ValueError):
        dummy = {}
    main = main_input(model, signature)
    config = model.config
    values = {k: v for k, v in dummy.items() if isinstance(v, torch.Tensor) and k in signature}
    encoder = getattr(config, "encoder", None) if getattr(config, "is_encoder_decoder", False) else None
    description = encoder or config
    if main == "pixel_values" and getattr(description, "image_size", None):
        values = {main: _vision(description)}
    if main == "input_values" and main not in values:
        values = {main: _waveform(description, limits.input_mib * MIB)}
    if not values and {"sample", "timestep"} <= signature.keys():
        values = _sample(model, signature, external)
    if not values and {"hidden_states", "timestep", "encoder_hidden_states"} <= signature.keys():
        values = _patches(model, request, external)
    if main == "input_ids" and main not in values:
        sequence = min(8, _sequence_limit(config) or 8)
        values[main] = _template(sequence, dtype=torch.int64)
    if main == "input_ids" and "attention_mask" in signature:
        values.setdefault("attention_mask", values[main])
    return values


def _codec_inputs(model, request, limits, external):
    encode = request.source.operation == "encode"
    layer = "encoder.conv_in" if encode else "decoder.conv_in"
    convolution, dtype = _projection(model, layer, external)
    require(convolution is not None, "invalid_signature")
    key = "sample" if encode else "latents"
    channels = getattr(model.config, "in_channels" if encode else "latent_channels", None)
    if not encode:
        channels = getattr(model.config, "vq_embed_dim", None) or channels or getattr(model.config, "z_dim", None)
        projection, projected_dtype = _projection(model, "post_quant_conv", external)
        if projection is not None:
            convolution, dtype = projection, projected_dtype
    require(channels == convolution.in_channels and type(channels) is int and channels > 0, "invalid_signature")
    # Keep a small, fixed example extent. A caller needing a particular grid
    # or a different channel order supplies the ordinary named input contract.
    rank = len(convolution.kernel_size)
    spatial = (8,) * rank
    if rank == 3:
        spatial = (1, 8, 8)
        stride = getattr(model.config, "scale_factor_spatial", None)
        time = getattr(model.config, "scale_factor_temporal", None)
        if stride is not None and time is not None:
            require(type(stride) is int and 0 < stride <= 1024 and type(time) is int and 0 < time <= 1024,
                    "invalid_signature")
            # A causal codec consumes one initial frame, then groups of time
            # frames. Cover both paths using the short denoiser example grid.
            spatial = (1 + time, 4 * stride, 4 * stride) if encode else (2, 4, 4)
            patch = getattr(model.config, "patch_size", None)
            if encode and patch is not None:
                # Spatial patchification moves a square of pixels into channels.
                require(type(patch) is int and 0 < patch <= stride and stride % patch == 0
                        and channels % (patch * patch) == 0, "invalid_signature")
                channels //= patch * patch
    shape = (channels, *spatial)
    kind = dtype_name(torch.empty((), dtype=dtype, device="meta"))
    require(byte_count(kind, (2, *shape)) <= limits.input_mib * MIB, "limit_exceeded")
    inputs = (TensorInput(key, kind, ("batch", *shape)),)
    return replace(request, inputs=inputs, dimensions={"batch": Dimension(1, 32, 2)}), (
        torch.zeros((2, *shape), dtype=dtype),)


_PACKED_PORTS = {
    "hidden_states", "encoder_hidden_states", "audio_hidden_states", "timestep",
    "timestep_indices", "token_tags", "position_ids", "video_indices", "text_indices", "audio_indices",
}


def _packed_inputs(model, request, limits, external, signature):
    """Three token streams packed by indices. Only embeddings have a batch axis."""
    require(_PACKED_PORTS.isdisjoint(request.constants) and
            all(k in _PACKED_PORTS or k in request.constants or p.default is not inspect.Parameter.empty
                or p.kind in (p.VAR_KEYWORD, p.VAR_POSITIONAL) for k, p in signature.items()), "invalid_signature")
    budget = limits.input_mib * MIB
    inputs, args = [], []
    dimensions = {"batch": Dimension(1, 32, 2), "steps": Dimension(1, 1024, 3)}

    def add(key, shape, example):
        nonlocal budget
        dtype = dtype_name(example)
        actual = tuple(dimensions[axis].example if isinstance(axis, str) else axis for axis in shape)
        require(tuple(example.shape) == actual, "invalid_signature")
        budget -= byte_count(dtype, actual)
        require(budget >= 0, "limit_exceeded")
        inputs.append(TensorInput(key, dtype, shape))
        args.append(example)

    offset = 0
    tags = []
    for tag, (kind, port, projection, count) in enumerate((
        ("video", "hidden_states", "proj_in", 4),
        ("text", "encoder_hidden_states", "context_embedder", 5),
        ("audio", "audio_hidden_states", "audio_proj_in", 3),
    )):
        layer = getattr(model, projection, None)
        if hasattr(layer, "get_base_layer"):
            layer = layer.get_base_layer()
            projection += ".base_layer"
        require(isinstance(layer, nn.Linear) and layer.in_features > 0, "invalid_signature")
        item = external.get(projection + ".weight")
        dtype = getattr(torch, item.dtype) if item else layer.weight.dtype
        width = layer.in_features
        symbol = kind + "_tokens"
        row_size = width * torch.empty((), dtype=dtype, device="meta").element_size()
        require(dtype.is_floating_point and 2 * count * row_size <= budget, "limit_exceeded")
        dimensions[symbol] = Dimension(1, min(2**30, limits.input_mib * MIB // row_size), count)
        add(port, ("batch", symbol, width), torch.zeros(2, count, width, dtype=dtype))
        add(kind + "_indices", (symbol,), torch.arange(offset, offset + count))
        tags.extend([tag] * count)
        offset += count
    dimensions["sequence"] = Dimension(3, min(2**30, limits.input_mib * MIB // 12), offset)
    add("timestep", ("steps",), torch.tensor([.6, 0., .3], dtype=torch.float32))
    add("timestep_indices", ("sequence",), torch.tensor(tags, dtype=torch.int64))
    add("token_tags", ("sequence",), torch.tensor(tags, dtype=torch.int64))
    positions = torch.zeros(offset, 3, dtype=torch.float32)
    positions[:, 0] = torch.arange(offset)
    add("position_ids", ("sequence", 3), positions)
    return replace(request, inputs=tuple(inputs), dimensions=dimensions), tuple(args)


def automatic_inputs(model: nn.Module, request: Request, limits: Limits,
                     external: dict[str, Weight], tokenizer_inputs=(), *, prepared_templates=None
                     ) -> tuple[Request, tuple]:
    """Accept only a complete signature. Ambiguous models can supply examples."""
    if request.source.operation:
        return _codec_inputs(model, request, limits, external)
    signature = inspect.signature(model.forward).parameters
    if (prepared_templates is None and request.source.kind == "transformers" and not request.source.processor
            and {"past_values", "future_values"} <= signature.keys()):
        from . import time_series
        return time_series.inputs(model, request, limits, external, signature)
    if prepared_templates is None and _PACKED_PORTS <= signature.keys():
        return _packed_inputs(model, request, limits, external, signature)
    templates = prepared_templates if prepared_templates is not None else _templates(
        model, request, limits, external, signature)
    decoder_limit = None
    if prepared_templates is None and _media_decoder(model, signature):
        # The decoder consumes a target prefix independent of the source length.
        # Only the caller supplies the real token IDs. Never bake in a sample.
        decoder = getattr(model.config, "decoder", None) or model.config
        decoder_limit = _sequence_limit(decoder)
        templates["decoder_input_ids"] = _template(min(4, decoder_limit or 1), dtype=torch.int64)
        request = _uncached(request, signature)
    if "input_ids" in templates and "token_type_ids" in signature and "token_type_ids" in tokenizer_inputs:
        templates.setdefault("token_type_ids", templates["input_ids"])
    require(templates and templates.keys() <= signature.keys() and templates.keys().isdisjoint(request.constants)
            and all(k in templates or k in request.constants or p.default is not inspect.Parameter.empty
                    or p.kind in (p.VAR_KEYWORD, p.VAR_POSITIONAL) for k, p in signature.items()), "invalid_signature")
    inputs, args = [], []
    budget = limits.input_mib * MIB
    dimensions = {"batch": Dimension(1, 32, 2)}
    tokens = templates.get("input_ids")
    positions = _sequence_limit(model.config) if tokens is not None else None
    if isinstance(request.source.processor, (TextProcessor, MultimodalProcessor)) and not positions:
        from .text_processor import MAX_TOKENS
        positions = MAX_TOKENS
    transformer = request.source.kind == "transformers" or (
        request.source.component and type(model).__module__.startswith("transformers.models."))
    if (transformer and request.source.external and request.training is None and tokens is not None
            and tokens.dim() == 2 and type(positions) is int and 2 <= min(tokens.shape[1], positions)):
        # A library's dummy sentence is a tracing example, never a request to
        # specialize every prompt to that exact number of tokens.
        maximum = min(positions, budget // (32 * 8 * len(templates)), 2**30)
        example = min(tokens.shape[1], positions)
        if maximum >= example:
            dimensions["sequence"] = Dimension(1, maximum, example)
    if decoder_limit and decoder_limit > 1 and request.source.external and request.training is None:
        maximum = min(decoder_limit, budget // (32 * 8))
        example = templates["decoder_input_ids"].shape[1]
        require(maximum >= example, "limit_exceeded")
        dimensions["decoder_sequence"] = Dimension(1, maximum, example)
    for key, example in templates.items():
        require(example.dim() > 0, "invalid_signature")
        tail = tuple(example.shape[1:])
        if key in ("input_ids", "attention_mask", "token_type_ids", "decoder_input_ids") and len(tail) == 1:
            tail = (min(tail[0], positions or tail[0]),)
        dtype = dtype_name(example)
        budget -= byte_count(dtype, (2, *tail))
        require(budget >= 0, "limit_exceeded")
        symbolic = "sequence" in dimensions and key in ("input_ids", "attention_mask", "position_ids", "token_type_ids") and (
            tail == (dimensions["sequence"].example,))
        length = "decoder_sequence" if key == "decoder_input_ids" and "decoder_sequence" in dimensions else None
        if symbolic:
            length = "sequence"
        inputs.append(TensorInput(name(key), dtype, ("batch", length) if length else ("batch", *tail)))
        factory = torch.ones if key.endswith("mask") else torch.zeros
        args.append(factory((2, *tail), dtype=example.dtype))
    return replace(request, inputs=tuple(inputs), dimensions=dimensions), tuple(args)
