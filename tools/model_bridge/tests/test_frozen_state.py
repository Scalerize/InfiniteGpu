"""Structured rejection tests for external ONNX training without loading torch."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from dataclasses import replace
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(HERE))

import numpy as np
import onnx
from onnx import TensorProto as T, helper as h
from safetensors.numpy import save_file

from engine.contract import BridgeError, Frozen, hashed
from engine.frozen_contract import SELECTION, TRAINABLE, read_selection
from engine.frozen_state import Checkpoint, compute_weight
from engine.frozen_training import detach, private_inputs
from engine.onnx_graph import _external
from engine.onnx_lowering import StandardOps
from engine.training_runtime import session_options
from engine.weights import Snapshot, Weight


def _graph():
    ports = [h.make_tensor_value_info(name, T.FLOAT, dims) for name, dims in (
        ("x", ["batch", 2]), ("raw.hidden", [2]), ("raw.head", [2, 2]), ("raw.bias", [2]),
    )]
    nodes = [
        h.make_node("Mul", ["x", "raw.hidden"], ["features"]),
        h.make_node("Gemm", ["features", "raw.head", "raw.bias"], ["logits"], transB=1),
    ]
    outputs = [h.make_tensor_value_info("logits", T.FLOAT, ["batch", 2])]
    return h.make_model(h.make_graph(nodes, "external", ports, outputs), ir_version=10,
                        opset_imports=[h.make_opsetid("", 18)])


def _checkpoint():
    weights = [
        Weight("raw.hidden", "state-00000.safetensors", 256, 4, "float16", (2,)),
        Weight("raw.head", "state-00000.safetensors", 260, 8, "bfloat16", (2, 2)),
        Weight("raw.bias", "state-00000.safetensors", 268, 8, "float32", (2,)),
    ]
    physical = {w.name: w for w in weights}
    snapshot = Snapshot("7" * 64, physical, 256)
    bindings = {k: replace(v, bytes=v.bytes * 2, dtype="float32") if v.dtype != "float32" else v
                for k, v in physical.items()}
    logical = {"hidden": bindings["raw.hidden"], "head.weight": bindings["raw.head"], "head.bias": bindings["raw.bias"]}
    return Checkpoint.resolve(snapshot, bindings, logical, set(logical))


class FrozenStateTests(unittest.TestCase):
    def setUp(self):
        scope = tempfile.TemporaryDirectory()
        self.addCleanup(scope.cleanup)
        self.root = Path(scope.name)
        self.source = _checkpoint()
        self.model = _graph()
        self.mutable = ("head.weight", "head.bias")
        self.request = Frozen("automatic")
        self.proof = {"source": {"sha256": self.source.fingerprint, "revision": "4" * 40}}
        self.receipt = self.root / SELECTION
        self.payload = self.root / TRAINABLE
        self.weights = {"head.weight": np.eye(2, dtype=np.float32), "head.bias": np.zeros(2, dtype=np.float32)}

    def select(self):
        original = self.model.SerializeToString()
        result = self.source.prepare(self.model.graph, self.request, self.mutable, self.root, self.proof)
        self.assertIsNone(result)
        self.assertEqual(self.model.SerializeToString(), original)
        self.assertNotIn("_frozen", self.proof)
        self.request = replace(self.request, receipt=self.receipt, state=self.payload)
        return read_selection(self.receipt)

    def bind(self, state=None):
        save_file(state if state is not None else self.weights, self.payload)
        return self.source.prepare(self.model.graph, self.request, self.mutable, self.root, self.proof)

    def test_only_selected_values_are_materialized(self):
        source = self.select()
        external = self.bind()
        self.assertEqual([p["name"] for p in source["parameters"]], ["raw.head", "raw.bias"])
        self.assertEqual([p["parameter"] for p in source["parameters"]], list(self.mutable))
        self.assertEqual(list(external), ["raw.hidden"])
        self.assertEqual(self.proof["_frozen"]["trainableSha256"], hashed(self.payload))
        self.assertEqual(self.proof["_frozen"]["computeDtype"], "float32")
        self.assertEqual([p.name for p in self.model.graph.input], ["x", "raw.hidden"])
        self.assertEqual(self.model.graph.input[-1].type.tensor_type.elem_type, T.FLOAT16)
        self.assertEqual(self.model.graph.node[0].op_type, "Cast")
        self.assertEqual([p.name for p in self.model.graph.node[-1].attribute], ["transB"])
        self.assertEqual(list(self.model.graph.node[-1].input)[1:], list(self.mutable))
        self.assertEqual({i.name for i in self.model.graph.initializer}, set(self.mutable))
        onnx.checker.check_model(self.model, full_check=True)

    def test_changed_keys_size_shape_storage_or_nonfinite_payload(self):
        self.select()
        for bad in (
            {"head.bias": self.weights["head.bias"]},
            self.weights | {"extra": self.weights["head.bias"]},
            self.weights | {"head.bias": np.zeros((2, 1), dtype=np.float32)},
            self.weights | {"head.weight": np.eye(2, dtype=np.float16)},
            self.weights | {"head.bias": np.array([0, np.nan], dtype=np.float32)},
            self.weights | {"head.bias": np.array([-np.inf, 0], dtype=np.float32)},
        ):
            with self.subTest(fields=sorted(bad)), self.assertRaisesRegex(BridgeError, "invalid_weights"):
                self.bind(bad)

    def test_recomputed_selection_rejects_rebinding(self):
        source = self.select()
        for changed in (
            source | {"sourceSha256": "c" * 64},
            source | {"parameters": list(reversed(source["parameters"]))},
            source | {"parameters": [v | {"file": "state-00001.safetensors"} for v in source["parameters"]]},
        ):
            self.receipt.write_text(json.dumps(changed))
            with self.assertRaisesRegex(BridgeError, "invalid_training"):
                self.bind()

    def test_unavailable_or_non_frozen_subset_not_admitted(self):
        for chosen in ((), ("no-such-key",), ("hidden", *self.mutable)):
            with self.subTest(chosen=chosen), self.assertRaises(BridgeError):
                self.source.prepare(self.model.graph, self.request, chosen, self.root, self.proof)

    def test_virtual_cast_does_not_change_physical_binding(self):
        stored = self.source.physical["raw.head"]
        virtual = compute_weight(stored)
        self.assertEqual(virtual, replace(stored, bytes=16, dtype="float32"))
        with self.assertRaisesRegex(BridgeError, "invalid_training"):
            compute_weight(replace(stored, dtype="float64"))
        snapshot = Snapshot("7" * 64, {stored.name: stored}, 256)
        for forged in (replace(virtual, offset=0), replace(virtual, bytes=8), replace(virtual, shape=(4,))):
            with self.assertRaisesRegex(BridgeError, "invalid_weights"):
                Checkpoint.resolve(snapshot, {"typed": forged}, {"head": forged}, {"head"})

    def test_wide_tensor_starts_at_its_first_consumer(self):
        graph = self.model.graph
        graph.node[0].input[0] = "copy"
        graph.node.insert(0, h.make_node("Identity", ["x"], ["copy"]))
        self.select()
        self.bind()
        self.assertEqual([n.op_type for n in graph.node], ["Identity", "Cast", "Mul", "Gemm"])
        onnx.checker.check_model(self.model, full_check=True)

    def test_terminal_detachment_checks_exact_external_record(self):
        self.select()
        graph = self.model.graph
        external = self.bind()
        self.proof["externalWeights"] = _external(graph, external)
        params = self.proof["_frozen"]
        self.proof["externalWeights"][0]["offset"] += 1
        with self.assertRaisesRegex(BridgeError, "invalid_training"):
            detach(self.model, self.proof, params, "x")
        self.proof["externalWeights"][0]["offset"] -= 1
        detach(self.model, self.proof, params, "x")
        self.assertEqual(params["ports"], [{"name": "ig_frozen_00000", "weight": "raw.hidden"}])
        self.assertEqual(graph.input[0].name, "ig_frozen_00000")
        self.assertEqual(graph.input[0].type.tensor_type.elem_type, T.FLOAT16)
        self.assertTrue(all(not t.external_data for t in graph.initializer))
        self.assertEqual(len(self.model.metadata_props), 3)
        onnx.checker.check_model(self.model, full_check=True)

    def test_private_aliases_must_be_unambiguous_and_consumed(self):
        self.select()
        graph = self.model.graph
        _external(graph, self.bind())
        with self.assertRaisesRegex(BridgeError, "invalid_training"):
            private_inputs(graph, ["raw.hidden", "raw.hidden"], "x")
        with self.assertRaisesRegex(BridgeError, "invalid_training"):
            private_inputs(graph, ["missing"], "x")
        with self.assertRaisesRegex(BridgeError, "invalid_training"):
            private_inputs(graph, ["raw.hidden"], "missing")
        graph.input[0].name = "ig_frozen_00000"
        with self.assertRaisesRegex(BridgeError, "invalid_training"):
            private_inputs(graph, ["raw.hidden"], "ig_frozen_00000")


class GatherGradientTests(unittest.TestCase):
    def test_scatter_add_over_scalar_vector_and_matrix_selection(self):
        import onnxruntime as rt

        shape = (2, 3, 4)
        for axis, raw in ((0, [0, 0, 1]), (1, 0), (1, [1, 0, 1]), (-1, [[3, 0], [1, 3]])):
            with self.subTest(axis=axis, raw=raw):
                position = axis % len(shape)
                indices = np.asarray(raw, dtype=np.int64)
                size = shape[:position] + indices.shape + shape[position + 1:]
                updates = np.arange(np.prod(size), dtype=np.float32).reshape(size)
                expected = np.zeros(shape, dtype=np.float32)
                prefix = (slice(None),) * position
                for index in np.ndindex(indices.shape):
                    expected[prefix + (int(indices[index]),)] += updates[prefix + index]
                graph = h.make_graph([
                    h.make_node("Shape", ["x"], ["shape"]),
                    h.make_node("GatherGrad", ["shape", "indices", "dy"], ["dx"],
                                axis=axis, domain="com.microsoft"),
                ], "select", [
                    h.make_tensor_value_info("x", T.FLOAT, shape),
                    h.make_tensor_value_info("indices", T.INT64, indices.shape),
                    h.make_tensor_value_info("dy", T.FLOAT, size),
                ], [h.make_tensor_value_info("dx", T.FLOAT, shape)])
                StandardOps(graph).lower(graph)
                model = h.make_model(graph, ir_version=10, opset_imports=[h.make_opsetid("", 18)])
                onnx.checker.check_model(model, full_check=True)
                session = rt.InferenceSession(model.SerializeToString(), session_options(rt),
                                              providers=["CPUExecutionProvider"])
                actual, = session.run(None, {"x": expected, "indices": indices, "dy": updates})
                np.testing.assert_array_equal(actual, expected)


if __name__ == "__main__":
    unittest.main()
