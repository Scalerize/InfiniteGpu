"""Replay the source bytes and capture requests staged by proof_corpus.py."""

from __future__ import annotations

import gc
import json
import shutil
import time
from pathlib import Path

from bridge import validate
from engine.contract import Limits, read_request
from worker import bridge_digest, run


def _check_domain(proof: dict) -> int:
    capture = proof["capture"]
    if not capture["method"].startswith("torch.export"):
        return 0
    target = capture.get("objective", {}).get("target")
    axes = [{"input": port["name"], "axis": index, "symbol": symbol, **proof["dimensions"][symbol]}
            for port in proof["inputs"] if port["role"] == "input" and port["name"] != target
            for index, symbol in enumerate(port["shape"]) if type(symbol) is str]
    witness = capture.get("guards")
    if axes:
        if (not witness or witness["version"] != 1 or witness["axes"] != axes
                or witness.get("relations") != proof.get("relations")
                or not 0 <= witness["checkedAssertions"] <= 100_000):
            raise AssertionError("Missing or incomplete dynamic input evidence")
        if "singleton" in witness and proof["graph"]["operators"].get("If") != 1:
            raise AssertionError("Missing shape dispatch graph")
    elif witness:
        raise AssertionError("Unexpected dynamic input evidence")
    return len(axes)


def _port_names(ports: list) -> list:
    return [(v["name"], v["dtype"], v["role"], v.get("parameter")) for v in ports]


def _covers_inputs(old: dict, new: dict) -> None:
    """A fixed example may become symbolic. A valid old shape may not disappear."""
    sharing = {}
    for left, right in zip(old["inputs"], new["inputs"], strict=True):
        if len(left["shape"]) != len(right["shape"]):
            raise AssertionError(f"Different input rank for {left['name']}")
        for original, axis in zip(left["shape"], right["shape"], strict=True):
            if isinstance(axis, int):
                if axis != original:
                    raise AssertionError(f"Unexpected specialization of {left['name']}")
                continue
            # A pure ONNX import may have an unbounded dim_param with no
            # Python dimension record. Keep it identical in that case.
            if axis == original and axis not in old["dimensions"] and axis not in new["dimensions"]:
                continue
            previous = ({"min": original, "max": original} if isinstance(original, int)
                        else old["dimensions"][original])
            current = new["dimensions"][axis]
            if current["min"] > previous["min"] or current["max"] < previous["max"]:
                raise AssertionError(f"Narrower range for {left['name']}")
            if sharing.setdefault(axis, original) != original:
                raise AssertionError(f"New input equality on {axis}")
    if old.get("relations") != new.get("relations"):
        raise AssertionError("Changed affine input constraints")


def _verify_identity(old: dict, new: dict, digest: str) -> None:
    if new["requestSha256"] != old["requestSha256"] or new["bridgeSha256"] != digest:
        raise AssertionError("Capture provenance mismatch")
    for field in ("kind", "sha256", "className"):
        if old["source"].get(field) != new["source"].get(field):
            raise AssertionError(f"Different source {field}")
    for field in ("inputs", "outputs"):
        if _port_names(old[field]) != _port_names(new[field]):
            raise AssertionError(f"Different ordered {field}")
    _covers_inputs(old, new)
    if ("trainingArtifacts" in old) != ("trainingArtifacts" in new):
        raise AssertionError("Changed training capability")


def _frozen(source: Path, destination: Path, job) -> dict:
    from frozen_fixtures import select, _pass
    from frozen_source import approval

    root = destination / job.request.parent
    if approval(root) != job.trust:
        raise AssertionError("Changed code approval")
    select(root)
    for name in ("selection.json", "trainable.safetensors"):
        if (root / name).read_bytes() != (source / job.request.parent / name).read_bytes():
            raise AssertionError(f"Changed frozen receipt or parameter values in {name}")
    return _pass(root)


def _run(source: Path, destination: Path, job) -> dict:
    root = destination / job.request.parent
    out = destination / job.path
    request = read_request(destination / job.request, job.trust, job.export)
    if request.fingerprint != job.request_digest:
        raise AssertionError("Modified request")
    if job.frozen:
        response = _frozen(source, destination, job)
        proof = json.loads((out / "manifest.json").read_bytes())
    else:
        from desktop import Launch, _response
        out.mkdir()
        extra = run(request, job.export, job.segments, Limits(), out)
        artifacts = bool(request.training and request.training.artifacts == "sgd")
        proof = validate(out, job.export, Limits(), artifacts=artifacts, processor=extra.get("processor"))
        response = _response(proof, request, Launch(trust=job.trust)) | extra if job.export else None
    if response and (root / "reply.json").is_file():
        before = json.loads((root / "reply.json").read_bytes())
        if before != response:
            raise AssertionError("Changed processor payload or selection")
    # Keep the original materialization convention. Some CPU tests use
    # external files next to the graph, others bind by name in a private copy.
    aliases = {item["file"] for item in proof.get("externalWeights", [])}
    for path in (source / job.path).glob("*.safetensors"):
        if path.name not in aliases:
            raise AssertionError("Unknown materialized weight file")
        shutil.copyfile(path, out / path.name)
    return proof


def recapture(source: Path, destination: Path, jobs: list) -> dict:
    if jobs and jobs[0].phase == "training":
        from engine.training_runtime import training_runtime
        training_runtime()
    import torch

    torch.set_num_threads(1)
    digest = bridge_digest()
    errors, reports = [], {}
    for job in jobs:
        path = job.path.as_posix()
        before = json.loads((source / job.path / "manifest.json").read_bytes())
        start = time.monotonic()
        try:
            proof = _run(source, destination, job)
            _verify_identity(before, proof, digest)
            axes = _check_domain(proof)
            elapsed = round(time.monotonic() - start, 3)
            reports[path] = {"seconds": elapsed, "axes": axes,
                             "graph": proof.get("graph", {}).get("sha256"), "bridge": digest}
            print("CAPTURE", path, "axes", axes, "seconds", elapsed, flush=True)
        except Exception as error:
            import traceback
            errors.append(path)
            print("REFUSED", path, type(error).__name__, flush=True)
            traceback.print_exc(limit=12)
        finally:
            torch._dynamo.reset()
            gc.collect()
    if errors:
        raise AssertionError(f"Unverified captures {errors}")
    return reports
