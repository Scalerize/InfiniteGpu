"""Check BERT checkpoints independently by rebuilding and executing the original ONNX inference graph."""
import argparse
import json
from pathlib import Path

import numpy as np
import onnx
from onnx import numpy_helper
import onnxruntime as ort
from onnxruntime.training.api import CheckpointState


def reconstruct(model: onnx.ModelProto, checkpoint: Path, trainable: set[str]) -> tuple[int, int, float]:
    state = CheckpointState.load_checkpoint(checkpoint)
    initializers = {tensor.name: tensor for tensor in model.graph.initializer}
    if set(initializers) != {name for name, _ in state.parameters}:
        raise ValueError(f"{checkpoint.name} has an unexpected set of tensors")
    trainable_count = frozen_count = 0
    delta_squared = 0.0
    for name, parameter in state.parameters:
        before = numpy_helper.to_array(initializers[name])
        after = parameter.data
        if before.shape != after.shape or before.dtype != after.dtype or not np.isfinite(after).all():
            raise ValueError(f"{checkpoint.name} has a malformed parameter {name}")
        if (name in trainable) != parameter.requires_grad:
            raise ValueError(f"{checkpoint.name} unexpected trainable parameter {name}")
        if parameter.requires_grad:
            trainable_count += after.size
            difference = after.astype(np.float64) - before
            delta_squared += np.sum(difference * difference).item()
            initializers[name].CopyFrom(numpy_helper.from_array(after, name))
        else:
            frozen_count += after.size
            if not np.array_equal(before, after):
                raise ValueError(f"{checkpoint.name} changed frozen parameter {name}")
    return trainable_count, frozen_count, delta_squared**0.5


def verify(source: Path, results: Path, measurements: Path) -> None:
    config = json.loads((source / "benchmark.json").read_text(encoding="utf-8"))
    rows = [json.loads(row) for row in measurements.read_text(encoding="utf-8-sig").splitlines() if row.strip()]
    if rows[0]["revision"] != config["revision"]:
        raise ValueError("Mismatched model revision")
    expected = {"checkpoint": rows[1]["initialLoss"]}
    for row in rows:
        if "checkpoint" in row and "postTrainingLoss" in row:
            expected[row["checkpoint"]] = row["postTrainingLoss"]
        elif "losses" in row:
            expected[row["checkpoint"]] = row["losses"][-1]
        elif row.get("trial") == 0:
            expected[f"bert-{row['workers']}x{row['threads']}.ckpt"] = row["postTrainingLoss"]
    strict = rows[1].get("strategy") == "synchronous-sgd"
    if len(expected) < (3 if strict else 4):
        raise ValueError("Missing benchmark results")
    shape = (config["sequences"], config["length"])
    def dataset(prefix: str) -> tuple[dict[str, np.ndarray], np.ndarray]:
        inputs = {
            "input_ids": np.fromfile(source / f"{prefix}ids.bin", dtype="<i8").reshape(shape),
            "attention_mask": np.fromfile(source / f"{prefix}mask.bin", dtype="<i8").reshape(shape),
        }
        target = np.fromfile(source / f"{prefix}target.bin", dtype="<f4").reshape(-1, 1)
        return inputs, target

    training = dataset("")
    validation = dataset("validation_")
    seen = {tuple(ids) for ids in training[0]["input_ids"]}
    if any(tuple(ids) in seen for ids in validation[0]["input_ids"]):
        raise ValueError("Validation examples must not appear in the training data")
    options = ort.SessionOptions()
    options.intra_op_num_threads = 1
    options.inter_op_num_threads = 1
    for name, expected_loss in expected.items():
        path = (source if name == "checkpoint" else results) / name
        model = onnx.load(source / "base.onnx")
        trainable, frozen, delta = reconstruct(model, path, set(config["trainable"]))
        if (delta == 0) != (name == "checkpoint"):
            raise ValueError(f"{name} has unexpected parameter changes")
        session = ort.InferenceSession(model.SerializeToString(), options, providers=["CPUExecutionProvider"])
        def evaluate(inputs: dict[str, np.ndarray], target: np.ndarray) -> float:
            scores = session.run(["score"], inputs)[0]
            if scores.shape != target.shape or not np.isfinite(scores).all():
                raise ValueError(f"{name} invalid scores")
            return np.mean(np.square(scores.astype(np.float64) - target)).item()

        loss = evaluate(*training)
        np.testing.assert_allclose(loss, expected_loss, rtol=1e-5, atol=1e-6)
        print(json.dumps(dict(checkpoint=name, trainable=trainable, frozenUnchanged=frozen, deltaL2=delta,
                              mse=loss, validationMse=evaluate(*validation))))
        del session, model

    if strict:
        single = CheckpointState.load_checkpoint(results / "strict-mono.ckpt")
        synchronized = CheckpointState.load_checkpoint(results / "strict-distributed.ckpt")
        maximum = 0.0
        for key in config["trainable"]:
            reference = single.parameters[key].data
            actual = synchronized.parameters[key].data
            np.testing.assert_allclose(actual, reference, rtol=0, atol=1e-6)
            maximum = max(maximum, np.max(np.abs(actual - reference)).item())
        print(json.dumps(dict(maximumTrainableParameterError=maximum)))


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("source", type=Path)
    parser.add_argument("results", type=Path)
    parser.add_argument("measurements", type=Path)
    args = parser.parse_args()
    verify(args.source, args.results, args.measurements)
