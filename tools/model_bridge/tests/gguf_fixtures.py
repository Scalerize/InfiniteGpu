"""Build a tiny Q4_0 checkpoint and its exact, dequantized PyTorch counterpart.

The test host independently reconstructs the native logical headers. It never
passes full GGUF or SafeTensors payloads to the Python export worker.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import sys
from pathlib import Path

import numpy as np
from safetensors.torch import load_file, save_file
import torch

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE.parent), str(HERE)]

import gguf_model
import gguf_oracle
import multiformat_model
from fixture_headers import compact_header
from fixtures import checkpoint_identity, expected, save
from portable_layout import Program
from portable_storage import staged_snapshot

REVISION = "c" * 40
ALIAS = "state-00000.safetensors"


def _identity(root: Path, program: Program, revision: str) -> dict:
    item = json.loads((root / "identity.json").read_bytes())
    if (item["trust"] != program.approval or item["revision"] != revision
            or (root / "model.py").read_bytes() != program.code):
        raise ValueError("Unexpected local fixture or revision")
    return item


def _stage(root: Path, kind: str, program: Program, revision: str):
    identity = _identity(root, program, revision)
    reference = root / "reference" / kind
    if kind == "gguf":
        archive = gguf_oracle.read(reference / "model.gguf", quantized=program is Program.PROJECTION)
        header, total = compact_header((k, v.shape) for k, v in archive.arrays.items())
        # Keep packed offsets separate from the exporter-facing dense spans.
        save(root / "gguf-layout.json", archive.physical)
    elif kind == "safetensors":
        path = reference / "state.safetensors"
        total = path.stat().st_size
        with path.open("rb") as stream:
            prefix = stream.read(8)
            header = prefix + stream.read(int.from_bytes(prefix, "little"))
    else:
        raise ValueError(kind)
    request = json.loads((root / "request.json").read_bytes())
    request["source"].update(revision=revision, externalWeights=[{"file": ALIAS, "bytes": total}])
    folder = root / "exports" / kind
    folder.mkdir(parents=True, exist_ok=True)
    # The .NET staging pass can run before or after this script. An existing
    # source, request or header must match byte for byte.
    files = {"model.py": program.code, "request.json": json.dumps(request, separators=(",", ":")).encode(),
             ALIAS: header}
    for name, value in files.items():
        path = folder / name
        if not path.exists():
            with path.open("xb") as stream:
                stream.write(value)
        elif path.read_bytes() != value:
            raise ValueError(f"{kind} staging mismatch for {name}")
    snapshot = staged_snapshot(folder, revision, program=program)
    assert snapshot.external.keys() == identity["tensors"].keys()
    for name, binding in snapshot.external.items():
        declared = identity["tensors"][name]
        assert list(binding.shape) == declared["shape"] and binding.dtype == declared["dtype"]
    return snapshot


def extend_spatial(root: Path):
    """Add the eighth representation without regenerating the other seven."""
    revision = "9" * 40
    original = root / "reference"
    identity = _identity(root, Program.SPATIAL, revision)
    state = load_file(original / "safetensors" / "state.safetensors")
    if identity != checkpoint_identity(original, Program.SPATIAL.approval, revision, state):
        raise ValueError("The baseline fixture changed")
    path = original / "gguf" / "model.gguf"
    if not path.exists():
        path.parent.mkdir()
        gguf_oracle.write(path, {key: value.numpy() for key, value in state.items()})
    reconstructed = gguf_oracle.read(path).arrays
    assert reconstructed.keys() == state.keys()
    for key, value in reconstructed.items():
        np.testing.assert_array_equal(value, state[key].numpy())
    model = multiformat_model.build().eval()
    model.load_state_dict({k: torch.from_numpy(v) for k, v in reconstructed.items()}, strict=True)
    with torch.no_grad():
        actual = model(torch.from_numpy(np.load(root / "x.npy", allow_pickle=False))).numpy()
    expected_scores = np.load(root / "expected" / "scores.npy", allow_pickle=False)
    np.testing.assert_allclose(actual, expected_scores, atol=1e-6, rtol=1e-6)
    identity["files"]["gguf/model.gguf"] = hashlib.sha256(path.read_bytes()).hexdigest()
    save(root / "identity.json", identity)
    parity = json.loads((root / "parity.json").read_bytes())
    parity["gguf"] = float(np.max(np.abs(actual - expected_scores)))
    save(root / "parity.json", parity)
    return _stage(root, "gguf", Program.SPATIAL, revision)


def create(root: Path):
    root.mkdir()
    original = root / "reference"
    for kind in ("gguf", "safetensors"):
        (original / kind).mkdir(parents=True)
    # Exercise multiple blocks per row, opposite signs of scale and an empty
    # block. The quantized calculation is deliberately different from a
    # forward pass on the values that preceded compression.
    rng = np.random.default_rng(413)
    model = gguf_model.build().eval()
    source = {}
    for key, tensor in model.state_dict().items():
        array = rng.integers(-1000, 1001, tuple(tensor.shape)).astype("<f4") / np.float32(16384)
        if array.ndim == 2:
            array[0, :32] = 0.
            array[1, 0] = -.125
            array[2, 0] = .125
        source[key] = array
    file = original / "gguf" / "model.gguf"
    gguf_oracle.write(file, source, quantized=True)
    decoded = gguf_oracle.read(file, quantized=True).arrays
    assert decoded.keys() == source.keys()
    for key, array in source.items():
        assert np.array_equal(decoded[key], array) == (array.ndim == 1)
    state = {key: torch.from_numpy(value) for key, value in decoded.items()}
    save_file(state, original / "safetensors" / "state.safetensors", metadata={"format": "pt"})
    reloaded = load_file(original / "safetensors" / "state.safetensors")
    torch.testing.assert_close(reloaded, state, rtol=0, atol=0)
    model.load_state_dict(reloaded, strict=True)
    x = rng.integers(-512, 513, size=(4, 256)).astype("<f4") / np.float32(512)
    with torch.no_grad():
        scores = model(torch.from_numpy(x))
    hidden = np.tanh(x @ decoded["dense.weight"].T + decoded["dense.bias"])
    independent = hidden @ decoded["output.weight"].T + decoded["output.bias"]
    np.testing.assert_allclose(scores.numpy(), independent, atol=1e-6, rtol=1e-6)
    (root / "model.py").write_bytes(Program.PROJECTION.code)
    save(root / "request.json", {
        "version": 1, "source": {"kind": "module", "path": "model.py", "entry": "build"},
        "inputs": [{"name": "x", "dtype": "float32", "shape": ["batch", 256]}],
        "dimensions": {"batch": {"min": 1, "max": 8}}, "outputs": ["scores"],
    })
    np.save(root / "x.npy", x, allow_pickle=False)
    expected(root, {"scores": scores})
    save(root / "identity.json", checkpoint_identity(original, Program.PROJECTION.approval, REVISION, state))
    for kind in ("gguf", "safetensors"):
        _stage(root, kind, Program.PROJECTION, REVISION)
    return float(np.max(np.abs(scores.numpy() - independent)))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("workspace", type=Path)
    parser.add_argument("--extend-spatial", action="store_true", help="Add GGUF to an existing multiformat fixture")
    args = parser.parse_args()
    torch.set_num_threads(1)
    folder = args.workspace.resolve()
    folder.mkdir(parents=True, exist_ok=True)
    if args.extend_spatial:
        print("spatial header", extend_spatial(folder / "multiformat").header_bytes)
    print("q4_0 max error", create(folder / "gguf-q4-0"))
