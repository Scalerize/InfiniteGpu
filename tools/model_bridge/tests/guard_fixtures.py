"""Tiny user-approved programs exercising branch and shape evidence."""

from __future__ import annotations

import hashlib
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import numpy as np
import torch
from safetensors.torch import save_file

from fixtures import expected, save
from interop import compare, session
from test_interop import capture

MODEL = """import torch

class Readout(torch.nn.Module):
    def __init__(self):
        super().__init__()
        self.projection = torch.nn.Linear(2, 2)

    def forward(self, x):
        y = self.projection(x)
{body}

def build():
    return Readout()
"""

CONDITIONAL = """        if x.shape[0] == 1:
            return y + 11, x - 5
        return y - 21, x + 7"""
REPEAT = """        return torch.repeat_interleave(y, 2).reshape(x.shape[0], 4)"""

SIMPLE = """import torch

class Model(torch.nn.Module):
    def forward(self, x):
{body}

def build():
    return Model()
"""


def example(root: Path, code: str, *, columns=2, outputs=None, weights=None, file=None) -> None:
    root.mkdir(exist_ok=True)
    (root / "model.py").write_bytes(code.encode())
    source = {"kind": "module", "path": "model.py"}
    if weights:
        source["weights"] = "state.safetensors"
        save_file(weights, root / source["weights"])
    dims = {"rows": {"min": 1, "example": 3, "max": 8}}
    if isinstance(columns, str):
        dims[columns] = {"min": 1, "example": 5, "max": 9}
    save(root / "request.json", {
        "version": 1, "source": source, "outputs": outputs or ["scores"],
        "inputs": [{"name": "x", "shape": ["rows", columns], "dtype": "float32",
                    **({"file": file} if file else {})}],
        "dimensions": dims,
    })


def generate(root: Path, *, decomposition=False):
    root.mkdir()
    generator = torch.Generator().manual_seed(778)
    weight = torch.randn(2, 2, generator=generator)
    bias = torch.randn(2, generator=generator)
    model = MODEL.format(body=REPEAT if decomposition else CONDITIONAL)
    example(root, model, outputs=["scores"] if decomposition else ["scores", "tail"], file="x.npy",
            weights={"projection.weight": weight, "projection.bias": bias})
    cases = []
    for index, rows in enumerate((3, 1, 2, 8)):
        folder = root if index == 0 else root / "cases" / f"{index:02d}"
        folder.mkdir(parents=True, exist_ok=True)
        x = torch.randn(rows, 2, generator=generator)
        y = x @ weight.T + bias
        if decomposition:
            outputs = {"scores": y[:, [0, 0, 1, 1]]}
        else:
            outputs = {"scores": y + (11 if rows == 1 else -21), "tail": x + (-5 if rows == 1 else 7)}
        np.save(folder / "x.npy", x.numpy(), allow_pickle=False)
        expected(folder, outputs)
        cases.append(({"x": x.numpy()}, outputs))
    files = {path.name: hashlib.sha256(path.read_bytes()).hexdigest()
             for path in sorted(root.iterdir()) if path.is_file()}
    save(root / "identity.json", {"trust": files["model.py"], "files": files})
    proof = capture(root, "out")
    assert proof["source"]["sha256"] == files["model.py"]
    witness = proof["capture"]["guards"]
    assert witness["version"] == 1
    assert witness["axes"] == [{"input": "x", "axis": 0, "symbol": "rows", "min": 1, "max": 8}]
    if decomposition:
        retry = proof["capture"]["decomposition"]
        assert retry["version"] == 1 and retry["method"] == "torch-export"
        assert retry["operators"] == ["aten.repeat_interleave.self_int"]
        assert retry["sourceNodes"] == len(proof["capture"]["nodes"])
        assert 0 < retry["loweredNodes"] <= retry["sourceNodes"] * 8 + 64
        assert "singleton" not in witness
    else:
        assert proof["graph"]["operators"].get("If") == 1
        assert witness["checkedAssertions"] > 0
        assert witness["singleton"] == {"input": "x", "axis": 0, "symbol": "rows",
                                        "nodes": witness["singleton"]["nodes"]}
        assert 0 < witness["singleton"]["nodes"] <= 12000
        assert "decomposition" not in proof["capture"]
    engine, _ = session(root / "out")
    return [compare(engine, data, truth) for data, truth in cases]


def build(root: Path, name: str):
    destination = root / name
    if name == "guards-affine":
        from structured_fixtures import local_fixture
        destination.mkdir()
        reports = local_fixture(destination, "affine")
    elif name in ("guards-singleton", "guards-decomposition"):
        reports = generate(destination, decomposition=name == "guards-decomposition")
    else:
        raise ValueError(name)
    save(destination / "parity.json", reports)
    return reports


if __name__ == "__main__":
    target = Path(sys.argv[1]).resolve(strict=True)
    for selected in sys.argv[2:] or ("guards-affine", "guards-singleton", "guards-decomposition"):
        result = build(target, selected)
        print(selected, len(result), max(max(row.get("errors", row).values()) for row in result))
