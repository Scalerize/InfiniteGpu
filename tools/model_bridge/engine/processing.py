"""Typed preprocessing reports shared by the desktop and command-line hosts."""

from __future__ import annotations

import hashlib
import inspect
import json
from dataclasses import dataclass
from pathlib import Path

from .contract import (
    DIGEST, GeneratingMediaProcessor, MAX_METADATA, MAX_REPORT, MIB, MediaProcessor, MultimodalProcessor, NAME,
    Processor, TextProcessor,
    byte_count, hashed, local, require,
)
from .weights import fingerprint

MAX_PREPARED = 32 * MIB
MAX_FILES = 8
DTYPES = {"float32", "int32", "int64", "bool"}
TOKEN_INPUTS = {"input_ids", "attention_mask", "position_ids", "token_type_ids"}


def metadata(path: Path, allowed: set[str]) -> tuple[str, set[str]]:
    entries, size = [], 0
    for item in sorted(path.iterdir(), key=lambda p: p.name):
        require(item.name in allowed, "unsafe_source")
        file = local(path, item.name)
        stat = file.stat()
        require(stat.st_nlink == 1, "invalid_path")
        size += stat.st_size
        require(size <= MAX_METADATA, "limit_exceeded")
        entries.append((file.name, stat.st_size, hashed(file)))
    return fingerprint(entries), {name for name, count, _ in entries if count}


def check_options(config: dict, reserved: set[str]) -> None:
    require(type(config) is dict, "invalid_processor")
    for key, value in config.items():
        if value is not None:
            require(not key.endswith(("_file", "_files", "_path", "_dir", "_url"))
                    or key == "name_or_path", "unsafe_source")
            require(key not in {"auto_map", "custom_pipelines", "custom_pipeline", "trust_remote_code",
                                "cache_dir", "subfolder", "files_loaded"} | reserved, "unsafe_source")


def specification(root: Path, payload: dict) -> Processor:
    if type(payload) is dict and payload.keys() & {"image", "audio"}:
        from .media_processor import specification as media
        return media(root, payload)
    from .text_processor import specification as text
    return text(root, payload)


def evidence(reply: dict) -> dict:
    return {"className": reply["className"], "sha256": reply["sha256"]}


def filename(index: int) -> str:
    return f"processor{index:03d}.bin"


@dataclass(frozen=True)
class Prepared:
    reply: dict
    payloads: tuple[bytes, ...] = ()
    generation: dict | None = None

    def write(self, result: Path) -> None:
        for i, body in enumerate(self.payloads):
            with (result / filename(i)).open("xb") as file:
                file.write(body)


def inputs(model, request, limits, external):
    spec = request.source.processor
    if isinstance(spec, MediaProcessor):
        from .media_processor import inputs as media
        return media(model, request, limits, external)
    require(isinstance(spec, TextProcessor), "invalid_processor")
    if spec.max_new_tokens:
        from .generation import inputs as language
        return language(model, request, limits, external)
    from .text_processor import inputs as text
    resolved, examples, reply = text(model, request, limits, external)
    return resolved, examples, Prepared(reply)


def tensor_inputs(model, request, limits, external, cls: str, features):
    """Validate library outputs against forward ports and build a signature from shapes alone."""
    import numpy as np
    import torch

    from .signatures import automatic_inputs, main_input

    spec = request.source.processor
    signature = inspect.signature(model.forward).parameters
    values = {key: value for key, value in features.items() if key in signature}
    require(main_input(model, signature) in values and 1 <= len(values) <= MAX_FILES,
            "unsupported_processor")
    budget, tensors, templates, files = min(MAX_PREPARED, limits.input_mib * MIB), {}, {}, []
    for i, (name, value) in enumerate(values.items()):
        require(isinstance(value, np.ndarray) and value.dtype.name in DTYPES and 1 <= value.ndim <= 6
                and value.shape[0] == 1 and all(n > 0 for n in value.shape), "unsupported_processor")
        budget -= value.nbytes
        require(budget >= 0, "limit_exceeded")
        if value.dtype.kind == "f":
            require(np.isfinite(value).all(), "invalid_processor")
        if value.dtype.kind == "b":
            value = np.not_equal(value, False)
        body = np.ascontiguousarray(value, dtype=value.dtype.newbyteorder("<")).tobytes()
        files.append(body)
        tensors[name] = {"file": filename(i), "bytes": len(body), "dtype": value.dtype.name,
                         "shape": list(value.shape), "sha256": hashlib.sha256(body).hexdigest()}
        templates[name] = torch.empty((2, *value.shape[1:]), dtype=getattr(torch, value.dtype.name), device="meta")
    resolved, examples = automatic_inputs(model, request, limits, external, prepared_templates=templates)
    return resolved, examples, Prepared({"className": cls, "sha256": spec.sha256, "tensors": tensors}, tuple(files))


def _token_length(manifest: dict, tensors: dict) -> int:
    from .text_processor import MAX_TOKENS

    token = tensors.get("input_ids")
    require(type(token) is dict and token.get("dtype") in ("int32", "int64")
            and type(token.get("shape")) is list and len(token["shape"]) == 2 and token["shape"][0] == 1
            and bool(tensors.keys() - TOKEN_INPUTS), "invalid_result")
    length = token["shape"][1]
    require(type(length) is int and 1 <= length <= MAX_TOKENS, "invalid_result")
    bounds = manifest.get("dimensions", {}).get("sequence")
    for item in manifest["inputs"]:
        if item["name"] in TOKEN_INPUTS:
            if item["shape"] == ["batch", "sequence"]:
                require(type(bounds) is dict and type(bounds.get("min")) is int and type(bounds.get("max")) is int
                        and bounds["min"] <= length <= bounds["max"], "invalid_result")
            else:
                require(item["shape"] == ["batch", length], "invalid_result")
    return length


def descriptors(manifest: dict, reply: dict | None) -> list:
    if type(reply) is not dict or "tensors" not in reply:
        return []
    require(manifest.get("capture", {}).get("processor") and manifest.get("runtime") == "onnx"
            and manifest.get("mode") == "inference", "invalid_result")
    tensors = reply["tensors"]
    require(type(tensors) is dict and 1 <= len(tensors) == len(manifest["inputs"]) <= MAX_FILES
            and set(tensors) == {item["name"] for item in manifest["inputs"]}, "invalid_result")
    length = _token_length(manifest, tensors) if "input_ids" in tensors else None
    budget, entries = MAX_PREPARED, []
    for i, item in enumerate(manifest["inputs"]):
        require(item["role"] == "input" and type(item["name"]) is str and NAME.fullmatch(item["name"]),
                "invalid_result")
        entry = tensors[item["name"]]
        shape = item["shape"]
        if length and item["name"] in TOKEN_INPUTS and shape == ["batch", "sequence"]:
            shape = ["batch", length]
        require(type(entry) is dict and entry.keys() == {"file", "dtype", "shape", "bytes", "sha256"}
                and entry["file"] == filename(i) and entry["dtype"] == item["dtype"] in DTYPES
                and type(shape) is list and 1 <= len(shape) <= 6 and shape[0] == "batch"
                and all(type(n) is int and n > 0 for n in shape[1:])
                and entry["shape"] == [1, *shape[1:]]
                and all(type(n) is int for n in entry["shape"])
                and type(entry["bytes"]) is int and byte_count(item["dtype"], entry["shape"]) == entry["bytes"]
                and type(entry["sha256"]) is str and DIGEST.fullmatch(entry["sha256"]), "invalid_result")
        budget -= entry["bytes"]
        require(budget >= 0, "limit_exceeded")
        entries.append((filename(i), entry))
    return entries


def verified_reply(request, manifest: dict, reply: dict | None) -> dict:
    spec = request.source.processor
    if not spec:
        require(reply is None, "invalid_result")
        return {}
    require(type(reply) is dict and type(reply.get("className")) is str and NAME.fullmatch(reply["className"])
            and reply.get("sha256") == spec.sha256 and manifest["capture"].get("processor") == evidence(reply),
            "invalid_result")
    if isinstance(spec, MediaProcessor):
        require(reply.keys() == {"className", "sha256", "tensors"} and descriptors(manifest, reply), "invalid_result")
        if isinstance(spec, MultimodalProcessor):
            require(_token_length(manifest, reply["tensors"]) <= spec.max_length, "invalid_result")
        else:
            require("input_ids" not in reply["tensors"], "invalid_result")
    else:
        from .text_processor import verify_tokens
        verify_tokens(spec, manifest, reply)
    if isinstance(spec, (GeneratingMediaProcessor, TextProcessor)) and spec.max_new_tokens is not None:
        from .generation import verify_result
        verify_result(request.source, manifest, reply)
    else:
        require("generation" not in manifest["capture"], "invalid_result")
    require(len(json.dumps(reply, separators=(",", ":"))) <= MAX_REPORT - 128, "limit_exceeded")
    return {"processor": reply}
