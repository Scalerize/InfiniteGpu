"""Inspect local SafeTensors headers without touching tensor payloads."""

from __future__ import annotations

import hashlib
import json
import os
import struct
from dataclasses import dataclass, field, replace
from pathlib import Path

from .contract import (
    Adapter, BridgeError, Header, MAX_METADATA, MIB, Limits, Source, byte_count, decode, fields,
    hashed, is_link, local, read_limited, require,
)

SAFE_TYPES = {
    "F32": "float32", "F16": "float16", "BF16": "bfloat16", "F64": "float64",
    "U8": "uint8", "U16": "uint16", "U32": "uint32", "U64": "uint64",
    "I8": "int8", "I16": "int16", "I32": "int32", "I64": "int64", "BOOL": "bool",
    "F8_E4M3": "float8_e4m3fn", "F8_E5M2": "float8_e5m2",
}
COMPONENT_PREFIX = "infinitegpu.component."


@dataclass(frozen=True)
class Weight:
    name: str
    file: str
    offset: int
    bytes: int
    dtype: str
    shape: tuple[int, ...]
    # One opaque token per verified physical view, scoped to this header read.
    # Neither the portable manifest nor the public CLI accepts such tokens.
    _view: object | None = field(default=None, repr=False, compare=False)

    def shares_view(self, other) -> bool:
        return (isinstance(other, Weight) and self._view is not None and other._view is self._view
                and self.file == other.file and self.shape == other.shape
                and self.dtype == other.dtype and self.bytes == other.bytes)

    def value(self) -> dict:
        return {"name": self.name, "file": self.file, "offset": self.offset, "bytes": self.bytes,
                "dtype": self.dtype, "shape": list(self.shape)}


@dataclass(frozen=True)
class AdapterState:
    source: Adapter
    config: dict
    weights: dict[str, Weight]
    fingerprint: str


@dataclass(frozen=True)
class Snapshot:
    fingerprint: str
    external: dict[str, Weight]
    header_bytes: int
    adapters: tuple[AdapterState, ...] = ()


def _header(path: Path, header: Header, limit: int) -> tuple[list[Weight], int, str]:
    with path.open("rb") as src:
        prefix = src.read(8)
        require(len(prefix) == 8, "invalid_weights")
        size = struct.unpack("<Q", prefix)[0]
        require(0 < size <= limit - 8 and 8 + size <= header.size, "invalid_weights")
        data = src.read(size)
        require(len(data) == size and path.stat().st_size in (8 + size, header.size), "invalid_weights")
    result = []
    description = decode(data, "invalid_weights")
    metadata = description.pop("__metadata__", {})
    require(type(metadata) is dict and all(type(value) is str for value in metadata.values()), "invalid_weights")
    for key, raw in description.items():
        require(0 < len(key) <= 1024 and all(c.isprintable() for c in key), "invalid_weights")
        spec = fields(raw, "dtype shape data_offsets", "dtype shape data_offsets")
        dtype = spec["dtype"]
        shape = spec["shape"]
        offsets = spec["data_offsets"]
        require(type(dtype) is str and dtype in SAFE_TYPES and type(shape) is list and type(offsets) is list
                and len(offsets) == 2 and all(type(i) is int for i in offsets), "invalid_weights")
        start, end = offsets
        dtype = SAFE_TYPES[dtype]
        length = byte_count(dtype, shape)
        require(0 <= start <= end <= header.size - 8 - size and end - start == length, "invalid_weights")
        if header.component:
            key = f"{COMPONENT_PREFIX}{header.component}.{key}"
        result.append(Weight(key, header.file, 8 + size + start, length, dtype, tuple(shape)))
    cursor = size + 8
    for span in sorted(result, key=lambda x: (x.offset, x.bytes)):
        require(span.offset == cursor, "invalid_weights")
        cursor += span.bytes
    require(result and cursor == header.size, "invalid_weights")
    if views := header.shared_views:
        stat = path.stat()
        require(not metadata and stat.st_nlink == 1 and stat.st_size == size + 8 < header.size
                and hashlib.sha256(data).hexdigest() == views.header_sha256, "invalid_weights")
        for anchor, index in views.pairs:
            require(index < len(result), "invalid_weights")
            first, linked = result[anchor], result[index]
            require(first.bytes == linked.bytes > 0 and first.dtype == linked.dtype
                    and first.shape == linked.shape, "invalid_weights")
            if first._view is None:
                first = result[anchor] = replace(first, _view=object())
            result[index] = replace(linked, _view=first._view)
    return result, size + 8, hashlib.sha256(prefix + data).hexdigest()


def read_header(path: Path, header: Header, limit: int = MAX_METADATA) -> tuple[list[Weight], int, str]:
    try:
        return _header(path, header, limit)
    except BridgeError as error:
        raise BridgeError("invalid_weights") from error


def _files(path: Path):
    count = 0

    def missing(_):
        raise BridgeError("invalid_path")

    for base, directories, files in os.walk(path, onerror=missing, followlinks=False):
        count += len(directories) + len(files)
        require(count <= 16384, "limit_exceeded")
        for entry in directories:
            require(not is_link(Path(base) / entry), "invalid_path")
        for entry in files:
            relative = (Path(base) / entry).relative_to(path).as_posix()
            file = local(path, relative)
            require(file.suffix.lower() in (
                ".json", ".txt", ".model", ".tiktoken", ".vocab", ".bpe", ".safetensors", ".md",
                ".yaml", ".yml", ".jinja", ".jinja2", ".merges",
            ) or entry == ".gitattributes", "unsafe_source")
            yield relative, file


def fingerprint(entries: list) -> str:
    return hashlib.sha256(json.dumps(entries, separators=(",", ":")).encode()).hexdigest()


def inventory(source: Source) -> dict[str, Weight]:
    """Compare ambiguous architecture declarations against real tensor names."""
    declared = {h.file: h for h in source.external}
    remaining = MAX_METADATA
    result = {}
    for relative, file in sorted(_files(source.path)):
        if file.suffix != ".safetensors":
            continue
        header = declared.get(relative) or Header(relative, file.stat().st_size)
        tensors, used, _ = read_header(file, header, remaining)
        remaining -= used
        for value in tensors:
            require(value.name not in result, "invalid_weights")
            result[value.name] = value
    require(result, "invalid_weights")
    return result


def _adapter_state(source: Adapter, header_budget: int, metadata_budget: int, state_budget: int):
    headers = {h.file: h for h in source.external}
    sizes = 0
    weights = {}
    data_size = 0
    metadata_size = 0
    config = None
    fingerprints = []
    for relative, file in sorted(_files(source.path)):
        if relative == "adapter_config.json":
            raw = read_limited(file, min(metadata_budget, MIB))
            metadata_size += len(raw)
            config = decode(raw, "invalid_adapter")
            fingerprints.append((relative, len(raw), hashlib.sha256(raw).hexdigest()))
        elif file.suffix == ".safetensors":
            if source.external:
                require(relative in headers, "invalid_adapter")
                shard = headers.pop(relative)
            else:
                shard = Header(relative, file.stat().st_size)
                data_size += shard.size
                require(data_size <= state_budget, "limit_exceeded")
            items, read, digest = read_header(file, shard, header_budget - sizes)
            sizes += read
            for item in items:
                require(item.name not in weights and item.bytes > 0, "invalid_adapter")
                weights[item.name] = item
            fingerprints.append((relative, shard.size, digest if source.external else hashed(file)))
        else:
            require(file.suffix == ".md" or file.name == ".gitattributes"
                    or file.name.endswith(".safetensors.index.json"), "unsafe_source")
    require(config and weights and not headers, "invalid_adapter")
    return AdapterState(source, config, weights, fingerprint(fingerprints)), sizes, metadata_size, data_size


def inspect_source(source: Source, limits: Limits) -> Snapshot:
    fingerprints = []
    if source.code is not None:
        if source.weights:
            require(source.weights.stat().st_size <= limits.state_mib * MIB, "limit_exceeded")
        code = hashlib.sha256(source.code).hexdigest()
        if not source.external:
            return Snapshot(code, {}, 0)
        fingerprints.append(("module", len(source.code), code))
        members = ((h.file, local(source.path.parent, h.file)) for h in source.external)
    else:
        members = _files(source.path)

    headers = {h.file: h for h in source.external}
    index = {}
    metadata = payload = header_size = 0
    for relative, file in sorted(members):
        require(file.name != "adapter_config.json", "missing_base")
        size = file.stat().st_size
        if relative in headers:
            shard = headers.pop(relative)
            weights, read, digest = read_header(file, shard, MAX_METADATA - header_size)
            require(not shard.component or size == read, "invalid_weights")
            header_size += read
            for weight in weights:
                require(weight.name not in index, "invalid_weights")
                index[weight.name] = weight
            fingerprints.append((relative, shard.size, digest))
            continue
        if file.suffix == ".safetensors":
            require(not source.external and not source.config_only, "invalid_weights")
            payload += size
            require(payload <= limits.state_mib * MIB, "limit_exceeded")
        else:
            metadata += size
            require(metadata <= MAX_METADATA, "limit_exceeded")
            if file.name in ("config.json", "model_index.json", "modular_model_index.json", "tokenizer_config.json"):
                config = decode(read_limited(file, MAX_METADATA), "invalid_source")
                require(not config.get("auto_map") and not config.get("custom_pipeline"), "unsafe_source")
            elif file.name.endswith(".index.json") and not source.external:
                # Shard resolution is also performed in native library code.
                # Validate every path before the library can open any shard.
                metadata_index = decode(read_limited(file, MAX_METADATA), "invalid_weights")
                mapping = metadata_index.get("weight_map")
                require(type(mapping) is dict and mapping and all(
                    type(v) is str and v.endswith(".safetensors") for v in mapping.values()), "invalid_weights")
                for shard in set(mapping.values()):
                    local(file.parent, shard)
        fingerprints.append((relative, size, hashed(file)))
    require(not headers, "invalid_weights")
    require(source.config_only or payload or index, "invalid_weights")
    adapters = []
    keys = set(index)
    for adapter in source.adapters:
        state, size, config_size, used = _adapter_state(adapter, MAX_METADATA - header_size,
                                                       MAX_METADATA - metadata, limits.state_mib * MIB - payload)
        require(keys.isdisjoint(state.weights), "invalid_adapter")
        keys.update(state.weights)
        adapters.append(state)
        fingerprints.append(("adapter", adapter.revision, adapter.scale, state.fingerprint))
        header_size += size
        metadata += config_size
        payload += used
    return Snapshot(fingerprint(fingerprints), index, header_size, tuple(adapters))
