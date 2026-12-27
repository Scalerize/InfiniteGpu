"""Rebuild an offline synthetic fixture corpus and validate every new capture.

    python -I -B tests/proof_corpus.py path/to/fixtures path/to/fixtures-proof

This test runner accepts only the reviewed Python sources used by these tests.
An unknown script is never approved just because a fixture mentions its hash.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import shutil
import subprocess
import sys
import time
from collections import Counter
from dataclasses import dataclass
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from engine.contract import Limits, is_link, read_request
from engine.weights import inspect_source

# Test-only approvals for the byte-exact sources in fixtures.py, multimodal.py,
# guard_fixtures.py, structured_fixtures.py, local_headers.py, frozen_source.py,
# multiformat_model.py and gguf_model.py. The deployed bridge never reads this.
REVIEWED = frozenset({
    "1b5b2cd5d1f69ca141a446dfb95242cdd8a89dc7eb013668a00735af4f9f020a",
    "203bc9be0376ae03c21f45b5723a86353f1f1c5ed1d6f581b1e7d16bb3784da2",
    "34d9327cfb8ffaf5520045d68cafe207b963dd3e364a15406636c40056e6f707",
    "5b46af209f971f477d75d2f6abf5c96ec7c327308902899949c76d9786c807b9",
    "613c4e2e56c8aac01eb9a6ef66d8b4612670a6754222a2febb5d9ad1b59ef554",
    "7f2ff47be2dc3c8c5a743d243c68b644c2a4dd453da852db88c415d1be604515",
    "8066b96f1c8c094f520f97d017c98dc6a2e532f031117b27d82cff1a7d6b0cd9",
    "8236b7615e46a7ebaded61aba0cb4941b2ebbba73d94d0f0ff328779f7870469",
    "a3c72acf005c6f9d58712da31720d1be74e18015c70d2c52e5a89d9a7d15b2d3",
    "adabb0ae23800708a2b4a4f24090c55d977aa4576cd9a600cafdf2f32558a531",
    "e5c15a324bcbb2fbb728b75bfe9ea0e6d43c7cd4dc5a5ea8269c8dc00876d89a",
    "eac7fe41c5cb5b01f2b397ff649afaecf58d6c2dea9fe05ec02a1faef7d25e22",
})
PHASES = ("inference", "training", "numeric")
REJECTIONS = ("unknown", "ambiguous", "tied")


@dataclass(frozen=True)
class Job:
    path: Path
    request: Path
    trust: str | None
    phase: str
    export: bool
    segments: bool
    frozen: bool
    request_digest: str


def _check_tree(root: Path) -> None:
    total = 0
    for index, item in enumerate(root.rglob("*"), 1):
        if index > 20_000 or is_link(item):
            raise ValueError(f"Oversize corpus or linked entry {item}")
        if item.is_dir():
            continue
        if not item.is_file() or item.stat().st_nlink != 1:
            raise ValueError(f"Expected an ordinary single-link test file {item}")
        total += item.stat().st_size
        if total > 256 * 1024**2:
            raise ValueError("Only the small synthetic corpus is supported")


def _digest(file: Path) -> str:
    return hashlib.sha256(file.read_bytes()).hexdigest()


def discover(source: Path) -> list[Job]:
    _check_tree(source)
    result = []
    for manifest in sorted(source.rglob("manifest.json")):
        folder = manifest.parent.relative_to(source)
        if len(folder.parts) < 2:
            raise ValueError("Expected fixture/result/manifest.json")
        # Exploratory logs are not test cases. The private BERT prototype is
        # derived below from the new public training fixture.
        if "-probe" in folder.parts[0] or folder.parts[0] == "sgd-private-bert":
            continue
        proof = json.loads(manifest.read_bytes())
        key = proof["requestSha256"]
        root = folder.parent
        if folder.as_posix() == "local-headers/out":
            root /= "prepared"
        matches = [root / item for item in ("request.json", "inference.json")
                   if (source / root / item).is_file() and _digest(source / root / item) == key]
        if len(matches) != 1:
            raise ValueError(f"Ambiguous or modified request in {folder}")
        request = matches[0]
        payload = json.loads((source / request).read_bytes())
        kind = payload["source"]["kind"]
        trust = None
        if kind == "module":
            trust = _digest(source / root / "model.py")
            if trust not in REVIEWED or payload["source"]["path"] != "model.py":
                raise ValueError(f"Unreviewed source in {root}")
        original = read_request(source / request, trust, proof["runtime"] == "onnx")
        fingerprint = (_digest(original.source.path) if kind == "onnx"
                       else inspect_source(original.source, Limits()).fingerprint)
        if fingerprint != proof["source"]["sha256"]:
            raise ValueError(f"Different source snapshot in {root}")
        training = payload.get("training") or {}
        phase = "training" if kind == "onnx" or training.get("artifacts") == "sgd" else "inference"
        result.append(Job(folder, request, trust, phase, proof["runtime"] == "onnx",
                          proof["capture"]["method"] == "dynamo", "frozen" in training, key))
    if not result:
        raise ValueError("No complete synthetic captures found")
    return result


def stage(source: Path, destination: Path, jobs: list[Job]) -> None:
    skipped = {source / job.path for job in jobs}
    for job in jobs:
        if job.frozen:
            for name in ("selection.json", "trainable.safetensors"):
                skipped.add(source / job.request.parent / name)

    def ignore(folder, names):
        return {name for name in names if Path(folder) / name in skipped or name == "__pycache__"}

    destination.mkdir()
    for suite in sorted({job.path.parts[0] for job in jobs}):
        shutil.copytree(source / suite, destination / suite, ignore=ignore)


def phase(name: str, source: Path, destination: Path, jobs: list[Job]):
    if name == "numeric":
        from proof_check import evaluate
        return evaluate(destination, jobs)

    from proof_capture import recapture
    reports = recapture(source, destination, [job for job in jobs if job.phase == name])
    if name == "inference":
        from generation_fixtures import rotated_batch
        from registry_fixtures import generate
        for kind in ("causal", "seq2seq"):
            suite = destination / ("generation-" + kind)
            if suite.is_dir() and not (suite / "cases" / "batch5").exists():
                rotated_batch(suite, kind == "seq2seq")
        for rejected in REJECTIONS:
            suite = "registry-" + rejected
            if (source / suite / "reply.json").is_file():
                generate(destination / suite, rejected)
                old = json.loads((source / suite / "reply.json").read_bytes())
                new = json.loads((destination / suite / "reply.json").read_bytes())
                if (old["code"], old["choices"]) != (new["code"], new["choices"]):
                    raise AssertionError(f"Different selection in {suite}")
    elif (source / "sgd-private-bert").is_dir():
        from private_step_fixture import create
        create(destination)
    return reports


def summarize(target: Path, jobs: list[Job], digest: str) -> dict:
    """Reject partial reports or a bridge change between native ABI runs."""
    counts = {}
    for name in PHASES:
        report = json.loads((target / f"verification-{name}.json").read_bytes())
        expected = {j.path.as_posix() for j in jobs if j.phase == name or name == "numeric"}
        if report.keys() != expected:
            raise AssertionError(f"Incomplete {name} campaign")
        if name == "numeric":
            counts["examples"] = sum(len(item["cases"]) for item in report.values())
            counts["maxAbs"] = max(item["maxAbs"] for item in report.values())
        else:
            if any(item["bridge"] != digest for item in report.values()):
                raise AssertionError("Bridge changed during the campaign")
            counts[name] = len(report)
            counts["dynamic"] = counts.get("dynamic", 0) + sum(bool(item["axes"]) for item in report.values())
    return {"bridgeSha256": digest, "captures": len(jobs), **counts}


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("source", type=Path)
    parser.add_argument("destination", type=Path)
    parser.add_argument("--inspect", action="store_true", help="Validate the plan, without ML imports or writes")
    parser.add_argument("--phase", choices=PHASES, help=argparse.SUPPRESS)
    options = parser.parse_args()
    source = options.source.resolve(strict=True)
    target = options.destination.resolve()
    if source.is_relative_to(target) or target.is_relative_to(source):
        parser.error("Use a new, disjoint sibling directory")
    jobs = discover(source)
    if options.phase:
        if not target.is_dir():
            parser.error("Missing prepared copies")
        _check_tree(target)
        results = phase(options.phase, source, target, jobs)
        with (target / f"verification-{options.phase}.json").open("x", encoding="utf-8") as file:
            json.dump(results, file, indent=2, allow_nan=False)
        return
    print(len(jobs), "captures", dict(Counter(job.phase for job in jobs)),
          sum(job.frozen for job in jobs), "two-pass", flush=True)
    if options.inspect:
        return
    stage(source, target, jobs)
    env = os.environ | {
        "HF_HUB_OFFLINE": "1", "HF_HUB_DISABLE_TELEMETRY": "1", "HF_HUB_DISABLE_IMPLICIT_TOKEN": "1",
        "TRANSFORMERS_OFFLINE": "1", "DIFFUSERS_OFFLINE": "1", "HF_HUB_DISABLE_PROGRESS_BARS": "1",
        "CUDA_VISIBLE_DEVICES": "", "OMP_NUM_THREADS": "1", "MKL_NUM_THREADS": "1", "OPENBLAS_NUM_THREADS": "1",
        "TOKENIZERS_PARALLELISM": "false", "TORCH_DEVICE_BACKEND_AUTOLOAD": "0",
    }
    # The two ORT native ABIs must never share a process. A third fresh
    # inference process checks the combined results against the stored oracle.
    from worker import bridge_digest
    started = time.monotonic()
    failed = []
    for step in PHASES:
        if failed and step == "numeric":
            raise RuntimeError(f"Incomplete capture phases: {failed}")
        command = [sys.executable, "-I", "-B", str(Path(__file__).resolve()),
                   str(source), str(target), "--phase", step]
        result = subprocess.run(command, env=env, check=False, timeout=1800)
        if result.returncode:
            failed.append(step)
    if failed:
        raise RuntimeError(f"Incomplete comparison phases: {failed}")
    report = summarize(target, jobs, bridge_digest())
    report["seconds"] = round(time.monotonic() - started, 1)
    with (target / "verified.json").open("x", encoding="utf-8") as file:
        json.dump(report, file, indent=2, allow_nan=False)
    print("Validated", report)


if __name__ == "__main__":
    main()
