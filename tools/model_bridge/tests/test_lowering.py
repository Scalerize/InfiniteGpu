"""Verify primitive gradient expansions against independent PyTorch autograd."""

from __future__ import annotations

import json
import os
import sys
import tempfile
import unittest
from pathlib import Path

os.environ["OMP_NUM_THREADS"] = "1"
os.environ["MKL_NUM_THREADS"] = "1"
HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import numpy as np
import onnx
from onnx import TensorProto as T, helper as h, numpy_helper

from engine.contract import Limits, read_request
from engine.training_runtime import session_options, training_runtime
from worker import run


class LoweringTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.runtime = training_runtime()
        import torch
        torch.set_num_threads(1)

    def verify(self, nodes, example, weights, calculate, differentiate_input=True):
        import torch

        initializers = [numpy_helper.from_array(w.numpy(), name) for name, w in weights.items()]
        result = calculate(example, *weights.values())
        x_type = T.FLOAT if example.is_floating_point() else T.INT64
        inputs = [h.make_tensor_value_info("x", x_type, ["batch", *example.shape[1:]])]
        outputs = [h.make_tensor_value_info("prediction", T.FLOAT, ["batch", *result.shape[1:]])]
        model = h.make_model(h.make_graph(nodes, "network", inputs, outputs, initializer=initializers),
                             ir_version=10, opset_imports=[h.make_opsetid("", 18)])
        request = {"version": 1, "source": {"kind": "onnx", "path": "model.onnx"},
                   "training": {"objective": {"kind": "mse", "output": "prediction", "target": "target"},
                                "parameters": list(weights), "inputs": ["x"] if differentiate_input else []}}
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp).resolve()
            onnx.save(model, path / "model.onnx")
            (path / "request.json").write_text(json.dumps(request))
            out = path / "out"
            out.mkdir()
            run(read_request(path / "request.json", None, True), True, False, Limits(), out)
            graph = onnx.load(out / "model.onnx")
            self.assertFalse(any(n.domain for n in graph.graph.node))
            engine = self.runtime.InferenceSession(str(out / "model.onnx"), session_options(self.runtime),
                                                   providers=["CPUExecutionProvider"])
            for batch in (1, 3):
                x = example[:batch].clone().requires_grad_(differentiate_input)
                params = [v.clone().requires_grad_(True) for v in weights.values()]
                prediction = calculate(x, *params)
                target = torch.randn_like(prediction)
                loss = torch.nn.functional.mse_loss(prediction, target)
                grad = torch.autograd.grad(loss, [*params, x] if differentiate_input else params)
                outputs = engine.run(None, {"x": x.detach().numpy(), "target": target.numpy()})
                for value, expected in zip(outputs, [prediction, loss, *grad], strict=True):
                    self.assertEqual(value.shape, tuple(expected.shape))
                    np.testing.assert_allclose(value, expected.detach().numpy(), rtol=2e-5, atol=3e-6)

    def test_feature_reductions_and_activations(self):
        import torch
        from torch.nn import functional as f

        torch.manual_seed(43)
        x = torch.randn(3, 5, 3)
        w = torch.randn(3, 4)
        for operator, fn, attributes in (
            ("Softmax", lambda v: v.softmax(dim=2), {"axis": -1}),
            ("LogSoftmax", lambda v: v.log_softmax(dim=2), {"axis": -1}),
            ("Sigmoid", torch.sigmoid, {}), ("Tanh", torch.tanh, {}), ("Relu", torch.relu, {}),
            ("LeakyRelu", lambda v: f.leaky_relu(v, .3), {"alpha": .3}),
        ):
            with self.subTest(operator=operator):
                nodes = [h.make_node("MatMul", ["x", "head.weight"], ["logits"]),
                         h.make_node(operator, ["logits"], ["prediction"], **attributes)]
                self.verify(nodes, x, {"head.weight": w}, lambda value, weight: fn(value @ weight))

    def test_layer_normalization_with_implicit_saved_statistics(self):
        import torch
        from torch.nn import functional as f

        torch.manual_seed(2)
        nodes = [h.make_node("LayerNormalization", ["x", "w", "b"], ["prediction"], axis=-1)]
        self.verify(nodes, torch.randn(3, 5, 4), {"w": torch.randn(4), "b": torch.randn(4)},
                    lambda x, w, b: f.layer_norm(x, (4,), w, b))

    def test_embedding_gradient_accumulates_repeated_indices(self):
        import torch
        from torch.nn import functional as f

        torch.manual_seed(11)
        nodes = [h.make_node("Gather", ["w", "x"], ["prediction"], axis=0)]
        ids = torch.tensor([[2, 2, 4, 0, 0], [1, 0, 0, 7, 7], [5, 0, 4, 6, 7]], dtype=torch.int64)
        self.verify(nodes, ids, {"w": torch.randn(11, 3)}, f.embedding, differentiate_input=False)

    def test_convolution_gradients_including_strided_edges(self):
        import torch
        from torch.nn import functional as f

        torch.manual_seed(98)
        for rank, fn in enumerate((f.conv1d, f.conv2d, f.conv3d), 1):
            with self.subTest(rank=rank):
                shape = [8, 7, 6][:rank]
                kernel = [3] * rank
                nodes = [h.make_node("Conv", ["x", "w", "b"], ["prediction"], kernel_shape=kernel,
                                     strides=[2] * rank, pads=[1] * (rank * 2))]
                self.verify(nodes, torch.randn(3, 2, *shape), {"w": torch.randn(3, 2, *kernel), "b": torch.randn(3)},
                            lambda x, w, b: fn(x, w, b, stride=2, padding=1))


if __name__ == "__main__":
    unittest.main()
