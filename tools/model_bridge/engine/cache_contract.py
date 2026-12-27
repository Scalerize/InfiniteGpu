"""Validate an explicit, one-token causal decoder state before allocating any examples."""

from __future__ import annotations

from .contract import MAX_TENSORS, MIB, Limits, Request, byte_count, fields, require
from .structured_inputs import Relation

FLOATS = ("float16", "bfloat16", "float32")
MAX_LAYERS = min((MAX_TENSORS - 2) // 2, (MAX_TENSORS - 1) // 2)


def leaves(payload: dict) -> list:
    fields(payload, "kind layers", "kind layers")
    layers = payload["layers"]
    require(payload["kind"] in ("static", "dynamic")
            and type(layers) is list and 1 <= len(layers) <= MAX_LAYERS
            and all(type(pair) is list and len(pair) == 2 and all(type(t) is str for t in pair)
                    for pair in layers), "invalid_signature")
    return [port for pair in layers for port in pair]


def specification(tree) -> dict | None:
    node = tree.get("past_key_values") if isinstance(tree, dict) else None
    return node.get("cache") if isinstance(node, dict) else None


def _inputs(request):
    tree = request.input_tree
    by_name = {item.name: item for item in request.inputs}
    return by_name[tree["input_ids"]], by_name[tree["attention_mask"]], by_name[specification(tree)["layers"][0][0]]


def _maximum(request, axis):
    return request.dimensions[axis].maximum if type(axis) is str else axis


def validate(request: Request) -> None:
    tree, source = request.input_tree, request.source
    state = specification(tree)
    require(source.kind == "transformers" and source.task in ("auto", "text-generation")
            and source.external and not source.adapters and not request.training
            and all(item.file is None for item in request.inputs), "invalid_signature")
    require(tree.keys() == {"input_ids", "attention_mask", "past_key_values"}
            and type(tree["input_ids"]) is str and type(tree["attention_mask"]) is str
            and request.constants.keys() == {"use_cache"} and request.constants["use_cache"] is True,
            "invalid_signature")
    ids, mask, key = _inputs(request)
    require(ids.dtype == mask.dtype == "int64" and len(ids.shape) == len(mask.shape) == 2
            and ids.shape[1] == 1 and mask.shape[0] == ids.shape[0]
            and len(key.shape) == 4 and key.dtype in FLOATS, "invalid_signature")
    batch, context = mask.shape
    require(type(context) is str and context != batch and (type(batch) is str or batch > 0),
            "invalid_signature")
    _, heads, length, width = key.shape
    require(type(heads) is type(width) is int and min(heads, width) > 0
            and key.shape[0] == batch and all(
                item.shape == key.shape and item.dtype == key.dtype
                for item in request.inputs if item is not ids and item is not mask), "invalid_signature")
    if state["kind"] == "static":
        require(type(length) is int and _maximum(request, context) <= length and not request.relations,
                "invalid_signature")
    else:
        require(type(length) is str and batch != length
                and request.relations == {context: Relation(length, 1, 1)}, "invalid_signature")
    paths = {f"past_key_values.{i}.{index}" for i in range(len(state["layers"])) for index in (0, 1)}
    require("logits" in request.outputs and len(request.outputs) == 1 + len(paths)
            and request.output_paths.get("logits", "logits") == "logits"
            and {request.output_paths.get(name) for name in request.outputs if name != "logits"} == paths,
            "invalid_signature")


def validate_model(request: Request, model, limits: Limits) -> None:
    from .generation import resolve_head

    require(not model.config.is_encoder_decoder, "unsupported_model")
    resolve_head(model.config, request.source.task, type(model).__name__)
    config = model.config.get_text_config(decoder=True)
    state = specification(request.input_tree)
    layers = len(state["layers"])
    types = getattr(config, "layer_types", None)
    require(getattr(config, "num_hidden_layers", None) == layers
            and not getattr(config, "num_kv_shared_layers", None)
            and (types is not None and list(types) == ["full_attention"] * layers
                 or types is None and not getattr(config, "sliding_window", None)
                 and not getattr(config, "attention_chunk_size", None)), "unsupported_model")

    _, mask, key = _inputs(request)
    attention_heads = getattr(config, "num_attention_heads", None)
    heads = getattr(config, "num_key_value_heads", None) or attention_heads
    width = getattr(config, "head_dim", None)
    if width is None:
        hidden = getattr(config, "hidden_size", None)
        require(type(hidden) is type(attention_heads) is int and attention_heads > 0
                and hidden % attention_heads == 0, "unsupported_model")
        width = hidden // attention_heads
    positions = getattr(config, "max_position_embeddings", None)
    context = _maximum(request, mask.shape[1])
    require(key.shape[1] == heads and key.shape[3] == width
            and (positions is None or type(positions) is int and context <= positions), "shape_mismatch")

    # Count the largest admitted request, not just its usually short example.
    inbound = sum(byte_count(item.dtype, [_maximum(request, axis) for axis in item.shape])
                  for item in request.inputs)
    batch = _maximum(request, mask.shape[0])
    capacity = key.shape[2] if state["kind"] == "static" else context
    logits = byte_count("float32", [batch, 1, config.vocab_size])
    outbound = 2 * layers * byte_count(key.dtype, [batch, heads, capacity, width]) + logits
    require(inbound <= limits.input_mib * MIB and outbound <= limits.output_mib * MIB, "limit_exceeded")


def validate_outputs(request: Request, outputs: list[dict]) -> None:
    _, mask, key = _inputs(request)
    expected = list(key.shape)
    if specification(request.input_tree)["kind"] == "dynamic":
        expected[2] = mask.shape[1]
    for item in outputs:
        if item["name"] == "logits":
            shape = item["shape"]
            require(item["dtype"] in FLOATS and len(shape) == 3 and shape[:2] == [mask.shape[0], 1]
                    and type(shape[2]) is int and shape[2] > 0, "shape_mismatch")
        else:
            require(item["dtype"] == key.dtype and item["shape"] == expected, "shape_mismatch")
