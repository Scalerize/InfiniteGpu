"""Single-process worker entry point for the desktop AppContainer.

The Windows host owns the AppContainer, job, deadline, working directory and
environment. No arguments means data only. Only an explicit native launch may
approve the exact bytes of a reviewed local Python source.
"""

from __future__ import annotations

import contextlib
import json
import os
import re
import secrets
import shutil
import sys
import tempfile
from dataclasses import dataclass
from pathlib import Path

HERE = Path(__file__).resolve().parent
if __name__ == "__main__":
    sys.path.insert(0, str(HERE))

from bridge import validate
from engine.contract import DIGEST, BridgeError, Limits, Request, is_link, read_request, require
from engine.diagnostics import public_failure
from engine.frozen_contract import SELECTION_REPLY, selecting, validate_artifact, validate_selection
from engine.isolation import environment, restrict
from worker import run


@contextlib.contextmanager
def _scratch(root: Path):
    if os.name != "nt":
        with tempfile.TemporaryDirectory(prefix="scratch-", dir=root) as temp:
            yield Path(temp)
        return
    # This root is already private to the disposable AppContainer profile.
    # CPython's special Windows handling of mode 0700 drops its capability
    # SID. Inherit the parent's ACL, never reopen an existing directory.
    directory = root / ("scratch-" + secrets.token_hex(16))
    directory.mkdir(mode=0o777, exist_ok=False)
    try:
        yield directory
    finally:
        # A loaded library may still hold a file open until process exit.
        # The host removes the complete profile after the process is gone.
        shutil.rmtree(directory, ignore_errors=True)


@dataclass(frozen=True)
class Launch:
    exporting: bool = True
    trust: str | None = None
    segments: bool = False


def _launch(args: list[str]) -> Launch:
    if not args:
        return Launch()
    require(len(args) >= 3 and args[1] == "--trust-code-sha256" and DIGEST.fullmatch(args[2].lower()),
            "untrusted_code")
    mode, _, digest, *flags = args
    if mode == "export":
        require(not flags, "invalid_request")
        return Launch(trust=digest.lower())
    require(mode == "run" and flags in (["--allow-dynamic"], ["--allow-dynamic", "--capture-segments"]),
            "dynamic_denied")
    return Launch(exporting=False, trust=digest.lower(), segments=len(flags) == 2)


def _authorize_module(root: Path, request: Request, launch: Launch) -> None:
    source = request.source
    require(source.kind == "module" and source.path == root / "model.py"
            and source.weights in (None, root / "state.safetensors"), "unsafe_source")
    if source.external or source.revision is not None:
        # A reviewed architecture may describe a pinned external checkpoint.
        # The only optional payload is the FP32 subset negotiated in a
        # separate, approved process. Base shards are always headers only.
        require(launch.exporting and not launch.segments and source.external and source.revision
                and not source.weights and not source.adapters
                and (not request.training or request.training.frozen), "unsafe_source")
        for i, header in enumerate(source.external):
            require(header.file == f"state-{i:05d}.safetensors", "unsafe_source")
            stat = (root / header.file).stat()
            require(stat.st_nlink == 1 and stat.st_size < header.size, "invalid_weights")
    for value in request.inputs:
        if value.file:
            require(value.file.parent == root and re.fullmatch(r"[a-zA-Z0-9_-]{1,96}\.npy", value.file.name),
                    "invalid_path")


def _authorize(root: Path, request: Request, launch: Launch) -> None:
    if launch.trust:
        _authorize_module(root, request, launch)
    elif request.source.kind == "onnx":
        require(request.training and request.source.path == root / "model.onnx", "unsafe_source")
    else:
        require(request.source.kind in ("transformers", "diffusers") and not request.source.config_only
                and request.source.path == root / "snapshot" and not any(item.file for item in request.inputs),
                "unsafe_source")
        if request.training:
            require((request.source.kind == "transformers" or request.training.frozen)
                    and bool(request.source.external) == bool(request.training.frozen)
                    and request.training.artifacts == "sgd"
                    and (request.training.objective or (request.training.parameters and request.inputs)),
                    "invalid_training")
        else:
            require(request.source.external, "unsafe_source")
        require(all(a.path == root / f"adapter-{i:05d}" for i, a in enumerate(request.source.adapters)),
                "unsafe_source")


def _response(manifest: dict, request: Request, launch: Launch) -> dict:
    response = {"ok": True, "manifest": "manifest.json"}
    if launch.exporting:
        response["model"] = "model.onnx"
    if (request.source.kind == "transformers" and request.training and request.training.objective
            and "head" in manifest["capture"]):
        capture = manifest["capture"]
        head, objective = capture["head"], capture["objective"]
        response["supervised"] = {
            "task": request.source.task or "auto", "className": manifest["source"]["className"],
            "selection": head["selection"], "parameters": head["parameters"], "width": head["width"],
            "classes": head["width"] if objective["kind"] == "crossEntropy" else None,
            "objective": objective, "inputs": manifest["trainingArtifacts"]["inputs"],
        }
    return response


def execute() -> dict:
    require(sys.flags.isolated and sys.flags.dont_write_bytecode, "isolation_failed")
    root = Path.cwd().resolve()
    if sys.argv[1:] == ["decode"]:
        from engine.decoding import decoder_request, render
        decoder = decoder_request(root / "request.json")
        with _scratch(root) as scratch:
            env = environment(scratch)
            os.environ.clear()
            os.environ.update(env)
            return render(decoder, scratch)
    launch = _launch(sys.argv[1:])
    file = root / "request.json"
    result = root / "out"
    require(file.is_file() and not is_link(file), "invalid_path")
    require(not result.exists() and not is_link(result), "destination_exists")
    # Only the native sender builds shared-view evidence from the original
    # checkpoint. The public bridge and its subprocess never enable it.
    request = read_request(file, launch.trust, launch.exporting, native_headers=True)
    _authorize(root, request, launch)
    limits = Limits()
    with _scratch(root) as scratch:
        env = environment(scratch)
        os.environ.clear()
        os.environ.update(env)
        result.mkdir()
        restrict(request, scratch, result)
        extra = run(request, launch.exporting, launch.segments, limits, result)
        if selecting(request):
            require(extra == SELECTION_REPLY, "invalid_result")
            validate_selection(result, request, limits)
            return {"ok": True} | SELECTION_REPLY
        manifest = validate(result, launch.exporting, limits, bool(request.training and request.training.artifacts),
                            extra.get("processor"))
        validate_artifact(manifest, request, limits)
    return _response(manifest, request, launch) | extra


def main() -> int:
    library = not sys.argv[1:]
    try:
        with open(os.devnull, "w") as log, contextlib.redirect_stdout(log), contextlib.redirect_stderr(log):
            report = execute()
    except BridgeError as error:
        report = public_failure(error, library=library)
    except ImportError:
        report = BridgeError("missing_dependency").report()
    except PermissionError:
        report = BridgeError("forbidden_operation").report()
    except MemoryError:
        report = BridgeError("limit_exceeded").report()
    except BaseException:
        report = BridgeError("execution_failed").report()
    if sys.stdout:
        print(json.dumps(report, separators=(",", ":"), ensure_ascii=True), flush=True)
    return 0 if report["ok"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
