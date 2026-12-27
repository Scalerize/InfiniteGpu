"""Independent ORT replay of a complete synthetic capture corpus."""

from __future__ import annotations

import hashlib
import json
import shutil
import tempfile
from pathlib import Path

import numpy as np

from interop import compare, error, session


def _json(path: Path):
    return json.loads(path.read_bytes())


def _oracle(root: Path, job, proof: dict) -> Path:
    base = root / job.path.parent
    if job.path.parent.parent.name == "exports":
        return root / job.path.parts[0]
    if job.path.as_posix() == "local-headers/prepared/out":
        return base.parent
    shared = {"desktop-sgd-transformers": "sgd-transformers-v3", "desktop-task-transformers": "transformers"}
    if base.name in shared:
        source = root / shared[base.name]
        assert proof["source"]["sha256"] == _json(source / "out" / "manifest.json")["source"]["sha256"]
        return source
    return base


def _canonical(folder: Path, header: bytes) -> bytes:
    """Supply the same dense FP32 tensors as the .NET storage test.

    The native suite separately proves decoding from each storage format.
    Here the independent SafeTensors oracle verifies the logical compute graph.
    """
    from safetensors.numpy import load_file

    arrays = load_file(folder / "reference" / "safetensors" / "state.safetensors")
    expected = _json(folder / "identity.json")["tensors"]
    records = json.loads(header[8:])
    records.pop("__metadata__", None)
    body = bytearray()
    for name, metadata in sorted(records.items(), key=lambda item: item[1]["data_offsets"][0]):
        values = arrays[name]
        data = values.tobytes(order="C")
        assert values.dtype == np.float32 and metadata["dtype"] == "F32"
        assert metadata["shape"] == list(values.shape) == expected[name]["shape"]
        assert hashlib.sha256(data).hexdigest() == expected[name]["sha256"]
        assert metadata["data_offsets"] == [len(body), len(body) + len(data)]
        body.extend(data)
    return header + body


def _attach(graph: Path, request: Path, oracle: Path, result: Path, alias: str) -> None:
    assert alias == Path(alias).name and alias not in (".", "..") and alias.endswith(".safetensors")
    destination = result / alias
    materialized = graph / alias
    if materialized.is_file():
        shutil.copyfile(materialized, destination)
        return
    headers = [file for file in request.parent.rglob(alias) if not file.is_relative_to(graph)]
    assert len(headers) == 1, (alias, headers)
    header = headers[0].read_bytes()
    assert len(header) == 8 + int.from_bytes(header[:8], "little")
    if graph.parent.parent.name == "exports":
        body = _canonical(oracle, header)
    else:
        matches = set()
        for folder in ("reference", "reference-adapter"):
            for file in (oracle / folder).rglob("*.safetensors"):
                data = file.read_bytes()
                if len(data) > len(header) and data.startswith(header):
                    matches.add(data)
        assert len(matches) == 1, (alias, len(matches))
        body, = matches
    destination.write_bytes(body)


def _values(ports, folder):
    return {entry["name"]: np.load(folder / f"{entry['name']}.npy", allow_pickle=False)
            for entry in ports if not entry.get("default")}


def _case(root: Path, job):
    graph = root / job.path
    proof = _json(graph / "manifest.json")
    oracle = _oracle(root, job, proof)
    if not job.export:
        errors = {}
        truth = _values(proof["outputs"], oracle / "expected")
        for entry in proof["outputs"]:
            key = entry["name"]
            value = np.load(graph / entry["file"], allow_pickle=False)
            errors[key] = error(key, value, truth[key])
        return {"root": errors}

    with tempfile.TemporaryDirectory() as working:
        folder = Path(working)
        for name in ("model.onnx", "manifest.json"):
            shutil.copyfile(graph / name, folder / name)
        for alias in {entry["file"] for entry in proof.get("externalWeights", [])}:
            _attach(graph, root / job.request, oracle, folder, alias)
        engine, _ = session(folder)
        errors = {}
        for data in [oracle, *sorted((oracle / "cases").glob("*"))]:
            if not data.is_dir():
                continue
            inputs = _values(proof["inputs"], data)
            outputs = _values(proof["outputs"], data / "expected")
            key = "root" if data == oracle else data.name
            errors[key] = compare(engine, inputs, outputs, atol=1e-5, rtol=2e-5)
        del engine
        return errors


def evaluate(root: Path, jobs: list):
    errors, reports = [], {}
    for job in jobs:
        path = job.path.as_posix()
        try:
            cases = _case(root, job)
            maximum = max(max(row.values()) for row in cases.values())
            reports[path] = {"cases": cases, "maxAbs": maximum}
            print("NUMERIC", path, len(cases), "maxAbs", maximum, flush=True)
        except Exception as error:
            import traceback
            errors.append(path)
            print("DISAGREE", path, type(error).__name__, flush=True)
            traceback.print_exc(limit=10)
    if errors:
        raise AssertionError(f"Unverified reference values {errors}")
    return reports
