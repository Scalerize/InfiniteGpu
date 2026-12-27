"""Tensor boundary shared by graph capture, dynamic execution and training."""

from __future__ import annotations

import hashlib
from pathlib import Path

import numpy as np
import torch

from .contract import (
    BridgeError, ITEM_BYTES, MIB, Dimension, Limits, Request, TensorInput,
    byte_count, hashed, require,
)
from .structured_inputs import bind_relations

# NumPy has no portable bfloat16 / float8 representation in an NPY header.
RAW_STORAGE = {"bfloat16": "uint16", "float8_e4m3fn": "uint8", "float8_e5m2": "uint8"}


def dtype_name(value: torch.Tensor) -> str:
    dtype = str(value.dtype).removeprefix("torch.")
    require(dtype in ITEM_BYTES and value.layout == torch.strided, "invalid_signature")
    return dtype


def metadata(value: torch.Tensor) -> dict:
    return {"dtype": dtype_name(value), "shape": [n if type(n) is int else str(n) for n in value.shape]}


def _array(tensor: torch.Tensor) -> np.ndarray:
    tensor = tensor.detach().cpu().contiguous()
    storage = RAW_STORAGE.get(dtype_name(tensor))
    return (tensor.view(getattr(torch, storage)) if storage else tensor).numpy()


def _load_npy(file: Path, item: TensorInput, remaining: int) -> torch.Tensor:
    try:
        # Validate dimensions and exact payload size before allocating an array.
        # Neither pickle nor zip archives are accepted, including renamed ones.
        with file.open("rb") as stream:
            version = np.lib.format.read_magic(stream)
            require(version in ((1, 0), (2, 0)), "invalid_signature")
            header = (np.lib.format.read_array_header_1_0 if version == (1, 0)
                      else np.lib.format.read_array_header_2_0)
            shape, fortran, dtype = header(stream)
            require(dtype == np.dtype(RAW_STORAGE.get(item.dtype, item.dtype)) and dtype.isnative
                    and not dtype.hasobject and len(shape) == len(item.shape), "shape_mismatch")
            size = byte_count(item.dtype, shape)
            require(size <= remaining, "limit_exceeded")
            require(file.stat().st_size == stream.tell() + size, "shape_mismatch")
            data = np.fromfile(stream, dtype=dtype, count=size // dtype.itemsize)
            array = data.reshape(shape, order="F" if fortran else "C")
            result = torch.from_numpy(np.ascontiguousarray(array) if array.ndim else array)
            return result.view(getattr(torch, item.dtype)) if item.dtype in RAW_STORAGE else result
    except (ValueError, EOFError, OSError, TypeError) as error:
        raise BridgeError("invalid_signature") from error


def validate_shape(spec: TensorInput, tensor: torch.Tensor, dimensions: dict[str, Dimension],
                   symbols: dict[str, int]) -> None:
    require(spec.dtype == dtype_name(tensor) and len(spec.shape) == tensor.dim(), "shape_mismatch")
    for axis, actual in zip(spec.shape, tensor.shape, strict=True):
        if type(axis) is int:
            require(axis == actual, "shape_mismatch")
        else:
            dim = dimensions[axis]
            require(dim.minimum <= actual <= dim.maximum and symbols.setdefault(axis, actual) == actual,
                    "shape_mismatch")


def read_inputs(request: Request, limits: Limits) -> tuple[torch.Tensor, ...]:
    remaining = limits.input_mib * MIB
    values = {}
    tensors = []
    # Bind symbols from all concrete examples before synthesizing missing ones.
    for spec in request.inputs:
        if spec.file is not None:
            tensor = _load_npy(spec.file, spec, remaining)
            validate_shape(spec, tensor, request.dimensions, values)
            remaining -= tensor.numel() * tensor.element_size()
            tensors.append(tensor)
        else:
            tensors.append(None)
    bind_relations(request.relations, request.dimensions, values)
    for i, spec in enumerate(request.inputs):
        if tensors[i] is None:
            shape = tuple(v if type(v) is int else values.get(v, request.dimensions[v].example) for v in spec.shape)
            remaining -= byte_count(spec.dtype, shape)
            require(remaining >= 0, "limit_exceeded")
            tensors[i] = torch.zeros(shape, dtype=getattr(torch, spec.dtype))
        if request.training and spec.name in request.training.inputs:
            require(tensors[i].is_floating_point(), "invalid_training")
            tensors[i].requires_grad_(True)
    return tuple(tensors)


def _tile(tensor: torch.Tensor, shape: tuple[int, ...]) -> torch.Tensor:
    if tensor.shape == shape:
        return tensor
    # Fill in place so the only allocation is the already budgeted result.
    # A linked extent may grow from e.g. 3 to 5 rather than from 1 to 2.
    result = tensor.new_empty(shape)
    filled = list(tensor.shape)
    result[tuple(slice(n) for n in filled)].copy_(tensor.detach())
    for axis, target in enumerate(shape):
        require(filled[axis] <= target and (not target or filled[axis] > 0), "shape_mismatch")
        while filled[axis] < target:
            length = min(filled[axis], target - filled[axis])
            source = [slice(n) for n in filled]
            destination = source.copy()
            source[axis] = slice(length)
            destination[axis] = slice(filled[axis], filled[axis] + length)
            result[tuple(destination)].copy_(result[tuple(source)])
            filled[axis] += length
    return result.requires_grad_(tensor.requires_grad)


def trace_inputs(request: Request, values: tuple[torch.Tensor, ...], limits: Limits) -> tuple[torch.Tensor, ...]:
    """Keep dynamic axes symbolic even when the real example contains one row.

    Only the tracer receives this representative. The request, concrete input
    files, processor results and authorized eager invocation remain unchanged.
    """
    symbols = {}
    for spec, tensor in zip(request.inputs, values, strict=True):
        validate_shape(spec, tensor, request.dimensions, symbols)
    bind_relations(request.relations, request.dimensions, symbols)
    expand = {request.relations[k].base if k in request.relations else k
              for k, size in symbols.items() if size == 1}
    if not expand:
        return values
    for key in expand:
        require(symbols[key] < request.dimensions[key].maximum, "unsupported_guard")
        symbols[key] += 1
    for key, rule in request.relations.items():
        symbols[key] = rule.apply(symbols[rule.base])
    shapes = [tuple(symbols.get(axis, axis) for axis in spec.shape) for spec in request.inputs]
    required = sum(t.numel() * t.element_size() for t in values)
    required += sum(byte_count(spec.dtype, shape)
                    for spec, shape, t in zip(request.inputs, shapes, values, strict=True) if shape != t.shape)
    require(required <= limits.input_mib * MIB, "limit_exceeded")
    return tuple(_tile(t, shape) for t, shape in zip(values, shapes, strict=True))


def state_info(model: torch.nn.Module, limits: Limits, external: bool) -> tuple[list[dict], list[dict], str | None]:
    entries: list[list[dict]] = [[], []]
    remaining = limits.state_mib * MIB
    fingerprint = hashlib.sha256()
    persistent = set(model.state_dict())
    for category, values in enumerate((model.named_parameters(remove_duplicate=False),
                                       model.named_buffers(remove_duplicate=False))):
        seen = {}
        for key, tensor in values:
            if id(tensor) in seen:
                seen[id(tensor)]["aliases"].append(key)
                continue
            entry = {"name": key, **metadata(tensor), "requiresGrad": tensor.requires_grad,
                     "aliases": [], "persistent": key in persistent}
            seen[id(tensor)] = entry
            entries[category].append(entry)
            if external:
                continue
            remaining -= tensor.numel() * tensor.element_size()
            require(remaining >= 0, "limit_exceeded")
            fingerprint.update(key.encode())
            fingerprint.update(b"\0")
            fingerprint.update(str(tensor.dtype).encode())
            fingerprint.update(str(tuple(tensor.shape)).encode())
            fingerprint.update(memoryview(_array(tensor)).cast("B") if tensor.numel() else b"")
    return entries[0], entries[1], None if external else fingerprint.hexdigest()


def write_outputs(result: Path, records: list[dict], values: tuple[torch.Tensor, ...], limits: Limits) -> None:
    remaining = limits.output_mib * MIB
    require(len(records) == len(values), "invalid_result")
    for index, (entry, tensor) in enumerate(zip(records, values, strict=True)):
        require(isinstance(tensor, torch.Tensor), "invalid_signature")
        description = metadata(tensor)
        size = byte_count(description["dtype"], description["shape"])
        require(size <= remaining, "limit_exceeded")
        path = result / f"output{index:03d}.npy"
        with path.open("xb") as stream:
            np.save(stream, _array(tensor), allow_pickle=False)
        length = path.stat().st_size
        remaining -= length
        require(remaining >= 0, "limit_exceeded")
        entry.update(**description, file=path.name, bytes=length, sha256=hashed(path))
        if description["dtype"] in RAW_STORAGE:
            entry["storageDtype"] = RAW_STORAGE[description["dtype"]]
