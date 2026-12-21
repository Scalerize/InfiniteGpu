"""Build deterministic ORT-on-device regression artifacts. No downloads or executable model code."""
from pathlib import Path
import argparse

import numpy as np
import onnx
from onnx import TensorProto, helper, numpy_helper
from onnxruntime.training import artifacts


def make_linear(folder: Path) -> None:
    folder.mkdir(parents=True, exist_ok=True)
    graph = helper.make_graph(
        [
            helper.make_node("MatMul", ["features", "weight"], ["product"]),
            helper.make_node("Add", ["product", "bias"], ["prediction"]),
        ],
        "local_sgd_regression",
        [helper.make_tensor_value_info("features", TensorProto.FLOAT, ["samples", 1])],
        [helper.make_tensor_value_info("prediction", TensorProto.FLOAT, ["samples", 1])],
        initializer=[
            numpy_helper.from_array(np.zeros((1, 1), dtype=np.float32), "weight"),
            numpy_helper.from_array(np.zeros((1,), dtype=np.float32), "bias"),
        ],
    )
    model = helper.make_model(graph, opset_imports=[helper.make_opsetid("", 17)], ir_version=9)
    onnx.checker.check_model(model)
    artifacts.generate_artifacts(
        model, requires_grad=["weight", "bias"], loss=artifacts.LossType.MSELoss,
        optimizer=artifacts.OptimType.SGD, artifact_directory=folder,
    )
    training_io = onnx.load(folder / "training_model.onnx")
    print("Graph inputs", [arg.name for arg in training_io.graph.input])
    print("Graph outputs", [arg.name for arg in training_io.graph.output])


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("folder", type=Path)
    make_linear(parser.parse_args().folder)
