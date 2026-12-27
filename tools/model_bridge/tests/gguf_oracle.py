"""Independent, test-only GGUF writer and numerical oracle from llama.cpp.

The generated checkpoints contain synthetic tensors only. Neither this module
nor the gguf wheel is part of the production converter.
"""

from __future__ import annotations

import hashlib
import importlib.metadata
import re
import struct
import sys
from dataclasses import dataclass
from functools import cache
from pathlib import Path

import numpy as np


@cache
def _library():
    bridge = Path(__file__).resolve().parents[1]
    requirements = (bridge / "requirements-test-win-py312.lock").read_text(encoding="utf-8")
    match = re.search(r"^gguf==([0-9.]+) --hash=sha256:([a-f0-9]{64})$", requirements, re.MULTILINE)
    if not match:
        raise RuntimeError("Missing gguf test dependency")
    version, fingerprint = match.groups()
    # Existing development environments can keep the wheel outside the
    # interpreter. Verify the pinned pure-Python archive before importing it.
    wheel = bridge.parents[1] / "artifacts" / "engine-v2" / "fixture-deps" / f"gguf-{version}-py3-none-any.whl"
    if wheel.is_file():
        with wheel.open("rb") as stream:
            if hashlib.file_digest(stream, "sha256").hexdigest() != fingerprint:
                raise RuntimeError("The cached gguf test wheel differs from the lock file")
        sys.path.insert(0, str(wheel))
        try:
            import gguf
        finally:
            sys.path.pop(0)
        if not Path(gguf.__file__).is_relative_to(wheel):
            raise RuntimeError("An unexpected gguf package was loaded")
    else:
        if importlib.metadata.version("gguf") != version:
            raise RuntimeError("Install the pinned gguf test dependency")
        import gguf
    return gguf


def write(path: Path, values: dict[str, np.ndarray], *, quantized=False) -> None:
    gguf = _library()
    if path.exists() or path.is_symlink() or sys.byteorder != "little":
        raise ValueError("Choose a new GGUF destination on a little-endian host")
    writer = gguf.GGUFWriter(path, arch="independent")
    try:
        # Keep the physical directory deliberately distinct from lexical
        # key order. All tensors are named by the approved module's state.
        for key in sorted(values, reverse=True):
            array = np.ascontiguousarray(values[key], dtype=np.float32)
            if quantized and array.ndim == 2:
                encoding = gguf.GGMLQuantizationType.Q4_0
                writer.add_tensor(key, gguf.quantize(array, encoding), raw_dtype=encoding)
            else:
                writer.add_tensor(key, array)
        writer.write_header_to_file()
        writer.write_kv_data_to_file()
        writer.write_tensors_to_file()
    finally:
        writer.close()


def _q4_reference(blocks: bytes) -> np.ndarray:
    # Each block stores one little-endian half scale and sixteen bytes.
    # Their low nibbles give the first sixteen values and the high nibbles
    # give the next sixteen. Decode one value at a time for an independent
    # check of packed order and signed zero against the vectorized library.
    values = []
    for scale, packed in struct.iter_unpack("<e16s", blocks):
        for shift in (0, 4):
            values.extend(scale * (((code >> shift) & 15) - 8) for code in packed)
    return np.asarray(values, dtype="<f4")


@dataclass(frozen=True)
class Archive:
    arrays: dict[str, np.ndarray]
    physical: dict[str, dict]


def read(path: Path, *, quantized=False) -> Archive:
    gguf = _library()
    if path.stat().st_size > 1 << 20 or sys.byteorder != "little":
        raise ValueError("Expected a miniature GGUF fixture")
    reader = gguf.GGUFReader(path)
    arrays, physical = {}, {}
    end = int(reader.data_offset)
    for tensor in sorted(reader.tensors, key=lambda value: value.data_offset):
        key = tensor.name
        start = int(tensor.data_offset)
        shape = tuple(reversed(tensor.shape.tolist()))
        encoded = tensor.data.tobytes()
        expected = "Q4_0" if quantized and len(shape) == 2 else "F32"
        if (key in arrays or tensor.tensor_type.name != expected or start < end
                or start % reader.alignment or len(encoded) != tensor.n_bytes):
            raise ValueError("Unexpected GGUF tensor layout")
        end = start + len(encoded)
        decoded = np.array(gguf.dequantize(tensor.data, tensor.tensor_type), dtype="<f4", copy=True, order="C")
        if decoded.shape != shape or not np.isfinite(decoded).all():
            raise ValueError("Unexpected GGUF tensor shape or value")
        if expected == "Q4_0":
            reference = _q4_reference(encoded).reshape(shape)
            if reference.tobytes() != decoded.tobytes():
                raise ValueError("The Q4_0 block decoder and gguf-py disagree")
        arrays[key] = decoded
        physical[key] = {"encoding": expected, "shape": list(shape), "offset": start, "bytes": len(encoded),
                         "sha256": hashlib.sha256(encoded).hexdigest()}
    return Archive(arrays, physical)
