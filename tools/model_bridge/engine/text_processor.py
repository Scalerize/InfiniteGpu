"""Resolve numeric text inputs separately from the captured model program."""

from __future__ import annotations

from pathlib import Path

from .contract import (
    BridgeError, MAX_METADATA, MediaProcessor, NAME, TextProcessor, decode, fields,
    local, read_limited, require,
)
from .processing import check_options, metadata

TABLES = {
    "tokenizer.json", "vocab.txt", "vocab.json", "tokenizer.model", "spiece.model",
    "sentencepiece.bpe.model", "sentencepiece.model",
}
FILES = TABLES | {"tokenizer_config.json", "special_tokens_map.json", "added_tokens.json", "merges.txt"}
PORTS = {"input_ids", "attention_mask", "token_type_ids"}
MAX_TOKENS = 4096


def tokenizer_configuration(path: Path, files: set[str]) -> str | None:
    require(files & TABLES, "invalid_processor")
    config = {}
    if "tokenizer_config.json" in files:
        config = decode(read_limited(path / "tokenizer_config.json", MAX_METADATA), "invalid_processor")
        # SentencePiece constructs its native processor with these options
        # before it opens the vocabulary selected from the local directory.
        sp_options = config.get("sp_model_kwargs")
        if sp_options is not None:
            require(type(sp_options) is dict and not (sp_options.keys() & {"model_file", "model_proto"}),
                    "unsafe_source")
        # Only directory discovery may select files or an installed tokenizer.
        check_options(config, {"tokenizer_object", "model_proto", "init_inputs", "vocab", "merges", "tokenizer"})
    if "special_tokens_map.json" in files:
        mapping = decode(read_limited(path / "special_tokens_map.json", MAX_METADATA), "invalid_processor")
        require(all(key.endswith(("_token", "_special_tokens")) for key in mapping), "unsafe_source")
    return config.get("tokenizer_class")


def _metadata(path: Path, *, media=False) -> tuple[str, str | None]:
    from .media_processor import FILES as MEDIA_FILES
    identity, files = metadata(path, FILES | MEDIA_FILES if media else FILES)
    return identity, tokenizer_configuration(path, files)


def text_limit(value: dict) -> int:
    texts = [value[key] for key in ("text", "textPair") if key in value]
    require(all(type(s) is str and s.strip() and "\x00" not in s for s in texts), "invalid_processor")
    try:
        require(sum(len(s.encode("utf-8")) for s in texts) <= 65536, "limit_exceeded")
    except UnicodeError as error:
        raise BridgeError("invalid_processor") from error
    length = value.get("maxLength", 512)
    require(type(length) is int and 1 <= length <= MAX_TOKENS, "invalid_processor")
    return length


def generation_limit(value: dict) -> int:
    options = fields(value["generation"], "maxNewTokens", "maxNewTokens")
    maximum = options["maxNewTokens"]
    require(type(maximum) is int and 1 <= maximum <= 128 and "textPair" not in value, "invalid_generation")
    return maximum


def specification(root: Path, payload: dict) -> TextProcessor:
    value = fields(payload, "text textPair maxLength generation", "text")
    length = text_limit(value)
    path = local(root, "processor", folder=True)
    maximum = generation_limit(value) if "generation" in value else None
    return TextProcessor(path, _metadata(path)[0], value["text"], value.get("textPair"), length, maximum)


def tokenizer_from_config(config, spec):
    from transformers import AutoTokenizer
    from transformers.models.auto.tokenization_auto import tokenizer_class_from_name
    from transformers.tokenization_utils_base import PreTrainedTokenizerBase

    digest, declared = _metadata(spec.path, media=isinstance(spec, MediaProcessor))
    require(digest == spec.sha256, "invalid_processor")
    for value in (declared, getattr(config, "tokenizer_class", None)):
        if value is not None:
            require(type(value) is str and NAME.fullmatch(value), "unsafe_source")
            cls = tokenizer_class_from_name(value)
            require(isinstance(cls, type) and issubclass(cls, PreTrainedTokenizerBase)
                    and cls.__module__.startswith("transformers."), "unsupported_processor")
    tokenizer = AutoTokenizer.from_pretrained(
        str(spec.path), config=config, local_files_only=True, trust_remote_code=False, use_fast=True,
    )
    require(type(tokenizer).__module__.startswith("transformers.")
            and isinstance(tokenizer, PreTrainedTokenizerBase), "unsupported_processor")
    return tokenizer


def embedding_size(model) -> int:
    try:
        embeddings = model.get_input_embeddings()
    except (AttributeError, NotImplementedError):
        embeddings = None
    size = getattr(embeddings, "num_embeddings", None) or getattr(model.config, "vocab_size", None)
    require(type(size) is int and size > 0, "unsupported_processor")
    return size


def encode(model, tokenizer, request) -> dict:
    spec = request.source.processor
    ports = {item.name for item in request.inputs}
    require("input_ids" in ports and ports <= PORTS and all(
        item.dtype == "int64" and item.shape == ("batch", "sequence") for item in request.inputs
    ), "unsupported_processor")
    maximum = min(spec.max_length, request.dimensions["sequence"].maximum)
    bound = getattr(tokenizer, "model_max_length", None)
    if type(bound) is int and bound > 0:
        maximum = min(maximum, bound)
    options = dict(
        text_pair=spec.text_pair, add_special_tokens=True, padding=False, verbose=False,
        return_attention_mask="attention_mask" in ports, return_token_type_ids="token_type_ids" in ports,
    )
    encoded = tokenizer(spec.text, truncation=False, **options)
    truncated = len(encoded["input_ids"]) > maximum
    if truncated:
        require(maximum >= tokenizer.num_special_tokens_to_add(pair=spec.text_pair is not None), "invalid_processor")
        encoded = tokenizer(spec.text, truncation=True, max_length=maximum, **options)
    length = len(encoded["input_ids"])
    require(0 < length <= maximum, "invalid_processor")
    tokens = {item.name: encoded[item.name] for item in request.inputs}
    vocab_size = embedding_size(model)
    require(all(0 <= i < vocab_size for i in tokens["input_ids"]), "invalid_processor")
    types = getattr(model.config, "type_vocab_size", None)
    if type(types) is int and "token_type_ids" in tokens:
        require(all(0 <= i < types for i in tokens["token_type_ids"]), "invalid_processor")
    return {"className": type(tokenizer).__name__, "sha256": spec.sha256, "length": length,
            "truncated": truncated, "tokens": tokens}


def inputs(model, request, limits, external):
    """The actual text is never used as a trace example or a model constant."""
    from .signatures import automatic_inputs

    try:
        tokenizer = tokenizer_from_config(model.config, request.source.processor)
        resolved, examples = automatic_inputs(model, request, limits, external, tokenizer.model_input_names)
        return resolved, examples, encode(model, tokenizer, resolved)
    except (BridgeError, MemoryError, PermissionError, ImportError):
        raise
    except Exception as error:
        raise BridgeError("invalid_processor") from error


def verify_tokens(spec: TextProcessor, manifest: dict, reply: dict) -> None:
    """Only these integer arrays may cross the worker boundary. No raw text."""
    require(reply.keys() == {"className", "sha256", "length", "truncated", "tokens"}
            and type(reply["truncated"]) is bool, "invalid_result")
    tokens, length = reply["tokens"], reply["length"]
    sequence = manifest["dimensions"]["sequence"]
    require(type(length) is int and 1 <= length <= spec.max_length and sequence["min"] <= length <= sequence["max"]
            and type(tokens) is dict and "input_ids" in tokens and tokens.keys() <= PORTS
            and tokens.keys() == {i["name"] for i in manifest["inputs"]}
            and all(i["dtype"] == "int64" and i["shape"] == ["batch", "sequence"]
                    for i in manifest["inputs"]), "invalid_result")
    for port, values in tokens.items():
        limit = 2 if port == "attention_mask" else 2**31
        require(type(values) is list and len(values) == length and all(
            type(n) is int and 0 <= n < limit for n in values
        ), "invalid_result")
