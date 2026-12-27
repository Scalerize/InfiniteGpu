"""Replay a synthetic processor fixture in either isolated, offline host."""

from __future__ import annotations

import argparse
import json
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(HERE))

from bridge import validate
from engine.contract import (
    BridgeError, Limits, MAX_METADATA, MAX_REPORT, MediaProcessor, decode, local, read_limited, read_request,
)
from engine.processing import verified_reply
from engine.weights import inspect_source


def stage(root: Path, work: Path):
    request = read_request(local(root, "request.json"), None, True)
    source = request.source
    if (source.kind != "transformers" or source.path != root / "snapshot" or not source.external
            or source.adapters or not source.processor):
        raise ValueError("Expected a data-only Transformers processor fixture.")
    inspect_source(source, Limits())
    shutil.copyfile(root / "request.json", work / "request.json")
    snapshot = work / "snapshot"
    snapshot.mkdir()
    shutil.copyfile(local(source.path, "config.json"), snapshot / "config.json")
    if (source.path / "generation_config.json").exists():
        shutil.copyfile(local(source.path, "generation_config.json"), snapshot / "generation_config.json")
    for item in source.external:
        file = local(source.path, item.file)
        if file.parent != source.path or file.stat().st_size >= item.size:
            raise ValueError("Only aliased headers may be staged.")
        shutil.copyfile(file, snapshot / file.name)
    processor = source.processor
    (work / "processor").mkdir()
    for file in processor.path.iterdir():
        shutil.copyfile(local(processor.path, file.name), work / "processor" / file.name)
    if isinstance(processor, MediaProcessor):
        shutil.copyfile(processor.file, work / processor.file.name)
    return request


def check(root: Path, host: str) -> None:
    expected = decode(read_limited(local(root, "reply.json"), MAX_REPORT))
    reference = decode(read_limited(local(root, "out/manifest.json"), MAX_METADATA))
    with tempfile.TemporaryDirectory() as temp:
        work = Path(temp).resolve()
        request = stage(root, work)
        args = [sys.executable, "-I", "-B", str(HERE / f"{host}.py")]
        if host == "bridge":
            args.extend(["export", "request.json", "out"])
        result = subprocess.run(args, cwd=work, capture_output=True, timeout=240, check=False)
        if len(result.stdout) > MAX_REPORT or len(result.stdout.splitlines()) != 1:
            raise ValueError("Unexpected report size or number of lines.")
        report = decode(result.stdout)
        if result.returncode or report.get("ok") is not True:
            raise BridgeError(report.get("code", "invalid_result"))
        if report != expected:
            raise ValueError("The launch report differs from the private fixture reference.")
        manifest = validate(work / "out", True, Limits(), processor=report["processor"])
        verified_reply(request, manifest, report["processor"])
        if (reference["inputs"] != manifest["inputs"] or reference["outputs"] != manifest["outputs"]
                or reference["source"]["sha256"] != manifest["source"]["sha256"]
                or reference["capture"].get("generation") != manifest["capture"].get("generation")
                or reference["source"]["task"] != manifest["source"]["task"]
                or request.fingerprint != manifest["requestSha256"]):
            raise ValueError("The graph signature or source identity differs from the reference.")
        print(json.dumps({"host": host, "className": report["processor"]["className"],
                          "stdoutBytes": len(result.stdout), "stderrBytes": len(result.stderr)}))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("fixture", type=Path)
    parser.add_argument("host", choices=("desktop", "bridge"))
    args = parser.parse_args()
    check(args.fixture.resolve(), args.host)
