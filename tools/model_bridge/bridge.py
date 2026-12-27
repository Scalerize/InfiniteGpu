"""Launch a versioned, local-only model capture or dynamic execution."""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import sys
import tempfile
from dataclasses import asdict
from pathlib import Path

HERE = Path(__file__).resolve().parent
if __name__ == "__main__":
    sys.path.insert(0, str(HERE))

from engine import VERSION
from engine.contract import (
    BridgeError, Limits, MAX_METADATA, MAX_REPORT, MIB, TaskSelectionRequired, decode, hashed, is_link, read_limited,
    read_request, require,
)
from engine.isolation import supervise
from engine.processing import descriptors, verified_reply


class Arguments(argparse.ArgumentParser):
    def error(self, message):
        raise BridgeError("invalid_request")


def parse(argv: list[str]) -> argparse.Namespace:
    parser = Arguments(description=__doc__, allow_abbrev=False)
    parser.add_argument("operation", choices=("export", "run", "decode"))
    parser.add_argument("request", type=Path)
    parser.add_argument("out", type=Path, nargs="?", help="A new, nonexistent output directory except for decode")
    parser.add_argument("--trust-code-sha256", help="Approve exactly one reviewed local Python source")
    parser.add_argument("--allow-dynamic", action="store_true", help="Allow this local run to execute dynamically")
    parser.add_argument("--capture-segments", action="store_true", help="Record the observed Dynamo graphs during a run")
    parser.add_argument("--timeout", type=int, default=Limits.timeout, help="Wall-clock seconds")
    for option in ("memory_mib", "input_mib", "state_mib", "output_mib"):
        parser.add_argument("--" + option.replace("_", "-"), type=int, default=getattr(Limits, option))
    return parser.parse_args(argv)


def validate(result: Path, exporting: bool, limits: Limits, artifacts: bool = False,
             processor: dict | None = None) -> dict:
    require(result.is_dir() and not is_link(result), "invalid_result")
    contents = list(result.iterdir())
    require(all(p.is_file() and not is_link(p) and p.stat().st_nlink == 1 for p in contents), "invalid_result")
    require(sum(p.stat().st_size for p in contents) <= limits.output_mib * MIB, "limit_exceeded")
    manifest = decode(read_limited(result / "manifest.json", MAX_METADATA), "invalid_result")
    require(manifest.get("version") == VERSION and manifest.get("runtime") == ("onnx" if exporting else "python"),
            "invalid_result")
    expected = {"manifest.json"}
    entries = ([("model.onnx", manifest["graph"])] if exporting else
               [(f"output{index:03d}.npy", entry) for index, entry in enumerate(manifest["outputs"])])
    entries.extend(descriptors(manifest, processor))
    require(("trainingArtifacts" in manifest) == artifacts, "invalid_result")
    if artifacts:
        group = manifest["trainingArtifacts"]
        require(exporting and group["kind"] == "sgd" and manifest["mode"] == "gradients", "invalid_result")
        entries.extend([(name, group[key]) for name, key in (
            ("training.onnx", "training"), ("optimizer.onnx", "optimizer"), ("initial.ckpt", "checkpoint"))])
        pair = bytes.fromhex(group["training"]["sha256"]) + bytes.fromhex(group["optimizer"]["sha256"])
        require(hashlib.sha256(pair).hexdigest() == group["graphSha256"], "invalid_result")
    for name, entry in entries:
        file = result / name
        require(entry.get("file") == name and file.is_file() and entry.get("bytes") == file.stat().st_size
                and entry.get("sha256") == hashed(file), "invalid_result")
        expected.add(name)
    require(expected == {p.name for p in contents}, "invalid_result")
    return manifest


def _worker(scratch: Path, instruction: dict, limits: Limits, request=None):
    scratch.mkdir()
    payload = json.dumps(instruction | {"limits": asdict(limits)}).encode("utf-8")
    status = supervise(HERE / "worker.py", scratch, payload, limits)
    outcome = scratch / "outcome.json"
    if not outcome.is_file() or is_link(outcome) or outcome.stat().st_nlink != 1:
        raise BridgeError("limit_exceeded" if status else "invalid_result")
    report = decode(read_limited(outcome, MAX_REPORT), "invalid_result")
    if report.get("ok") is not True:
        from engine.diagnostics import Diagnostic, installed
        if request and installed(request.source):
            if request.source.kind == "transformers" and report.get("code") == "task_selection_required":
                raise TaskSelectionRequired(report.get("choices"))
            if "diagnostic" in report:
                count = len(request.training.parameters or ()) if request.training else 0
                raise Diagnostic(report.get("code"), report["diagnostic"], count)
        raise BridgeError(report.get("code", "invalid_result"))
    require(status == 0, "invalid_result")
    return report


def invoke(args: argparse.Namespace) -> dict:
    exporting = args.operation == "export"
    limits = Limits(args.timeout, args.memory_mib, args.input_mib, args.output_mib, args.state_mib)
    limits.validate()
    require(args.request.is_file() and not is_link(args.request), "invalid_path")
    file = args.request.resolve()
    if args.operation == "decode":
        from engine.decoding import decoder_request
        require(args.out is None and not args.allow_dynamic and not args.capture_segments
                and args.trust_code_sha256 is None, "invalid_request")
        decoder = decoder_request(file)
        with tempfile.TemporaryDirectory(prefix=".bridge-") as temp:
            report = _worker(Path(temp).resolve() / "scratch", {
                "request": str(file), "fingerprint": decoder.fingerprint, "decode": True,
            }, limits)
        require(report.keys() == {"ok", "text"} and type(report["text"]) is str, "invalid_result")
        return report
    require(exporting or args.allow_dynamic, "dynamic_denied")
    require(args.out is not None and not (exporting and args.capture_segments))
    request = read_request(file, args.trust_code_sha256, exporting)
    destination = args.out.absolute()
    require(not destination.exists() and not is_link(destination), "destination_exists")
    require(destination.parent.is_dir(), "invalid_path")
    if request.source.kind != "module":
        require(not destination.parent.resolve().is_relative_to(request.source.path), "invalid_path")
    with tempfile.TemporaryDirectory(prefix=".bridge-", dir=destination.parent) as temp:
        sandbox = Path(temp).resolve()
        result = sandbox / "result"
        result.mkdir()
        report = _worker(sandbox / "scratch", {
            "request": str(file), "fingerprint": request.fingerprint, "trust": args.trust_code_sha256,
            "export": exporting, "dynamic": args.allow_dynamic, "segments": args.capture_segments,
        }, limits, request=request)
        from engine.frozen_contract import SELECTION_REPLY, selecting, validate_artifact, validate_selection
        if selecting(request):
            require(report == {"ok": True} | SELECTION_REPLY, "invalid_result")
            validate_selection(result, request, limits)
            require(not destination.exists() and not is_link(destination), "destination_exists")
            os.rename(result, destination)
            return report
        manifest = validate(result, exporting, limits, bool(request.training and request.training.artifacts),
                            report.get("processor"))
        validate_artifact(manifest, request, limits)
        extra = verified_reply(request, manifest, report.get("processor"))
        require(not destination.exists() and not is_link(destination), "destination_exists")
        os.rename(result, destination)
    response = {"ok": True, "manifest": "manifest.json"}
    if exporting:
        response["model"] = "model.onnx"
    return response | extra


def main(argv: list[str]) -> int:
    try:
        response = invoke(parse(argv))
    except BridgeError as error:
        response = error.report()
    except KeyboardInterrupt:
        response = BridgeError("cancelled").report()
    except (ValueError, KeyError, TypeError, OSError, MemoryError):
        response = BridgeError("invalid_result").report()
    print(json.dumps(response, separators=(",", ":"), ensure_ascii=True), flush=True)
    return 0 if response["ok"] else 1


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
