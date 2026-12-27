"""Independent inference runner and port assertions used by CPU differential tests."""

from __future__ import annotations

import hashlib
import json
from pathlib import Path

import numpy as np
import onnx
import onnxruntime as rt


def session(directory: Path):
    manifest = json.loads((directory / "manifest.json").read_text(encoding="utf-8"))
    path = directory / "model.onnx"
    assert manifest["graph"]["sha256"] == hashlib.sha256(path.read_bytes()).hexdigest()
    model = onnx.load(path, load_external_data=False)
    assert 4 <= model.ir_version <= 11 and len(model.opset_import) == 1
    assert not model.functions and not model.training_info
    assert not any(node.domain for node in model.graph.node)
    onnx.checker.check_model(str(path), full_check=True)
    options = rt.SessionOptions()
    options.intra_op_num_threads = options.inter_op_num_threads = 1
    options.log_severity_level = 3
    engine = rt.InferenceSession(str(path), sess_options=options, providers=["CPUExecutionProvider"])
    assert [s.name for s in engine.get_inputs()] == [
        item["name"] for item in manifest["inputs"] if not item.get("default")]
    assert [s.name for s in engine.get_overridable_initializers()] == [
        item["name"] for item in manifest["inputs"] if item.get("default")]
    assert [s.name for s in engine.get_outputs()] == [item["name"] for item in manifest["outputs"]]
    return engine, manifest


def error(key, actual, reference, atol=1e-6, rtol=1e-5):
    reference = np.asarray(reference)
    assert actual.dtype == reference.dtype, (key, actual.dtype, reference.dtype)
    assert actual.shape == reference.shape, (key, actual.shape, reference.shape)
    if np.issubdtype(actual.dtype, np.inexact):
        np.testing.assert_allclose(actual, reference, rtol=rtol, atol=atol, equal_nan=False, err_msg=key)
    else:
        np.testing.assert_array_equal(actual, reference, err_msg=key)
    return float(np.max(np.abs(actual.astype(float) - reference), initial=0))


def evaluate(engine, feed: dict, expected: dict, atol=1e-6, rtol=1e-5):
    outputs = [value.name for value in engine.get_outputs()]
    assert list(expected) == outputs
    results = dict(zip(outputs, engine.run(None, feed), strict=True))
    errors = {key: error(key, actual, expected[key], atol, rtol) for key, actual in results.items()}
    return results, errors


def compare(engine, feed: dict, expected: dict, atol=1e-6, rtol=1e-5):
    return evaluate(engine, feed, expected, atol, rtol)[1]
