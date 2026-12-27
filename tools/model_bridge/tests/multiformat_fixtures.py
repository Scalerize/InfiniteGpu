"""Write tiny equivalent checkpoints for the native directory readers, entirely offline."""

from __future__ import annotations

import json
import sys
from pathlib import Path

import numpy as np
import torch
from safetensors.torch import load_file, save_file

sys.path.insert(0, str(Path(__file__).resolve().parent))
import gguf_oracle
import multiformat_model
from fixtures import checkpoint_identity, expected, save
from portable_layout import APPROVAL, FORMATS, PROGRAM

# Generation-only dependencies. Never import either helper from the bridge.
try:
    import msgpack
except ImportError:
    from pip._vendor import msgpack

try:
    import h5py
except ImportError:
    # The locked training sidecar already contains h5py. Keep its separate
    # ONNX Runtime package off the inference interpreter's search path.
    sys.path.append(str(Path(sys.prefix).resolve() / "training-cpu"))
    try:
        import h5py
    finally:
        sys.path.pop()


def _variables(state: dict) -> dict:
    # TensorFlow and Flax store [spatial..., input, output].
    return {
        "dense": {"kernel": state["dense.weight"].t().contiguous().numpy(),
                  "bias": state["dense.bias"].numpy()},
        "conv": {"kernel": state["conv.weight"].permute(2, 3, 1, 0).contiguous().numpy(),
                 "moving_mean": state["conv.running_mean"].numpy()},
    }


def _write_keras(path: Path, layers: dict):
    with h5py.File(path, "x", libver="earliest") as file:
        weights = file.create_group("model_weights")
        weights.attrs["layer_names"] = [name.encode() for name in layers]
        for name, variables in layers.items():
            group = weights.create_group(name)
            group.attrs["weight_names"] = [f"{name}/{role}:0".encode() for role in variables]
            for role, value in variables.items():
                group.create_dataset(f"{name}/{role}:0", data=value, dtype="<f4", chunks=None, track_times=False)


def _flax_array(value: np.ndarray, chunked: bool):
    if chunked and value.ndim >= 2:
        # Seven values deliberately cross both row and channel boundaries.
        flat = value.reshape(-1)
        return {
            "__msgpack_chunked_array__": True,
            "shape": {str(i): n for i, n in enumerate(value.shape)},
            "chunks": {str(i // 7): _flax_array(flat[i:i + 7], False) for i in range(0, flat.size, 7)},
        }
    payload = msgpack.packb([list(value.shape), value.dtype.name, value.tobytes()], use_bin_type=True)
    return msgpack.ExtType(1, payload)


def _write_flax(path: Path, variables: dict, chunked: bool):
    dense, conv = variables["dense"], variables["conv"]
    state = {
        "params": {
            "dense": {name: _flax_array(array, chunked) for name, array in dense.items()},
            "conv": {"kernel": _flax_array(conv["kernel"], chunked)},
        },
        "batch_stats": {"conv": {"mean": _flax_array(conv["moving_mean"], False)}},
    }
    path.write_bytes(msgpack.packb(state, use_bin_type=True))


def _write_shards(path: Path, state: dict):
    files = {}
    for i, keys in enumerate((("conv.weight", "dense.bias"), ("conv.running_mean", "dense.weight"))):
        name = f"pytorch_model-{i + 1:05d}-of-00002.bin"
        torch.save({k: state[k] for k in keys}, path / name)
        files.update(dict.fromkeys(keys, name))
    save(path / "pytorch_model.bin.index.json", {
        "metadata": {"total_size": sum(t.numel() * t.element_size() for t in state.values())},
        "weight_map": files,
    })


def _read_flax(path: Path):
    def array(code, payload):
        if code != 1:
            raise ValueError("Unexpected extension type")
        shape, dtype, data = msgpack.unpackb(payload, raw=False)
        return np.frombuffer(data, dtype=dtype).reshape(shape)

    def join(value):
        if not isinstance(value, dict):
            return value
        assert value["__msgpack_chunked_array__"] is True
        sizes = tuple(value["shape"][str(i)] for i in range(len(value["shape"])))
        pieces = [value["chunks"][str(i)] for i in range(len(value["chunks"]))]
        return np.concatenate(pieces).reshape(sizes)

    state = msgpack.unpackb(path.read_bytes(), ext_hook=array, raw=False)
    params = state["params"]
    return {
        "dense": {k: join(v) for k, v in params["dense"].items()},
        "conv": {"kernel": join(params["conv"]["kernel"]), "moving_mean": state["batch_stats"]["conv"]["mean"]},
    }


def _read_keras(path: Path):
    with h5py.File(path, "r") as file:
        root = file["model_weights"]
        return {key: {k.removesuffix(":0"): array[:] for k, array in root[key][key].items()} for key in root}


def _torch_files(path: Path, kind: str) -> dict:
    if kind == "gguf":
        weights = gguf_oracle.read(path / "model.gguf").arrays
        return {key: torch.from_numpy(v) for key, v in weights.items()}
    if kind == "safetensors":
        return load_file(path / "state.safetensors")
    if kind != "shards":
        return torch.load(path / "pytorch_model.bin", map_location="cpu", weights_only=True)
    descriptor = json.loads((path / "pytorch_model.bin.index.json").read_text())
    weights = {}
    for file in sorted(path.glob("*.bin")):
        subset = torch.load(file, map_location="cpu", weights_only=True)
        assert all(descriptor["weight_map"][key] == file.name for key in subset)
        weights.update(subset)
    assert weights.keys() == descriptor["weight_map"].keys()
    return weights


def _check(directory: Path, kind: str, state: dict, x, scores) -> float:
    if kind.startswith("flax") or kind == "keras":
        variables = (_read_keras(directory / "tf_model.h5") if kind == "keras"
                     else _read_flax(directory / "flax_model.msgpack"))
        for name, layer in _variables(state).items():
            for role, value in layer.items():
                np.testing.assert_array_equal(variables[name][role], value)
        # Compare independently in spatial-first layout, with no PyTorch
        # convolution, no payload rewrite and no reverse weight permutation.
        dense, conv = variables["dense"], variables["conv"]
        inputs = x.numpy()
        windows = np.lib.stride_tricks.sliding_window_view(inputs, (2, 4), axis=(2, 3))
        maps = np.einsum("bihwxy,xyio->bohw", windows, conv["kernel"])
        projected = inputs.mean(axis=(2, 3)) @ dense["kernel"] + dense["bias"]
        actual = projected + np.tanh(maps.mean(axis=(2, 3)) - conv["moving_mean"])
    else:
        loaded = _torch_files(directory, kind)
        torch.testing.assert_close(loaded, state, rtol=0, atol=0)
        model = multiformat_model.build().eval()
        model.load_state_dict(loaded, strict=True)
        with torch.no_grad():
            actual = model(x).numpy()
    np.testing.assert_allclose(actual, scores.numpy(), atol=1e-6, rtol=1e-6)
    return float(np.max(np.abs(actual - scores.numpy())))


def create(root: Path):
    root.mkdir()
    original = root / "reference"
    for kind in FORMATS:
        (original / kind).mkdir(parents=True)
    torch.manual_seed(235)
    model = multiformat_model.build().eval()
    state = dict(model.state_dict())
    # Unique, bounded values make axis swaps observable. All storage is FP32.
    for index, value in enumerate(state.values()):
        flat = torch.arange(value.numel(), dtype=torch.float32)
        value.copy_(((flat - flat.mean() + index) / max(16, 2 * flat.numel())).reshape(value.shape))
    x = (torch.arange(4 * 3 * 4 * 7, dtype=torch.float32).reshape(4, 3, 4, 7) % 47 - 23) / 32
    with torch.no_grad():
        scores = model(x)
    (root / "model.py").write_bytes(PROGRAM)
    save(root / "request.json", {
        "version": 1, "source": {"kind": "module", "path": "model.py", "entry": "build"},
        "inputs": [{"name": "x", "dtype": "float32", "shape": ["batch", 3, 4, 7]}],
        "dimensions": {"batch": {"min": 1, "max": 8}}, "outputs": ["scores"],
    })
    np.save(root / "x.npy", x.numpy(), allow_pickle=False)
    expected(root, {"scores": scores})
    save_file(state, original / "safetensors" / "state.safetensors")
    torch.save(state, original / "zip" / "pytorch_model.bin")
    torch.save(state, original / "legacy" / "pytorch_model.bin", _use_new_zipfile_serialization=False)
    _write_shards(original / "shards", state)
    variables = _variables(state)
    for name in ("flax", "flax-chunked"):
        _write_flax(original / name / "flax_model.msgpack", variables, name == "flax-chunked")
    _write_keras(original / "keras" / "tf_model.h5", variables)
    gguf_oracle.write(original / "gguf" / "model.gguf", {k: v.numpy() for k, v in state.items()})
    save(root / "identity.json", checkpoint_identity(original, APPROVAL, "9" * 40, state))
    parity = {kind: _check(original / kind, kind, state, x, scores) for kind in FORMATS}
    save(root / "parity.json", parity)
    return parity


if __name__ == "__main__":
    torch.set_num_threads(1)
    print(create(Path(sys.argv[1]).resolve()))
