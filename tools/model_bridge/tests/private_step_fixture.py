"""Isolate the native terminal update from graph capture and remote storage.

Use only a tiny, already validated sgd-auto-text fixture. Its ordinary portable
model remains the oracle for the partition compiler. The terminal training
graph receives *none* of its frozen values. The native worker must only call
the terminal gradient update (never the usual TrainStep data path).
"""

from __future__ import annotations

import hashlib
import json
import shutil
import struct
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(HERE))

import onnx

from engine.frozen_training import private_inputs


def _sha(data):
    return hashlib.sha256(data).hexdigest()


def _flatten(value):
    if isinstance(value, list):
        for part in value:
            yield from _flatten(part)
    else:
        yield value


def _save(file, value):
    file.write_bytes(json.dumps(value, separators=(",", ":"), allow_nan=False).encode("utf-8"))


def create(fixtures: Path):
    baseline, target = fixtures / "sgd-auto-text", fixtures / "sgd-private-bert"
    old = baseline / "out"
    proof = json.loads((old / "manifest.json").read_bytes())
    bundle = proof["trainingArtifacts"]
    plan = json.loads((baseline / "steps.json").read_bytes())
    assert proof["source"]["className"] == "BertForSequenceClassification" and bundle["kind"] == "sgd"
    assert plan["learningRate"] == .02 and plan["batchSize"] == 4 and len(plan["steps"]) == 4
    for item in [proof["graph"], *(bundle[k] for k in ("checkpoint", "optimizer", "training"))]:
        data = (old / item["file"]).read_bytes()
        assert _sha(data) == item["sha256"] and len(data) == item["bytes"]

    model = onnx.load(old / "training.onnx", load_external_data=False)
    onnx.checker.check_model(model, full_check=True)
    names = [entry["name"] for entry in bundle["parameters"]]
    shapes = {p["name"]: p["shape"] for p in proof["inputs"] if p["role"] == "parameter"}
    assert names == list(shapes) == list(plan["parameters"])
    frozen = [p["name"] for p in proof["parameters"] if not p["requiresGrad"]]
    assert len(frozen) == 23
    metadata = private_inputs(model.graph, frozen, names[0])
    assert not set(frozen).intersection(t.name for t in model.graph.initializer)
    assert all(not t.external_data for t in model.graph.initializer)
    assert [p.name for p in model.graph.input if p.name.startswith("ig_frozen_")] == [v["name"] for v in metadata]
    onnx.checker.check_model(model, full_check=True)
    encoded = model.SerializeToString(deterministic=True)
    bundle["training"].update(bytes=len(encoded), sha256=_sha(encoded))
    bundle["graphSha256"] = _sha(bytes.fromhex(bundle["training"]["sha256"] + bundle["optimizer"]["sha256"]))

    vectors = []
    for step in plan["steps"]:
        record = {"step": step["step"], "loss": step["loss"]}
        for key in ("before", "gradients", "after"):
            vector = [f for name in names for f in _flatten(step[key][name])]
            record[key] = vector
            record[key + "Sha256"] = _sha(struct.pack(f"<{len(vector)}f", *vector))
        assert not vectors or vectors[-1]["afterSha256"] == record["beforeSha256"]
        vectors.append(record)

    target.mkdir()
    out = target / "out"
    out.mkdir()
    for name in ("model.onnx", "optimizer.onnx", "initial.ckpt"):
        shutil.copyfile(old / name, out / name)
    (out / "training.onnx").write_bytes(encoded)
    _save(out / "manifest.json", proof)
    for name in ("expected.json", "steps.json", "request.json"):
        shutil.copyfile(baseline / name, target / name)
    for file in baseline.glob("*.npy"):
        shutil.copyfile(file, target / file.name)
    shutil.copytree(baseline / "expected", target / "expected")
    _save(target / "vectors.json", {
        "ports": metadata, "parameters": shapes, "learningRate": plan["learningRate"],
        "steps": vectors, "trainingGraphSha256": bundle["graphSha256"],
    })
    return len(metadata), len(vectors[0]["before"]), vectors[0]["beforeSha256"]


if __name__ == "__main__":
    print(create(Path(sys.argv[1]).resolve()))
