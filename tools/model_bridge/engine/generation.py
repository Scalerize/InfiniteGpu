"""Resolve a bounded greedy generation profile through the installed auto classes."""

from __future__ import annotations

import inspect
from dataclasses import replace

from .contract import (
    BridgeError, Dimension, GeneratingMediaProcessor, MAX_METADATA, NAME, TensorInput,
    decode, local, read_limited, require,
)
from .processing import Prepared
from .text_processor import MAX_TOKENS, embedding_size, encode, tokenizer_from_config


def _task(config):
    return "text2text-generation" if config.is_encoder_decoder else "text-generation"


def resolve_head(config, task, requested):
    from transformers import AutoModelForCausalLM, AutoModelForSeq2SeqLM

    require(task in ("auto", _task(config)), "unsupported_generation")
    factory = AutoModelForSeq2SeqLM if config.is_encoder_decoder else AutoModelForCausalLM
    mapping = factory._model_mapping
    require(type(config) in mapping, "unsupported_generation")
    if requested and requested != factory.__name__:
        cls = mapping[type(config)]
        classes = cls if isinstance(cls, (tuple, list)) else (cls,)
        require(any(c.__name__ == requested for c in classes), "unsupported_generation")
        return requested
    return factory.__name__


def _special_ids(value, vocab: int) -> list[int]:
    if value is None:
        return []
    entries = value if type(value) is list else [value]
    require(len(entries) <= 32 and all(type(i) is int and 0 <= i < vocab for i in entries),
            "invalid_generation")
    return list(dict.fromkeys(entries))


def _settings(model, tokenizer, source) -> dict:
    file = source.path / "generation_config.json"
    overrides = {}
    if file.exists():
        overrides = decode(read_limited(local(source.path, file.name), MAX_METADATA), "invalid_generation")
        require(not (overrides.keys() & {"auto_map", "custom_generate", "trust_remote_code"}), "unsafe_source")
    configs = (getattr(model, "generation_config", None), model.config,
               getattr(model.config, "decoder", None), tokenizer)
    paired = model.config.is_encoder_decoder
    output = model.get_output_embeddings()
    vocab = getattr(output, "out_features", None) or getattr(model.config, "vocab_size", None)
    decoder = model.get_decoder() if isinstance(source.processor, GeneratingMediaProcessor) else model
    require(type(vocab) is int and 1 < vocab <= min(embedding_size(decoder), 2**31 - 1), "unsupported_generation")

    def get(key):
        if key in overrides:
            return overrides[key]
        return next((getattr(c, key) for c in configs if getattr(c, key, None) is not None), None)

    def single(key):
        ids = _special_ids(get(key), vocab)
        require(len(ids) <= 1, "invalid_generation")
        return ids[0] if ids else None

    eos = _special_ids(get("eos_token_id"), vocab)
    pad, bos = single("pad_token_id"), single("forced_bos_token_id")
    plan = {"version": 1, "strategy": "greedy", "kind": "seq2seq" if paired else "causal",
            "maxNewTokens": source.processor.max_new_tokens, "vocabSize": vocab,
            "padTokenId": pad if pad is not None else (eos[0] if eos else 0),
            "eosTokenIds": eos, "forcedEosTokenIds": _special_ids(get("forced_eos_token_id"), vocab)}
    if paired:
        start = single("decoder_start_token_id")
        if start is None:
            start = single("bos_token_id")
        require(start is not None, "invalid_generation")
        plan["decoderStartTokenId"] = start
    if bos is not None:
        plan["forcedBosTokenId"] = bos
    return plan


def _prepare(model, request, limits, external):
    import torch
    from .signatures import _sequence_limit, automatic_inputs

    spec = request.source.processor
    request = replace(request, source=replace(request.source, task=_task(model.config)))
    tokenizer = tokenizer_from_config(model.config, spec)
    plan = _settings(model, tokenizer, request.source)
    paired, steps = plan["kind"] == "seq2seq", plan["maxNewTokens"]
    signature = inspect.signature(model.forward).parameters
    needed = {"input_ids", "attention_mask"}
    if paired:
        needed.add("decoder_input_ids")
    require(needed <= signature.keys() and model.can_generate(), "unsupported_generation")
    model.config.use_cache = False
    model.config.return_dict = True
    if "use_cache" in signature:
        request = replace(request, constants={"use_cache": False})

    context = _sequence_limit(model.config) or MAX_TOKENS
    require(steps <= context, "invalid_generation")
    # The last forward reads at most N - 1 generated tokens.
    maximum = min(MAX_TOKENS, context if paired else context - steps + 1)
    require(maximum >= 2, "invalid_generation")
    template = torch.empty((2, min(5, maximum)), device="meta", dtype=torch.int64)
    templates = {"input_ids": template, "attention_mask": template}
    if "token_type_ids" in signature and "token_type_ids" in tokenizer.model_input_names:
        templates["token_type_ids"] = template
    resolved, examples = automatic_inputs(model, request, limits, external, prepared_templates=templates)
    dimension = resolved.dimensions.get("sequence")
    require(dimension is not None, "unsupported_generation")
    resolved = replace(resolved, dimensions=resolved.dimensions | {
        "sequence": Dimension(1, min(dimension.maximum, maximum), dimension.example)
    })
    private = encode(model, tokenizer, resolved)
    require(all(i == 1 for i in private["tokens"]["attention_mask"]), "unsupported_generation")
    return _finish(resolved, examples, Prepared(private), plan, signature)


def _finish(resolved, examples, prepared, plan, signature):
    import torch

    paired, steps = plan["kind"] == "seq2seq", plan["maxNewTokens"]
    inputs = list(resolved.inputs)
    arguments = list(examples)
    if paired:
        inputs.append(TensorInput("decoder_input_ids", "int64", ("batch", steps)))
        arguments.append(torch.full((2, steps), plan["decoderStartTokenId"], dtype=torch.int64))
        if "decoder_attention_mask" in signature:
            inputs.append(TensorInput("decoder_attention_mask", "int64", ("batch", steps)))
            arguments.append(torch.ones((2, steps), dtype=torch.int64))
    keep = signature.get("logits_to_keep")
    if keep is not None and "Tensor" in str(keep.annotation):
        # Projection only at the selected position avoids a full context x
        # vocabulary activation for heads which support an index tensor.
        inputs.append(TensorInput("logits_to_keep", "int64", (1,)))
        arguments.append(torch.zeros(1, dtype=torch.int64))
    resolved = replace(resolved, inputs=tuple(inputs), outputs=("logits",))
    return resolved, tuple(arguments), replace(prepared, generation=plan)


def media_inputs(model, request, examples, prepared):
    """Treat the feature extractor as a private encoder input and reuse the token loop."""
    from .signatures import _media_decoder, _sequence_limit, _uncached, main_input

    spec = request.source.processor
    signature = inspect.signature(model.forward).parameters
    require(isinstance(spec, GeneratingMediaProcessor) and _media_decoder(model, signature)
            and model.can_generate() and callable(getattr(model, "get_decoder", None)), "unsupported_generation")
    primary = main_input(model, signature)
    require((primary == "pixel_values") == (spec.kind == "image"), "unsupported_generation")
    names = {port.name for port in request.inputs}
    require(primary in names and names <= {primary, "attention_mask", "pixel_mask"}, "unsupported_generation")
    context = _sequence_limit(getattr(model.config, "decoder", None) or model.config)
    require(not context or spec.max_new_tokens <= context, "invalid_generation")
    tokenizer = tokenizer_from_config(model.config, spec)
    plan = _settings(model, tokenizer, request.source)
    plan.update(encoderInput=primary, tokenizerClass=type(tokenizer).__name__)
    task = "image-to-text" if spec.kind == "image" else "automatic-speech-recognition"
    request = replace(request, source=replace(request.source, task=task))
    return _finish(_uncached(request, signature), examples, prepared, plan, signature)


def inputs(model, request, limits, external):
    try:
        return _prepare(model, request, limits, external)
    except (BridgeError, MemoryError, PermissionError, ImportError):
        raise
    except Exception as error:
        raise BridgeError("unsupported_generation") from error


def verify_result(source, manifest: dict, reply: dict) -> None:
    """Recheck the public shape contract at both sides of the worker boundary."""
    plan = manifest["capture"].get("generation")
    maximum = source.processor.max_new_tokens
    require(type(plan) is dict and plan.get("kind") in ("causal", "seq2seq"), "invalid_result")
    paired = plan["kind"] == "seq2seq"
    task = "text2text-generation" if paired else "text-generation"
    expected = {"version", "strategy", "kind", "maxNewTokens", "vocabSize",
                "padTokenId", "eosTokenIds", "forcedEosTokenIds"}
    if paired:
        expected.add("decoderStartTokenId")
    media = isinstance(source.processor, GeneratingMediaProcessor)
    if media:
        task = "image-to-text" if source.processor.kind == "image" else "automatic-speech-recognition"
        allowed = ("pixel_values",) if source.processor.kind == "image" else ("input_values", "input_features")
        require(paired and plan.get("encoderInput") in allowed and plan["encoderInput"] in reply["tensors"]
                and type(plan.get("tokenizerClass")) is str and NAME.fullmatch(plan["tokenizerClass"]),
                "invalid_result")
        expected.update(("encoderInput", "tokenizerClass"))
    require(expected <= plan.keys() <= expected | {"forcedBosTokenId"}
            and type(plan["version"]) is int and plan["version"] == 1
            and type(plan["maxNewTokens"]) is int and plan["maxNewTokens"] == maximum
            and plan["strategy"] == "greedy" and source.task in ("auto", task)
            and manifest["source"]["task"] == task and manifest["graph"]["operators"].get("Loop") == 1,
            "invalid_result")
    size = plan["vocabSize"]
    require(type(size) is int and 1 < size < 2**31, "invalid_result")
    for key in ("padTokenId", "decoderStartTokenId", "forcedBosTokenId"):
        if key in plan:
            require(type(plan[key]) is int and 0 <= plan[key] < size, "invalid_result")
    for key in ("eosTokenIds", "forcedEosTokenIds"):
        values = plan[key]
        require(type(values) is list and len(values) <= 32 and all(
            type(i) is int and 0 <= i < size for i in values) and len(set(values)) == len(values), "invalid_result")
    if not media:
        require("attention_mask" in reply["tokens"] and all(n == 1 for n in reply["tokens"]["attention_mask"]),
                "invalid_result")
    require(manifest["outputs"] == [
                {"name": "generated_ids", "role": "output", "dtype": "int64", "shape": ["batch", maximum]},
                {"name": "generated_length", "role": "output", "dtype": "int64", "shape": ["batch"]},
            ], "invalid_result")
