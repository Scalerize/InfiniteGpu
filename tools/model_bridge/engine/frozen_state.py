"""Bind only the explicitly selected FP32 values to an external training graph.

A checkpoint tensor is eligible for updates only if it maps directly to one
logical parameter. Conversions may still consume any number of frozen weights.
The original byte ranges never stand in for converted bytes in the manifest.
"""

from __future__ import annotations

import hashlib
from dataclasses import dataclass, replace
from pathlib import Path

import numpy as np
from onnx import TensorProto as T, helper

from . import VERSION
from .contract import MIB, Frozen, Header, byte_count, require
from .frozen_contract import MAX_TRAINABLE_BYTES, read_selection, selection, write_selection
from .onnx_graph import TYPES, shape
from .onnx_lowering import values
from .weights import Snapshot, Weight, read_header


def compute_weight(weight: Weight) -> Weight:
    """Keep offsets tied to the source while tracing floating operations at FP32."""
    if weight.dtype in ("float16", "bfloat16"):
        return replace(weight, dtype="float32", bytes=byte_count("float32", weight.shape))
    require(weight.dtype == "float32" or not weight.dtype.startswith(("float", "bfloat")),
            "invalid_training")
    return weight


def _trainable_file(path: Path, expected: dict[str, Weight]) -> tuple[list[T], str]:
    """Accept only a dense blob of finite FP32 tensors with the exact logical keys."""
    size = path.stat().st_size
    require(8 < size <= MAX_TRAINABLE_BYTES, "limit_exceeded")
    entries, header_size, header_digest = read_header(path, Header(path.name, size), 8 * MIB + 8)
    require({e.name for e in entries} == expected.keys(), "invalid_weights")
    tensors = []
    with path.open("rb") as stream:
        # Hash the actual bytes serialized into ONNX. Do not rely on the
        # file still being identical when opened again after conversion.
        digest = hashlib.sha256(stream.read(header_size))
        require(digest.hexdigest() == header_digest, "invalid_weights")
        for entry in sorted(entries, key=lambda e: e.offset):
            require(entry.dtype == "float32" and entry.shape == expected[entry.name].shape, "invalid_weights")
            require(stream.tell() == entry.offset, "invalid_weights")
            raw = stream.read(entry.bytes)
            require(len(raw) == entry.bytes and np.isfinite(np.frombuffer(raw, dtype="<f4")).all(), "invalid_weights")
            digest.update(raw)
            tensors.append(T(name=entry.name, dims=entry.shape, data_type=T.FLOAT, raw_data=raw))
        require(not stream.read(1), "invalid_weights")
    return tensors, digest.hexdigest()


def _external_ports(graph, external: dict[str, Weight], logical: dict[str, str], trainable: list[T]) -> None:
    """Materialize the mutable subset and restore storage precision at frozen ports."""
    ports = {p.name: p for p in graph.input}
    require(external.keys() <= ports.keys() and logical.keys() < external.keys(), "invalid_weights")
    occupied = values(graph)
    replacements = {}
    casts = []
    for name, actual in external.items():
        port = ports[name]
        require(tuple(shape(port)) == actual.shape, "invalid_weights")
        target = port.type.tensor_type
        if name in logical:
            key = logical[name]
            require((name == key or key not in occupied) and target.elem_type == T.FLOAT, "invalid_weights")
            replacements[name] = key
            occupied.add(key)
            continue
        if target.elem_type == TYPES[actual.dtype]:
            continue
        require(actual.dtype in ("float16", "bfloat16") and target.elem_type == T.FLOAT, "invalid_weights")
        target.elem_type = TYPES[actual.dtype]
        converted = f"ig_compute_{len(casts)}"
        require(converted not in occupied, "invalid_weights")
        occupied.add(converted)
        casts.append(helper.make_node("Cast", [name], [converted], to=T.FLOAT))
        replacements[name] = converted
    require(all(v.name not in replacements for v in graph.output), "invalid_weights")
    for node in graph.node:
        for i, key in enumerate(node.input):
            if key in replacements:
                node.input[i] = replacements[key]
    nodes = list(graph.node)
    del graph.node[:]
    graph.node.extend(casts)
    graph.node.extend(nodes)
    del graph.input[:]
    graph.input.extend(port for name, port in ports.items() if name not in logical)
    graph.initializer.extend(trainable)
    del graph.value_info[:]


def localize_casts(graph, external: dict[str, Weight]) -> None:
    """Keep widened tensors near their users, even after ORT sorts the graph."""
    narrow = {name for name, w in external.items() if w.dtype in ("float16", "bfloat16")}
    if not narrow:
        return
    casts = {node.output[0]: node for node in graph.node
             if not node.domain and node.op_type == "Cast" and node.input[0] in narrow
             and any(a.name == "to" and a.i == T.FLOAT for a in node.attribute)}
    require(len(casts) == len(narrow) and {n.input[0] for n in casts.values()} == narrow,
            "invalid_weights")
    pending = dict(casts)
    ordered = []
    for node in graph.node:
        if node.output and node.output[0] in casts:
            continue
        for key in node.input:
            if key in pending:
                ordered.append(pending.pop(key))
        ordered.append(node)
    require(not pending, "invalid_weights")
    del graph.node[:]
    graph.node.extend(ordered)


@dataclass(frozen=True)
class Checkpoint:
    physical: dict[str, Weight]
    direct: dict[str, str]
    fingerprint: str

    @classmethod
    def resolve(cls, snapshot: Snapshot, bindings: dict[str, Weight], logical: dict,
                available: set[str]) -> Checkpoint:
        # Bind by physical key only after inspection proved uniqueness across
        # the pinned base checkpoint and every attached adapter.
        original = dict(snapshot.external)
        for adapter in snapshot.adapters:
            original.update(adapter.weights)
        emitted = {}
        for virtual in bindings.values():
            real = original.get(virtual.name)
            require(real and real.name not in emitted and compute_weight(real) == virtual, "invalid_weights")
            emitted[real.name] = real
        names = {}
        for key in available:
            weight = logical.get(key)
            if isinstance(weight, Weight) and weight.name in emitted:
                require(weight.name not in names, "invalid_weights")
                names[weight.name] = key
        return cls(emitted, names, snapshot.fingerprint)

    def logical(self, physical) -> tuple[str, ...]:
        require(physical and set(physical) <= self.direct.keys(), "invalid_training")
        return tuple(self.direct[key] for key in physical)

    def adapter(self, snapshot: Snapshot, adapters: list[dict]) -> tuple[str, ...]:
        require(adapters and len(adapters) == len(snapshot.adapters), "invalid_adapter")
        # Evaluation mode ensures a deterministic forward pass. Refuse to
        # silently disable dropout requested by the author for LoRA training.
        for state in snapshot.adapters:
            require(state.config.get("peft_type") == "LORA" and state.config.get("lora_dropout", 0) == 0,
                    "unsupported_adapter")
        keys = dict.fromkeys(target[side] for adapter in adapters
                             for target in adapter["targets"] for side in ("a", "b"))
        require(keys.keys() == {k for a in snapshot.adapters for k in a.weights}, "invalid_adapter")
        return self.logical(keys)

    def prepare(self, graph, frozen: Frozen, selected: tuple[str, ...], result: Path,
                manifest: dict) -> dict[str, Weight] | None:
        reverse = {key: self.physical[name] for name, key in self.direct.items()}
        require(selected and set(selected) <= reverse.keys() and len(selected) < len(self.physical),
                "invalid_training")
        mutable = {key: reverse[key] for key in selected}
        require(all(w.dtype in ("float32", "float16", "bfloat16") for w in mutable.values()),
                "invalid_training")
        require(sum(byte_count("float32", w.shape) for w in mutable.values()) < MAX_TRAINABLE_BYTES,
                "limit_exceeded")
        receipt = selection(self.fingerprint, [
            {"parameter": key, "file": w.file, "name": w.name} for key, w in mutable.items()
        ])
        if frozen.state is None:
            write_selection(result, receipt)
            return None
        require(frozen.receipt and read_selection(frozen.receipt) == receipt, "invalid_training")
        tensors, digest = _trainable_file(frozen.state, mutable)
        aliases = {w.name: key for key, w in mutable.items()}
        _external_ports(graph, self.physical, aliases, tensors)
        # Consumed by package_sgd after the joint ONNX graph is validated.
        manifest["_frozen"] = {
            "version": VERSION, "selection": frozen.selection, "computeDtype": "float32",
            "parameters": receipt["parameters"], "trainableSha256": digest,
        }
        external = {k: w for k, w in self.physical.items() if k not in aliases}
        localize_casts(graph, external)
        return external
