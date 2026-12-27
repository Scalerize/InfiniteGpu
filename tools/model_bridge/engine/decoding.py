"""Reopen exactly one pinned tokenizer, without importing model code or weights."""

from __future__ import annotations

import hashlib
import json
from dataclasses import dataclass
from pathlib import Path

from . import VERSION
from .contract import (
    BridgeError, DIGEST, MAX_METADATA, MAX_REPORT, MAX_REQUEST, NAME, Processor, decode, fields, local,
    read_limited, require,
)
from .isolation import restrict_paths
from .text_processor import _metadata, tokenizer_from_config


@dataclass(frozen=True)
class Decoder:
    processor: Processor
    class_name: str
    tokens: list[int]
    config: dict
    fingerprint: str


def decoder_request(file: Path) -> Decoder:
    root = file.parent
    require(file.name == "request.json" and {entry.name for entry in root.iterdir()} ==
            {"request.json", "processor", "snapshot"}, "invalid_path")
    file = local(root, file.name)
    require(file.stat().st_nlink == 1, "invalid_path")
    raw = read_limited(file, MAX_REQUEST)
    data = fields(decode(raw), "version decode", "version decode")
    require(type(data["version"]) is int and data["version"] == VERSION)
    names = "className sha256 configSha256 tokenIds"
    job = fields(data["decode"], names, names)
    tokens = job["tokenIds"]
    require(type(tokens) is list and 1 <= len(tokens) <= 128 and all(
        type(item) is int and 0 <= item < 2**31 for item in tokens), "invalid_generation")
    require(type(job["className"]) is str and NAME.fullmatch(job["className"]) and all(
        type(job[k]) is str and DIGEST.fullmatch(job[k]) for k in ("sha256", "configSha256")), "invalid_processor")
    snapshot = local(root, "snapshot", folder=True)
    require([p.name for p in snapshot.iterdir()] == ["config.json"], "unsafe_source")
    path = local(snapshot, "config.json")
    require(path.stat().st_nlink == 1, "invalid_path")
    body = read_limited(path, MAX_METADATA)
    require(hashlib.sha256(body).hexdigest() == job["configSha256"], "invalid_processor")
    config = decode(body, "invalid_source")
    require(not any(config.get(key) for key in ("auto_map", "custom_pipeline", "custom_pipelines",
                                                "custom_generate", "trust_remote_code"))
            and type(config.get("model_type")) is str, "unsafe_source")
    directory = local(root, "processor", folder=True)
    digest, _ = _metadata(directory)
    require(digest == job["sha256"], "invalid_processor")
    return Decoder(Processor(directory, digest), job["className"], tokens, config, hashlib.sha256(raw).hexdigest())


def render(job: Decoder, scratch: Path) -> dict:
    restrict_paths((scratch,), (job.processor.path,), set())
    from transformers import AutoConfig

    try:
        # Construct only the installed configuration class from the verified
        # bytes. No model class, weights, custom code or tokenizer template.
        config = AutoConfig.for_model(**job.config)
        tokenizer = tokenizer_from_config(config, job.processor)
        require(type(tokenizer).__name__ == job.class_name, "invalid_processor")
        capacity = getattr(config, "vocab_size", None) or len(tokenizer)
        require(type(capacity) is int and max(job.tokens) < capacity, "invalid_generation")
        text = tokenizer.decode(job.tokens, skip_special_tokens=True, clean_up_tokenization_spaces=False)
        require(type(text) is str and "\x00" not in text, "invalid_processor")
        result = {"ok": True, "text": text}
        require(len(json.dumps(result, separators=(",", ":"), ensure_ascii=True)) + 2 <= MAX_REPORT,
                "limit_exceeded")
        text.encode("utf-8")
        return result
    except (BridgeError, MemoryError, PermissionError, ImportError):
        raise
    except Exception as error:
        raise BridgeError("invalid_processor") from error
