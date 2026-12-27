"""Metadata-only implementation of the official TimesFM 2.5 import recipe.

The Hugging Face converter is pinned by UPSTREAM. This implementation keeps
physical storage records unchanged, uses the installed library's Chunk on
meta tensors, and never opens a checkpoint payload. See RUNTIME-NOTICES.txt.
"""

from __future__ import annotations

import math

from .contract import require

METHOD = "timesfm2_5-original"
UPSTREAM = "f49b28caecaa62d8ada68f639d06aad8b2aea7b6"
TARGET = "TimesFm2_5ModelForPrediction"


def candidate(weights: dict) -> bool:
    # The original archive shares a declaration with a different model.
    # Do not parse a second copy of unrelated large configurations.
    return "stacked_xf.0.attn.qkv_proj.weight" in weights


def matches(data: dict) -> bool:
    return (data.get("model_type") == "timesfm"
            and data.get("architectures") == ["TimesFmModelForPrediction"]
            and "quantile_horizon_length" in data)


def configuration(data: dict, weights: dict):
    from transformers import TimesFm2_5Config

    def size(key, limit):
        value = data.get(key)
        require(type(value) is int and 0 < value <= limit, "invalid_weights")
        return value

    patch = size("patch_length", 1024)
    context = size("context_length", 1 << 20)
    horizon = size("horizon_length", 8192)
    quantile_length = size("quantile_horizon_length", 8192)
    layers = size("num_hidden_layers", 256)
    heads = size("num_attention_heads", 256)
    hidden = size("hidden_size", 8192)
    head = size("head_dim", 512)
    intermediate = size("intermediate_size", 32768)
    eps = data.get("rms_norm_eps")
    require(type(eps) in (float, int) and 0 < eps < 1 and math.isfinite(eps), "invalid_weights")
    require(head % 2 == 0 and heads * head == hidden and context % patch == 0
            and horizon + patch <= context and quantile_length >= horizon, "invalid_weights")
    require(data.get("quantiles") == [i / 10 for i in range(1, 10)], "invalid_weights")
    defaults = {"torch_compile": False, "num_key_value_heads": heads, "attention_bias": False,
                "use_bias": False, "activation": "swish", "max_position_embeddings": context,
                "force_flip_invariance": True, "infer_is_positive": True, "use_continuous_quantile_head": True,
                "output_quantile_len": quantile_length, "decode_index": 5}
    require(not data.get("quantization_config") and all(
        key not in data or (type(data[key]) is type(value) and data[key] == value)
        for key, value in defaults.items()), "unsupported_model")
    require(len(weights) == 12 + 11 * layers and {w.dtype for w in weights.values()} <= {
        "float32", "float16", "bfloat16"}, "invalid_weights")

    def matrix(key, rows, columns):
        require(key in weights and weights[key].shape == (rows, columns), "invalid_weights")

    matrix("tokenizer.hidden_layer.weight", hidden, 2 * patch)
    matrix("output_projection_point.output_layer.weight", horizon * 10, hidden)
    matrix("output_projection_quantiles.output_layer.weight", quantile_length * 10, hidden)
    for index in range(layers):
        matrix(f"stacked_xf.{index}.attn.qkv_proj.weight", hidden * 3, hidden)
    # The final comparison of every parameter with the instantiated meta
    # model is performed by parameter_binding, including all normalization.
    return TimesFm2_5Config(
        architectures=[TARGET], patch_length=patch, context_length=context, horizon_length=horizon,
        output_quantile_len=quantile_length, hidden_size=hidden, intermediate_size=intermediate,
        head_dim=head, num_attention_heads=heads, num_key_value_heads=heads,
        num_hidden_layers=layers, max_position_embeddings=context, quantiles=data["quantiles"],
        rms_norm_eps=eps, use_bias=False, attention_bias=False, decode_index=5, activation="swish",
        use_continuous_quantile_head=True, force_flip_invariance=True, infer_is_positive=True,
    )


def layout(data: dict):
    from transformers.core_model_loading import Chunk, WeightConverter

    names = {}
    for block in ("tokenizer", "output_projection_point", "output_projection_quantiles"):
        network = "model.input_ff_layer" if block == "tokenizer" else block
        for part in ("hidden", "residual", "output"):
            layer = "input" if part == "hidden" else part
            for role in ("weight", "bias") if block == "tokenizer" else ("weight",):
                names[f"{block}.{part}_layer.{role}"] = f"{network}.{layer}_layer.{role}"

    # Preserve the naming dialect of the conversion commit. The installed
    # Transformers mapping handles any later feed-forward layer renamings.
    layer = {
        "attn.per_dim_scale.per_dim_scale": "self_attn.scaling",
        "attn.qkv_proj.weight": "self_attn.qkv_proj.weight",
        "attn.out.weight": "self_attn.o_proj.weight",
        "attn.key_ln.scale": "self_attn.k_norm.weight",
        "attn.query_ln.scale": "self_attn.q_norm.weight",
        "pre_attn_ln.scale": "input_layernorm.weight",
        "post_attn_ln.scale": "post_attention_layernorm.weight",
        "pre_ff_ln.scale": "pre_feedforward_layernorm.weight",
        "post_ff_ln.scale": "post_feedforward_layernorm.weight",
        "ff0.weight": "mlp.ff0.weight",
        "ff1.weight": "mlp.ff1.weight",
    }
    for i in range(data["num_hidden_layers"]):
        names.update({f"stacked_xf.{i}.{src}": f"model.layers.{i}.{target}"
                      for src, target in layer.items()})
    rule = WeightConverter(source_patterns="self_attn.qkv_proj.weight",
                           target_patterns=[f"self_attn.{axis}_proj.weight" for axis in ("q", "k", "v")],
                           operations=[Chunk(dim=0)])
    return names, (rule,)


def manual_signature(config, request, limits):
    from .time_series import sequence_signature

    return sequence_signature(config, request, limits)


def verify_export(record: dict, conversions: list) -> None:
    layers = len(conversions)
    require(layers and record["physical"] == 12 + 11 * layers
            and record["logical"] == 12 + 13 * layers, "invalid_weights")
    # Keep the host proof in numeric layer order, irrespective of how a
    # future graph exporter enumerates individual initializers.
    expected = {
        f"stacked_xf.{i}.attn.qkv_proj.weight": [f"model.layers.{i}.self_attn.{axis}_proj.weight"
                                              for axis in ("q", "k", "v")]
        for i in range(layers)
    }
    by_source = {}
    for conversion in conversions:
        require(conversion["operations"] == ["Chunk"] and len(conversion["sources"]) == 1, "invalid_weights")
        source, = conversion["sources"]
        require(source not in by_source and conversion["targets"] == expected.get(source), "invalid_weights")
        by_source[source] = conversion
    conversions[:] = [by_source[source] for source in expected]
