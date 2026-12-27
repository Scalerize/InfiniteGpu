"""Audit the structural evidence of an original forecast checkpoint, without its payload.

Run with a folder containing request.json, snapshot/ and out/. Never resolves
ONNX external locations or imports a program supplied by the snapshot.
"""

from __future__ import annotations

import hashlib
import json
import math
import sys
from pathlib import Path

from onnx import ModelProto, TensorProto

HERE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(HERE))

from engine.contract import Limits, MAX_METADATA, decode, local, read_limited, read_request
from engine.weights import inspect_source


FLOATS = {"F32": ("float32", TensorProto.FLOAT, 4), "F16": ("float16", TensorProto.FLOAT16, 2),
          "BF16": ("bfloat16", TensorProto.BFLOAT16, 2)}


def _directory(source):
    # Rebuild absolute byte intervals independently from the storage fields.
    directory, total = {}, 0
    for shard in source.external:
        path = local(source.path, shard.file)
        with path.open("rb") as stream:
            size = int.from_bytes(stream.read(8), "little")
            assert 0 < size and total + 8 + size <= MAX_METADATA
            assert path.stat().st_size == 8 + size, "Expected a header with no payload"
            entries = decode(stream.read(size))
        total += 8 + size
        entries.pop("__metadata__", None)
        for key, entry in entries.items():
            left, right = entry["data_offsets"]
            dtype, _, width = FLOATS[entry["dtype"]]
            assert key not in directory and right - left == width * math.prod(entry["shape"])
            directory[key] = {"name": key, "file": shard.file, "offset": 8 + size + left,
                              "bytes": right - left, "shape": entry["shape"], "dtype": dtype}
    return directory, total


def _graph(graph: ModelProto, directory: dict, proof: dict) -> None:
    assert graph.ir_version == proof["graph"]["irVersion"] and 4 <= graph.ir_version <= 11
    assert [(op.domain, op.version) for op in graph.opset_import] == [("", proof["graph"]["opset"])]
    assert not graph.functions and not graph.training_info
    ids = {name: kind for name, kind, _ in FLOATS.values()}
    external = [value for value in graph.graph.initializer if value.data_location == TensorProto.EXTERNAL]
    assert len(external) == len(directory) and {v.name for v in external} == directory.keys()
    for value in external:
        item = directory[value.name]
        assert list(value.dims) == item["shape"] and value.data_type == ids[item["dtype"]]
        assert not value.raw_data and len(value.external_data) == 3
        assert {p.key: p.value for p in value.external_data} == {
            "location": item["file"], "offset": str(item["offset"]), "length": str(item["bytes"])}
    for side, reports in ((graph.graph.input, proof["inputs"]), (graph.graph.output, proof["outputs"])):
        for port, record in zip(side, reports, strict=True):
            info = port.type.tensor_type
            assert info.elem_type == ids[record["dtype"]] and port.name == record["name"]
            assert [d.dim_param or d.dim_value for d in info.shape.dim] == record["shape"]


def _conversion(config: dict, directory: dict, proof: dict) -> None:
    layers, width = config["num_hidden_layers"], config["hidden_size"]
    assert config["model_type"] == "timesfm" and config["architectures"] == ["TimesFmModelForPrediction"]
    assert proof["source"]["className"] == "TimesFm2_5ModelForPrediction"
    assert proof["source"]["checkpointConversion"] == {
        "version": 1, "method": "timesfm2_5-original", "sourceClass": "TimesFmModelForPrediction",
        "sourceType": "timesfm", "targetType": "timesfm2_5",
        "upstream": "f49b28caecaa62d8ada68f639d06aad8b2aea7b6",
        "physical": len(directory), "logical": len(proof["parameters"]),
    }
    parameters = {v["name"]: v for v in proof["parameters"]}
    assert len(parameters) == len(proof["parameters"]) == 12 + 13 * layers
    assert len(directory) == 12 + 11 * layers
    changes = proof["capture"]["weightConversions"]
    assert len(changes) == layers
    for index, row in enumerate(changes):
        source = f"stacked_xf.{index}.attn.qkv_proj.weight"
        targets = [f"model.layers.{index}.self_attn.{axis}_proj.weight" for axis in "qkv"]
        assert row == {"sources": [source], "targets": targets, "operations": ["Chunk"]}
        assert directory[source]["shape"] == [3 * width, width]
        for target in targets:
            assert parameters[target]["shape"] == [width, width]
            assert parameters[target]["dtype"] == directory[source]["dtype"]


def _signature(config: dict, request, proof: dict) -> None:
    horizon, patch = config["horizon_length"], config["patch_length"]
    maximum = min(1024, 32 * patch, config["context_length"] - horizon) // patch * patch
    size = request.constants.get("forecast_context_len", maximum)
    assert 4 <= size <= maximum and size % patch == 0
    assert proof["capture"]["timeSeries"] == {
        "version": 1, "layout": "sequence", "context": size, "horizon": horizon}
    assert proof["dimensions"] == {"steps": {"min": 1, "max": size - 1}}
    assert [(p["name"], p["dtype"], p["shape"]) for p in proof["inputs"] + proof["outputs"]] == [
        ("past_values", "float32", ["steps"]), ("mean_predictions", "float32", [1, horizon]),
        ("full_predictions", "float32", [1, horizon, 10])]


def verify(root: Path) -> dict:
    if not __debug__:
        raise RuntimeError("Run these checks without Python optimization")
    root = root.resolve(strict=True)
    request = read_request(local(root, "request.json"), None, True)
    source = request.source
    assert source.kind == "transformers" and source.external and not source.adapters
    directory, total = _directory(source)
    snapshot = inspect_source(source, Limits())
    config = decode(read_limited(local(source.path, "config.json"), MAX_METADATA))
    out = local(root, "out", folder=True)
    proof = decode(read_limited(local(out, "manifest.json"), MAX_METADATA))
    assert proof["requestSha256"] == request.fingerprint
    assert proof["source"]["revision"] == source.revision
    assert proof["source"]["sha256"] == snapshot.fingerprint
    assert proof["source"]["headerBytes"] == snapshot.header_bytes == total
    assert len(proof["externalWeights"]) == len(directory)
    assert {w["name"]: w for w in proof["externalWeights"]} == directory
    _signature(config, request, proof)
    _conversion(config, directory, proof)
    raw = read_limited(local(out, "model.onnx"), MAX_METADATA)
    assert proof["graph"]["sha256"] == hashlib.sha256(raw).hexdigest()
    assert proof["graph"]["bytes"] == len(raw)
    # Parsing protobuf bytes leaves all referenced locations unresolved.
    _graph(ModelProto.FromString(raw), directory, proof)
    return {"graphSha256": proof["graph"]["sha256"], "headerBytes": total,
            "physical": len(directory), "logical": len(proof["parameters"]),
            "chunks": len(proof["capture"]["weightConversions"]), "timeSeries": proof["capture"]["timeSeries"]}


if __name__ == "__main__":
    print(json.dumps(verify(Path(sys.argv[1])), sort_keys=True))
