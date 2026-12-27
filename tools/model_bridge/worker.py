"""Internal worker. All user-supplied code and ML imports stay in this process."""

from __future__ import annotations

import hashlib
import json
import platform
import sys
from dataclasses import asdict, replace
from importlib.metadata import version
from pathlib import Path

HERE = Path(__file__).resolve().parent
if __name__ == "__main__":
    sys.path.insert(0, str(HERE))

from engine import VERSION
from engine.contract import BridgeError, Limits, MAX_METADATA, decode, read_request, require
from engine.diagnostics import public_failure, stage
from engine.frozen_contract import SELECTION_REPLY, selecting
from engine.isolation import host_limits, restrict
from engine.processing import Prepared, evidence, verified_reply
from engine.weights import inspect_source


def versions(kind: str) -> dict:
    packages = ["torch", "numpy", "onnx", "onnxscript", "onnx-ir", "safetensors"]
    if kind == "onnx":
        packages = ["numpy", "onnx", "onnxruntime-training-cpu"]
    elif kind != "module":
        packages.extend(["transformers", "accelerate"])
    if kind == "diffusers":
        packages.append("diffusers")
    return {"python": platform.python_version()} | {key: version(key) for key in packages}


def _python_model(request, exporting: bool, segments: bool, limits: Limits, result: Path) -> tuple[dict, Prepared | None]:
    with stage(request.source, "binding"):
        snapshot = inspect_source(request.source, limits)
    from engine.derivatives import Differentiation, ports
    from engine.graphs import execute
    from engine.sources import load
    from engine.tensors import state_info, write_outputs

    objective = request.training if request.training and (request.training.objective or request.training.frozen) else None
    if objective:
        require(exporting and (request.source.kind == "transformers" or objective.frozen), "invalid_training")
        # Capture evaluation once. Targets and the differentiable objective
        # are attached to the resulting graph through the ONNX training path.
        request = replace(request, training=None)
    with stage(request.source, "binding", fallback="unsupported_model"):
        program = load(request, snapshot, limits, exporting, compute_float32=bool(objective and objective.frozen))
    request = program.request
    training = Differentiation.select(program)
    inputs, outputs = ports(program, training, exporting)
    model = program.module.inner
    state = model if hasattr(model, "named_parameters") else program.module
    if program.library_state is not None:
        state = program.library_state
    parameters, buffers, state_sha = state_info(state, limits, bool(program.bindings))
    manifest = {
        "source": {
            "kind": request.source.kind, "className": type(model).__name__,
            "task": request.source.task, "component": request.source.component,
            **({"operation": request.source.operation} if request.source.operation else {}),
            "sha256": snapshot.fingerprint, "stateSha256": state_sha,
            "revision": request.source.revision, "configOnly": request.source.config_only,
            "headerBytes": snapshot.header_bytes,
        },
        "inputs": inputs, "outputs": outputs,
        "dimensions": {key: value.value() for key, value in request.dimensions.items()},
        "parameters": parameters, "buffers": buffers, "seed": request.seed,
    }
    if program.resolution:
        manifest["source"]["resolution"] = program.resolution
    if program.checkpoint_conversion:
        manifest["source"]["checkpointConversion"] = program.checkpoint_conversion
    if request.relations:
        manifest["relations"] = {key: asdict(value) for key, value in request.relations.items()}
    if program.adapters:
        manifest["source"]["adapters"] = program.adapters
    if objective:
        from engine.supervised import supervised
        with stage(request.source, "objective"):
            supervised(program, objective, manifest, result, limits, snapshot=snapshot)
    elif exporting:
        from engine.export import write_onnx
        manifest.update(write_onnx(program, training, inputs, outputs, result, limits))
        if program.processor is not None:
            manifest["capture"]["processor"] = evidence(program.processor.reply)
        if program.pipeline is not None:
            manifest["source"]["className"] = program.pipeline["className"]
            manifest["capture"]["pipeline"] = program.pipeline
    else:
        values, observed = execute(program, training, segments)
        manifest["capture"] = {"method": "dynamo" if segments else "eager", "segments": observed}
        write_outputs(result, outputs, values, limits)
    return manifest, program.processor


def run(request, exporting: bool, segments: bool, limits: Limits, result: Path) -> dict:
    processor = None
    sgd = bool(request.training and request.training.artifacts == "sgd")
    if sgd:
        require(exporting, "invalid_training")
        # Select one training ABI before any importer can load inference ORT.
        from engine.training_runtime import training_runtime
        training_runtime()
    if request.source.kind == "onnx":
        require(exporting and request.training and not segments, "invalid_training")
        from engine.onnx_training import differentiate
        manifest = differentiate(request, limits, result)
    else:
        manifest, processor = _python_model(request, exporting, segments, limits, result)
    if selecting(request):
        return SELECTION_REPLY
    manifest.update({
        "version": VERSION, "runtime": "onnx" if exporting else "python", "mode": request.mode,
        "versions": versions(request.source.kind), "bridgeSha256": bridge_digest(),
        "requestSha256": request.fingerprint,
    })
    if request.source.adapters:
        manifest["versions"]["peft"] = version("peft")
    if request.training and request.training.objective:
        manifest["versions"]["onnxruntime-training-cpu"] = version("onnxruntime-training-cpu")
    if sgd:
        from engine.training_artifacts import package_sgd
        with stage(request.source, "objective"):
            manifest["trainingArtifacts"] = package_sgd(result, manifest, limits)
        manifest["versions"]["onnxruntime-training-cpu"] = version("onnxruntime-training-cpu")
    extra = verified_reply(request, manifest, processor.reply if processor else None)
    if processor:
        processor.write(result)
    encoded = json.dumps(manifest, separators=(",", ":"), ensure_ascii=True, allow_nan=False).encode("utf-8")
    require(len(encoded) <= MAX_METADATA, "limit_exceeded")
    (result / "manifest.json").write_bytes(encoded)
    return extra


def bridge_digest() -> str:
    digest = hashlib.sha256()
    for path in (HERE / "bridge.py", HERE / "desktop.py", HERE / "worker.py", *sorted((HERE / "engine").glob("*.py"))):
        digest.update(path.relative_to(HERE).as_posix().encode())
        digest.update(path.read_bytes())
    return digest.hexdigest()


def main() -> int:
    library = False
    scratch = Path.cwd().resolve()
    result = scratch.parent / "result"
    try:
        instruction = decode(sys.stdin.buffer.read(65536))
        limits = Limits(**instruction["limits"])
        limits.validate()
        host_limits(limits)
        file = Path(instruction["request"])
        if instruction.get("decode"):
            from engine.decoding import decoder_request, render
            decoder = decoder_request(file)
            require(decoder.fingerprint == instruction["fingerprint"], "invalid_request")
            outcome = render(decoder, scratch)
        else:
            exporting = instruction["export"]
            require(exporting or instruction["dynamic"], "dynamic_denied")
            library = instruction["trust"] is None
            request = read_request(file, instruction["trust"], exporting)
            require(request.fingerprint == instruction["fingerprint"], "invalid_request")
            restrict(request, scratch, result)
            extra = run(request, exporting, instruction["segments"], limits, result)
            outcome = {"ok": True} | extra
    except BridgeError as error:
        outcome = public_failure(error, library=library)
    except PermissionError:
        outcome = BridgeError("forbidden_operation").report()
    except ImportError:
        outcome = BridgeError("missing_dependency").report()
    except MemoryError:
        outcome = BridgeError("limit_exceeded").report()
    except BaseException:
        # Worker diagnostics must never transport a model's exception text.
        outcome = BridgeError("execution_failed").report()
    (scratch / "outcome.json").write_text(json.dumps(outcome, separators=(",", ":")), encoding="utf-8")
    return 0 if outcome["ok"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
