"""Data-only handshake for a differentiable graph with a frozen checkpoint."""

from __future__ import annotations

import json
from pathlib import Path

from . import VERSION
from .contract import (
    DIGEST, KEY, MAX_METADATA, MAX_TRAINABLE, MIB, Frozen, Header, Limits, Source, byte_count,
    decode, fields, hashed, is_link, local, read_limited, require, unique,
)

SELECTION = "selection.json"
TRAINABLE = "trainable.safetensors"
SELECTION_REPLY = {"selection": SELECTION}
MAX_TRAINABLE_BYTES = 128 * MIB


def selecting(request) -> bool:
    return bool(request.training and request.training.frozen and not request.training.frozen.state)


def _directory(folder: Path, names: set[str]) -> None:
    for path in folder.iterdir():
        require(path.name in names and not is_link(path), "unsafe_source")
        names.remove(path.name)
    require(not names, "unsafe_source")


def _headers(folder: Path, files: tuple[Header, ...], prefix: str, start: int = 0) -> None:
    for i, header in enumerate(files, start=start):
        require(header.file == f"{prefix}-{i:05d}.safetensors" and not header.component, "invalid_weights")
        stat = local(folder, header.file).stat()
        # inspect_source separately verifies that each file stops exactly
        # after a complete, contiguous SafeTensors directory.
        require(stat.st_nlink == 1 and 8 < stat.st_size < header.size, "invalid_weights")


def _library(source: Source) -> None:
    folder = source.path
    expected = {h.file for h in source.external}
    config = folder
    if source.component:
        from .diffusion_index import INDEXES, component, pipeline_index
        index_files = [k for k in INDEXES if (folder / k).is_file()]
        require(len(index_files) == 1, "invalid_source")
        index, = index_files
        require(local(folder, index).stat().st_nlink == 1, "invalid_path")
        component(pipeline_index(folder), source.component)
        expected.update((index, source.component))
        config = local(folder, source.component, folder=True)
        _directory(config, {"config.json"})
    else:
        expected.add("config.json")
    _directory(folder, expected)
    require(local(config, "config.json").stat().st_nlink == 1, "invalid_path")
    _headers(folder, source.external, "state")


def specification(source: Source, payload: dict) -> Frozen:
    if source.kind == "module":
        require("frozen" in payload, "unsafe_source")
    require(payload.get("artifacts") == "sgd" and "frozen" in payload and not payload.get("inputs"),
            "invalid_training")
    item = fields(payload["frozen"], "version selection", "version selection")
    kind = item["selection"]
    require(type(item["version"]) is int and item["version"] == VERSION
            and kind in ("automatic", "adapter", "explicit")
            and (kind == "explicit") == ("parameters" in payload)
            and (kind != "explicit" or type(payload.get("parameters")) is list)
            and (kind == "explicit" or "objective" in payload)
            and (kind == "adapter") == bool(source.adapters)
            and (source.kind == "transformers" or kind == "explicit"), "invalid_training")

    root = source.path.parent
    require(source.external and source.revision and not source.config_only and not source.processor
            and not source.pipeline and not source.weights, "invalid_training")
    if source.kind == "module":
        # Only the approved bytes captured by read_request are executable.
        # No model configuration or sibling code is imported from disk.
        require(source.code and source.path.name == "model.py" and source.path.stat().st_nlink == 1, "unsafe_source")
        _headers(root, source.external, "state")
    else:
        require(source.kind in ("transformers", "diffusers"), "invalid_training")
        _library(source)
    offset = 0
    for i, adapter in enumerate(source.adapters):
        require(adapter.path == root / f"adapter-{i:05d}" and adapter.scale != 0, "invalid_adapter")
        _directory(adapter.path, {"adapter_config.json", *(h.file for h in adapter.external)})
        require(local(adapter.path, "adapter_config.json").stat().st_nlink == 1, "invalid_path")
        _headers(adapter.path, adapter.external, "adapter", offset)
        offset += len(adapter.external)

    if not any((root / key).exists() or is_link(root / key) for key in (SELECTION, TRAINABLE)):
        return Frozen(kind)
    receipt, state = local(root, SELECTION), local(root, TRAINABLE)
    require(receipt.stat().st_nlink == 1 and state.stat().st_nlink == 1, "invalid_path")
    require(0 < receipt.stat().st_size <= MAX_METADATA and 8 < state.stat().st_size <= MAX_TRAINABLE_BYTES,
            "limit_exceeded")
    return Frozen(kind, receipt, state)


def selection(source_sha: str, parameters: list[dict]) -> dict:
    require(type(source_sha) is str and DIGEST.fullmatch(source_sha)
            and type(parameters) is list and 1 <= len(parameters) <= MAX_TRAINABLE, "invalid_training")
    for entry in parameters:
        fields(entry, "parameter file name", "parameter file name")
        require(all(type(s) is str for s in entry.values()) and KEY.fullmatch(entry["parameter"])
                and entry["parameter"] != "__metadata__"
                and 0 < len(entry["name"]) <= 1024 and entry["name"].isprintable(), "invalid_training")
    unique([p["name"] for p in parameters], "invalid_training")
    unique([p["parameter"] for p in parameters], "invalid_training")
    return {"version": VERSION, "sourceSha256": source_sha, "parameters": parameters}


def write_selection(result: Path, receipt: dict) -> None:
    encoded = json.dumps(receipt, separators=(",", ":"), ensure_ascii=True).encode()
    require(len(encoded) <= MAX_METADATA, "limit_exceeded")
    with (result / SELECTION).open("xb") as stream:
        stream.write(encoded)


def read_selection(file: Path) -> dict:
    raw = decode(read_limited(file, MAX_METADATA), "invalid_training")
    fields(raw, "version sourceSha256 parameters", "version sourceSha256 parameters")
    require(type(raw["version"]) is int and raw["version"] == VERSION, "invalid_training")
    return selection(raw["sourceSha256"], raw["parameters"])


def _verified_receipt(receipt: dict, request, limits: Limits):
    from .weights import inspect_source

    snapshot = inspect_source(request.source, limits)
    require(receipt["sourceSha256"] == snapshot.fingerprint, "invalid_result")
    weights = (snapshot.external if not snapshot.adapters else
               {k: v for state in snapshot.adapters for k, v in state.weights.items()})
    if request.training.parameters:
        require(tuple(p["parameter"] for p in receipt["parameters"]) == request.training.parameters,
                "invalid_result")
    if snapshot.adapters:
        require({p["name"] for p in receipt["parameters"]} == weights.keys(), "invalid_result")
    size = 0
    for item in receipt["parameters"]:
        weight = weights.get(item["name"])
        require(weight and weight.file == item["file"] and weight.dtype in ("float32", "float16", "bfloat16"),
                "invalid_result")
        size += byte_count("float32", weight.shape)
        require(size < MAX_TRAINABLE_BYTES, "limit_exceeded")
    return snapshot


def validate_selection(result: Path, request, limits: Limits) -> None:
    require(selecting(request) and not is_link(result) and [p.name for p in result.iterdir()] == [SELECTION],
            "invalid_result")
    file = local(result, SELECTION)
    require(file.stat().st_nlink == 1, "invalid_result")
    _verified_receipt(read_selection(file), request, limits)


def validate_artifact(manifest: dict, request, limits: Limits) -> None:
    """Recheck bindings in the host, without importing either native ORT runtime."""
    spec = request.training.frozen if request.training else None
    artifact = manifest.get("trainingArtifacts", {})
    require(bool(spec) == ("frozen" in artifact), "invalid_result")
    if not spec:
        return
    require(spec.receipt and spec.state, "invalid_result")
    receipt = read_selection(spec.receipt)
    source = _verified_receipt(receipt, request, limits)
    frozen = artifact["frozen"]
    keys = "version selection computeDtype parameters trainableSha256 ports"
    fields(frozen, keys, keys)
    require(type(frozen["version"]) is int and frozen["version"] == VERSION
            and frozen["selection"] == spec.selection and frozen["parameters"] == receipt["parameters"]
            and frozen["computeDtype"] == "float32" and frozen["trainableSha256"] == hashed(spec.state)
            and manifest["source"]["sha256"] == source.fingerprint
            and manifest["source"]["revision"] == request.source.revision
            and manifest["requestSha256"] == request.fingerprint, "invalid_result")
    expected = [{"name": f"parameter{i}", "parameter": p["parameter"], "gradient": f"gradient{i}"}
                for i, p in enumerate(receipt["parameters"])]
    require(artifact["parameters"] == expected, "invalid_result")
    external = manifest["externalWeights"]
    require(type(external) is list and external and type(frozen["ports"]) is list
            and len(external) == len(frozen["ports"])
            and len(external) + len(artifact["inputs"]) + 2 * len(expected) + 1 <= 65536, "invalid_result")
    mutable = {p["name"] for p in receipt["parameters"]}
    seen = set()
    for i, (entry, port) in enumerate(zip(external, frozen["ports"], strict=True)):
        name = entry["name"]
        require(name not in mutable and name not in seen and name in source.external
                and entry == source.external[name].value()
                and port == {"name": f"ig_frozen_{i:05d}", "weight": name}, "invalid_result")
        seen.add(name)
