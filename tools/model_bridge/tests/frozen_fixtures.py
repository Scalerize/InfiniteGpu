"""Tiny, offline two-pass training snapshots and an independent CPU reference.

Only this test harness has the full synthetic checkpoints. The bridge receives
headers and the selected FP32 keys, exactly as with the desktop's range reads.
"""

from __future__ import annotations

import json
import os
import shutil
import sys
import tempfile
from pathlib import Path

os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["TRANSFORMERS_OFFLINE"] = "1"
os.environ["OMP_NUM_THREADS"] = "1"
os.environ["MKL_NUM_THREADS"] = "1"
HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import numpy as np
import onnx
from safetensors import safe_open
from safetensors.torch import load_file, save_file
import torch

from bridge import validate
from desktop import Launch, _authorize, _response
from engine.contract import Limits, hashed, read_request
from engine.frozen_contract import SELECTION, SELECTION_REPLY, TRAINABLE, validate_artifact, validate_selection
from engine.training_runtime import session_options, training_runtime
from engine.weights import inspect_source
from fixture_headers import compact_header
from fixtures import header_snapshot, save, transformer_training_fixture
from frozen_source import approval
from paired_fixtures import reference_steps
from worker import run


CASES = ("text", "half", "bfloat", "peft", "explicit", "scalar")


def _json(path: Path):
    return json.loads(path.read_bytes())


def _case_storage(file: Path, case: str):
    tensors = {key: value.clone() for key, value in load_file(file).items()}
    for i, (name, tensor) in enumerate(sorted(tensors.items())):
        if case == "half" and not name.startswith("classifier."):
            tensors[name] = tensor.half()
        elif case == "bfloat":
            # Include all three storage types. Both head parameters must be
            # converted to FP32 once, before they enter the optimizer state.
            dtype = torch.bfloat16 if name.startswith("classifier.") else (
                torch.float32, torch.float16, torch.bfloat16)[i % 3]
            tensors[name] = tensor.to(dtype)
    save_file(tensors, file, metadata={"format": "pt"})


def _prepare(root: Path, case: str):
    from transformers import AutoModelForSequenceClassification

    root.mkdir()
    with tempfile.TemporaryDirectory() as working:
        source = Path(working).resolve() / "data"
        if case == "peft":
            from adapter_fixtures import create, examples
            model = create(source, dropout=0).eval()
            data = examples(4)
            labels = torch.tensor([1, 0, 0, 1], dtype=torch.int64)
            for name in ("reference", "reference-adapter", "snapshot", "adapter-00000"):
                shutil.copytree(source / name, root / name)
            request = _json(source / "request.json")
            selection = "adapter"
        else:
            transformer_training_fixture(source)
            data = {k: torch.from_numpy(np.load(source / f"{k}.npy", allow_pickle=False))
                    for k in ("input_ids", "attention_mask")}
            labels = torch.from_numpy(np.load(source / "labels.npy", allow_pickle=False))
            reference = root / "reference"
            shutil.copytree(source / "snapshot", reference)
            if case in ("half", "bfloat"):
                _case_storage(reference / "model.safetensors", case)
            model = AutoModelForSequenceClassification.from_pretrained(
                reference, local_files_only=True, use_safetensors=True,
                attn_implementation="eager", dtype=torch.float32).eval()
            request = {"version": 1, "source": {
                "kind": "transformers", "path": "snapshot", "task": "auto",
                "revision": {"text": "7", "half": "8", "bfloat": "9", "explicit": "a", "scalar": "b"}[case] * 40,
                "externalWeights": header_snapshot(reference, root / "snapshot"),
            }}
            selection = "automatic"
        if case == "scalar":
            # A pre-existing scalar loss, without adding an objective or
            # passing a label twice. Select the weight only, freezing bias.
            original = _json(source / "request.json")
            for key in ("inputs", "dimensions", "outputs"):
                request[key] = original[key]
            for item in request["inputs"]:
                item.pop("file")
            training = {"loss": "loss", "parameters": ["classifier.weight"]}
            selection = "explicit"
        else:
            training = {"objective": {
                "kind": "crossEntropy" if case == "peft" else "mse", "output": "logits", "target": "labels",
            }}
            if case == "explicit":
                selection = "explicit"
                training["parameters"] = ["classifier.weight"]
        request["training"] = training | {"artifacts": "sgd", "frozen": {"version": 1, "selection": selection}}
        save(root / "request.json", request)
        for key, tensor in (data | {"labels": labels}).items():
            np.save(root / f"{key}.npy", tensor.numpy(), allow_pickle=False)
    return model, data, labels


def _payloads(root: Path) -> dict[str, Path]:
    files = {}
    component = _json(root / "request.json")["source"].get("component")
    for folder, alias in (("reference", "state"), ("reference-adapter", "adapter")):
        path = root / folder
        if alias == "state" and component:
            path = path / component
        for i, file in enumerate(sorted(path.glob("*.safetensors"))):
            files[f"{alias}-{i:05d}.safetensors"] = file
    return files


def _pass(root: Path):
    launch = Launch(trust=approval(root))
    request = read_request(root / "request.json", launch.trust, True)
    _authorize(root, request, launch)
    out = root / "out"
    out.mkdir()
    report = run(request, True, False, Limits(), out)
    if report == SELECTION_REPLY:
        validate_selection(out, request, Limits())
        return {"ok": True} | report
    manifest = validate(out, True, Limits(), artifacts=True)
    validate_artifact(manifest, request, Limits())
    return _response(manifest, request, launch) | report


def _write_trainable(file: Path, mutable: dict) -> None:
    # Match HubClient.CompactHeader. Native range reads place the tensors
    # in the receipt's order. safetensors.save_file sorts equal-dtype keys,
    # which would silently change the SHA-256 for weight followed by bias.
    directory, size = compact_header((key, tensor.shape) for key, tensor in mutable.items())
    with file.open("xb") as stream:
        stream.write(directory)
        for tensor in mutable.values():
            stream.write(tensor.contiguous().numpy().astype("<f4", copy=False).tobytes())
    assert file.stat().st_size == size
    loaded = load_file(file)
    assert loaded.keys() == mutable.keys()
    for key, tensor in loaded.items():
        torch.testing.assert_close(tensor, mutable[key], rtol=0, atol=0)


def select(root: Path):
    request = read_request(root / "request.json", approval(root), True)
    response = _pass(root)
    assert response == {"ok": True} | SELECTION_REPLY
    out = root / "out"
    assert list(out.iterdir()) == [out / SELECTION]
    (out / SELECTION).rename(root / SELECTION)
    out.rmdir()
    proof = _json(root / SELECTION)
    assert proof["sourceSha256"] == inspect_source(request.source, Limits()).fingerprint
    physical = _payloads(root)
    mutable = {}
    for item in proof["parameters"]:
        with safe_open(physical[item["file"]], framework="pt", device="cpu") as source:
            mutable[item["parameter"]] = source.get_tensor(item["name"]).float().clone()
    _write_trainable(root / TRAINABLE, mutable)
    return mutable


def create(root: Path, case: str):
    training_runtime()
    torch.set_num_threads(1)
    model, data, labels = _prepare(root, case)
    mutable = select(root)
    report = _pass(root)
    assert report["ok"] and report["model"] == "model.onnx" and report["manifest"] == "manifest.json"
    if case != "scalar":
        assert report["supervised"]["parameters"] == list(mutable)
    save(root / "reply.json", report)
    if case == "peft":
        oracle = model.get_base_model()
        selected = {k: oracle.get_parameter(k.replace(".ig0.", ".default.")) for k in mutable}
        assert len(selected) == 4
    else:
        selected = {k: model.get_parameter(k) for k in mutable}
        assert list(selected) == ["classifier.weight"] + ([] if case in ("explicit", "scalar") else ["classifier.bias"])
    for key, parameter in selected.items():
        torch.testing.assert_close(parameter, mutable[key], rtol=0, atol=0)
        parameter.requires_grad_(True)
    reference_steps(root, selected, lambda: model(**data).logits, labels,
                    save_expected=True, classification=case == "peft")
    return root


def _check_terminal(root: Path, manifest: dict, reference: dict):
    runtime = training_runtime()
    from onnxruntime.training.api import CheckpointState, Module, Optimizer

    out = root / "out"
    artifact = manifest["trainingArtifacts"]
    frozen = artifact["frozen"]
    receipt = _json(root / SELECTION)
    assert frozen["version"] == 1 and frozen["computeDtype"] == "float32"
    assert frozen["parameters"] == receipt["parameters"]
    assert frozen["trainableSha256"] == hashed(root / TRAINABLE)
    assert [v["parameter"] for v in frozen["parameters"]] == list(reference["parameters"].values())
    assert [v["parameter"] for v in artifact["parameters"]] == list(reference["parameters"].values())
    assert frozenset(v["name"] for v in manifest["parameters"] if v["requiresGrad"]) == frozenset(
        reference["parameters"].values())
    assert len(frozen["ports"]) == len(manifest["externalWeights"]) > 0
    assert [p["weight"] for p in frozen["ports"]] == [w["name"] for w in manifest["externalWeights"]]
    assert [p["name"] for p in frozen["ports"]] == [f"ig_frozen_{i:05d}" for i in range(len(frozen["ports"]))]
    training = onnx.load(out / "training.onnx", load_external_data=False)
    onnx.checker.check_model(training, full_check=False)
    assert all(not t.external_data for t in training.graph.initializer)
    assert {v.key: v.value for v in training.metadata_props} == {
        "infinitegpu.training.sourceSha256": manifest["source"]["sha256"],
        "infinitegpu.training.revision": manifest["source"]["revision"],
        "infinitegpu.training.trainableSha256": frozen["trainableSha256"],
    }
    # This graph can open the mutable checkpoint. Do not feed frozen payloads
    # or call TrainStep here. The terminal node is only an SGD state owner.
    state = CheckpointState.load_checkpoint(out / "initial.ckpt")
    module = Module(out / "training.onnx", state, session_options=session_options(runtime))
    optimizer = Optimizer(out / "optimizer.onnx", module)
    optimizer.set_learning_rate(reference["learningRate"])
    assert module.input_names() == [v["name"] for v in artifact["inputs"] + frozen["ports"]]
    assert module.output_names() == [artifact["loss"]]
    flat = module.get_contiguous_parameters(trainable_only=True).numpy()
    expected = []
    for name in reference["parameters"]:
        array = np.asarray(reference["steps"][0]["before"][name], dtype=np.float32)
        np.testing.assert_array_equal(state.parameters[name].data, array)
        expected.append(array.reshape(-1))
    np.testing.assert_array_equal(flat, np.concatenate(expected))


def _check_portable(root: Path, manifest: dict, reference: dict):
    runtime = training_runtime()
    out = root / "out"
    request = read_request(root / "request.json", approval(root), True)
    source = inspect_source(request.source, Limits())
    weights = dict(source.external)
    for adapter in source.adapters:
        weights.update(adapter.weights)
    frozen = manifest["trainingArtifacts"]["frozen"]
    for entry in frozen["parameters"]:
        selected = weights.pop(entry["name"])
        assert selected.file == entry["file"]
    assert {w["name"]: w for w in manifest["externalWeights"]} == {k: v.value() for k, v in weights.items()}
    portable = onnx.load(out / "model.onnx", load_external_data=False)
    assert all(n.domain == "" for n in portable.graph.node)
    assert all(n.name not in weights and not n.name.startswith("ig_frozen_") for n in portable.graph.input)
    assert all(t.name not in weights or t.data_location == onnx.TensorProto.EXTERNAL
               for t in portable.graph.initializer)
    cast_inputs = {n.input[0] for n in portable.graph.node if n.op_type == "Cast" and any(
        field.name == "to" and field.i == onnx.TensorProto.FLOAT for field in n.attribute)}
    assert all(w.name in cast_inputs for w in weights.values() if w.dtype in ("float16", "bfloat16"))
    data = {port["name"]: np.load(root / (port["name"] + ".npy"), allow_pickle=False)
            for port in manifest["trainingArtifacts"]["inputs"]}
    with tempfile.TemporaryDirectory() as working:
        folder = Path(working)
        shutil.copyfile(out / "model.onnx", folder / "model.onnx")
        for alias, file in _payloads(root).items():
            if any(w.file == alias for w in weights.values()):
                shutil.copyfile(file, folder / alias)
        session = runtime.InferenceSession(str(folder / "model.onnx"), session_options(runtime),
                                           providers=["CPUExecutionProvider"])
        parameters = {k: np.asarray(v, dtype=np.float32) for k, v in reference["steps"][0]["before"].items()}
        assert [v.name for v in session.get_overridable_initializers()] == list(parameters)
        if (root / "short-logits.npy").is_file():
            short = {k: v[:2, :3] for k, v in data.items()}
            logits, loss = session.run(["logits", "loss"], short | parameters)
            expected = np.load(root / "short-logits.npy", allow_pickle=False)
            np.testing.assert_allclose(logits, expected, atol=1e-6, rtol=1e-5)
            np.testing.assert_allclose(loss, np.square(expected - short["labels"]).mean(), atol=1e-6, rtol=1e-5)
        error = 0.
        for record in reference["steps"]:
            output = dict(zip([p.name for p in session.get_outputs()], session.run(None, data | parameters),
                              strict=True))
            for key in ("loss", "logits"):
                np.testing.assert_allclose(output[key], record[key], atol=1e-6, rtol=1e-5)
            if record["step"] == 1:
                # The last rank may own fewer observations than the others.
                # Weight local means by the number of examples, never by rank.
                keys = ["loss", *(f"gradient{i}" for i in range(len(parameters)))]
                sums = [np.zeros_like(output[k]) for k in keys]
                for start, end in ((0, 3), (3, 4)):
                    sliced = {k: v[start:end] for k, v in data.items()}
                    values = session.run(keys, sliced | parameters)
                    for target, part in zip(sums, values, strict=True):
                        target += np.float32((end - start) / 4) * part
                for key, total in zip(keys, sums, strict=True):
                    np.testing.assert_allclose(total, output[key], atol=1e-6, rtol=1e-5)
            for i, key in enumerate(parameters):
                actual = output[f"gradient{i}"]
                gradient = np.asarray(record["gradients"][key], dtype=np.float32)
                np.testing.assert_allclose(actual, gradient, atol=1e-6, rtol=1e-5)
                error = max(error, float(abs(actual - gradient).max()))
                parameters[key] -= np.float32(reference["learningRate"]) * actual
                np.testing.assert_allclose(parameters[key], record["after"][key], atol=1e-6, rtol=1e-5)
        del session
    return error


def check(root: Path):
    reference = _json(root / "steps.json")
    manifest = validate(root / "out", True, Limits(), artifacts=True)
    _check_terminal(root, manifest, reference)
    return _check_portable(root, manifest, reference)


if __name__ == "__main__":
    workspace = Path(sys.argv[1]).resolve()
    workspace.mkdir(parents=True, exist_ok=True)
    for profile in sys.argv[2:] or CASES:
        if profile not in CASES:
            raise ValueError(profile)
        directory = create(workspace / ("frozen-" + profile), profile)
        print(profile, check(directory), flush=True)
