"""Generate compact mixed-precision projections and verify them with the ONNX reference runtime."""
import argparse
from pathlib import Path

import ml_dtypes
import numpy as np
import onnx
from onnx import TensorProto, helper, numpy_helper
from onnx.reference import ReferenceEvaluator


def generate(folder, opset, shape, axis, block):
    rows, inner, columns = shape
    folder.mkdir()
    f4 = ml_dtypes.float4_e2m1fn
    # Cover all signed nibbles, either order, and incomplete final storage bytes.
    codebook = np.array([0., .5, 1., 1.5, 2., 3., 4., 6., -0., -.5, -1., -1.5, -2., -3., -4., -6.])
    weights = codebook[(np.arange(inner * columns) * 11 + 3) % 16].reshape(inner, columns).astype(f4)
    extents = list(weights.shape)
    extents[axis] = (extents[axis] + block - 1) // block
    scales = np.exp2((np.arange(np.prod(extents)) * 7 % 6) - 4).reshape(extents).astype(np.float32)
    rowscale = np.exp2(np.arange(rows, dtype=np.float32) - 2)
    bias = (np.arange(columns, dtype=np.float32) - 4) / 8
    # Include clipping, exact midpoints and non-midpoint inputs.
    x = ((np.arange(rows * inner, dtype=np.float32) * 19) % 67 - 33).reshape(rows, inner) / 4
    x[0, :5] = [0.0625, -0.3125, -0.875, 1.25, 30.]
    tensors = [
        numpy_helper.from_array(values, name) for name, values in (
            ("x_scale", rowscale), ("x_zero", np.zeros(rowscale.shape, dtype=f4)),
            ("W", weights), ("w_scale", scales), ("w_zero", np.zeros(extents, dtype=f4)),
            ("bias", bias),
        )
    ]
    n = helper.make_node
    nodes = [
        n("QuantizeLinear", ["x", "x_scale", "x_zero"], ["qx"], axis=0),
        n("DequantizeLinear", ["qx", "x_scale", "x_zero"], ["input"], axis=0),
        n("DequantizeLinear", ["W", "w_scale", "w_zero"], ["weights"], axis=axis, block_size=block),
        n("MatMul", ["input", "weights"], ["result"]),
        n("Add", ["result", "bias"], ["scores"]),
    ]
    port = helper.make_tensor_value_info
    graph = helper.make_graph(nodes, "blocked-projection",
                              [port("x", TensorProto.FLOAT, [rows, inner])],
                              [port("scores", TensorProto.FLOAT, [rows, columns])],
                              tensors, value_info=[port("qx", TensorProto.FLOAT4E2M1, [rows, inner])])
    model = helper.make_model(graph, opset_imports=[helper.make_opsetid("", opset)], ir_version=11)
    onnx.checker.check_model(model, full_check=True)
    actual, = ReferenceEvaluator(model).run(None, {"x": x})
    scale = np.repeat(scales, block, axis=axis)[:inner, :columns]
    dense_x = (x / rowscale[:, None]).astype(f4).astype(np.float32) * rowscale[:, None]
    expected = dense_x @ (weights.astype(np.float32) * scale) + bias
    np.testing.assert_array_equal(actual, expected)
    assert np.isfinite(expected).all()
    for name, message in (("model.onnx", model), ("input.pb", numpy_helper.from_array(x, "x")),
                          ("expected.pb", numpy_helper.from_array(actual, "scores"))):
        (folder / name).write_bytes(message.SerializeToString())
    print(f"PASS {folder.name}, {shape}, axis={axis}, block={block}, {actual.size} exact results")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    root = parser.parse_args().directory
    root.mkdir(parents=True, exist_ok=False)
    for version in (23, 26):
        for dimension, sizes in enumerate(((3, 13, 7), (4, 16, 9))):
            generate(root / f"opset-{version}-axis-{dimension}", version, sizes, dimension, 4)
