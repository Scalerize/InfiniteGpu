"""Reviewed local architecture with two synthetic, independently pinned shards."""

from __future__ import annotations

import hashlib
import json
import shutil
import subprocess
import sys
from pathlib import Path

import numpy as np
from safetensors.numpy import save_file

DESKTOP = Path(__file__).resolve().parents[1] / "desktop.py"
REVISION = "9" * 40
CODE = """from torch import nn

class LocalProjection(nn.Module):
    def __init__(self):
        super().__init__()
        self.projection = nn.Linear(3, 2)

    def forward(self, x):
        return self.projection(x).tanh()

def build():
    return LocalProjection()
""".replace("\n", "\r\n").encode("utf-8-sig")
# Approval is calculated only for the test-owned bytes, never a disk input.
APPROVAL = hashlib.sha256(CODE).hexdigest()


def _save(file: Path, data: dict):
    file.write_bytes(json.dumps(data, separators=(",", ":")).encode())


def create(root: Path):
    root.mkdir()
    original = root / "reference"
    prepared = root / "prepared"
    original.mkdir()
    prepared.mkdir()
    request = {
        "version": 1, "source": {"kind": "module", "path": "model.py", "entry": "build"},
        "inputs": [{"name": "x", "dtype": "float32", "shape": ["batch", 3]}],
        "dimensions": {"batch": {"min": 1, "max": 8}}, "outputs": ["scores"],
    }
    (root / "model.py").write_bytes(CODE)
    (prepared / "model.py").write_bytes(CODE)
    _save(root / "request.json", request)
    x = np.array([[.25, 1., -1.], [-1., .5, 2.], [1., 0., 0.], [0., .5, -2.]], dtype=np.float32)
    w = np.array([[1., -2., .5], [-.3, .7, .1]], dtype=x.dtype)
    b = np.array([-.125, .375], dtype=x.dtype)
    weights = {"projection.weight": w, "projection.bias": b}
    headers = []
    mapping = {}
    identity = [["module", len(CODE), APPROVAL]]
    for i, (name, value) in enumerate(weights.items()):
        alias = f"state-{i:05d}.safetensors"
        file = f"model-{i + 1:05d}-of-{len(weights):05d}.safetensors"
        mapping[name] = file
        save_file({name: value}, original / file, metadata={"format": "pt"})
        data = (original / file).read_bytes()
        header = data[:8 + int.from_bytes(data[:8], "little")]
        (prepared / alias).write_bytes(header)
        identity.append([alias, len(data), hashlib.sha256(header).hexdigest()])
        headers.append({"file": alias, "bytes": len(data)})
    _save(original / "model.safetensors.index.json", {
        "metadata": {"total_size": w.nbytes + b.nbytes}, "weight_map": mapping,
    })
    request["source"].update(revision=REVISION, externalWeights=headers)
    _save(prepared / "request.json", request)
    digest = hashlib.sha256(json.dumps(identity, separators=(",", ":")).encode()).hexdigest()
    _save(root / "identity.json", {"trust": APPROVAL, "source": digest, "revision": REVISION, "entries": identity})
    scores = np.tanh(x @ w.T + b)
    (root / "expected").mkdir()
    np.save(root / "x.npy", x, allow_pickle=False)
    np.save(root / "expected" / "scores.npy", scores, allow_pickle=False)
    _save(root / "expected.json", {
        "scores": {"shape": list(scores.shape), "dtype": scores.dtype.name, "values": scores.tolist()},
    })
    return request, digest


def invoke(root: Path, mode="export", approval=APPROVAL) -> subprocess.CompletedProcess:
    command = [sys.executable, "-I", "-B", str(DESKTOP)]
    if approval:
        command += [mode, "--trust-code-sha256", approval]
        if mode == "run":
            command.append("--allow-dynamic")
    return subprocess.run(command, cwd=root / "prepared", timeout=240, capture_output=True)


def capture(root: Path):
    result = invoke(root)
    if result.returncode or not json.loads(result.stdout)["ok"]:
        raise RuntimeError(result.stdout)
    shutil.copytree(root / "prepared" / "out", root / "out")
    return json.loads((root / "out" / "manifest.json").read_bytes())


if __name__ == "__main__":
    root = Path(sys.argv[1]).resolve()
    _, digest = create(root)
    proof = capture(root)
    if proof["source"]["sha256"] != digest:
        raise ValueError("Invalid source identity.")
    print(json.dumps({"approval": APPROVAL, "source": digest, "revision": REVISION}))
