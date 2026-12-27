"""Shape requirements that a serialized data graph cannot silently discard."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import numpy as np
import torch

from engine.contract import BridgeError, Dimension, Limits, TensorInput
from engine.export_guards import checked_assertions, verify
from engine.structured_inputs import Relation
from engine.tensors import trace_inputs
from fixtures import save
from guard_fixtures import SIMPLE, example, generate
from interop import compare, session
from test_interop import capture, eager_values


class GuardTests(unittest.TestCase):
    def setUp(self):
        scope = tempfile.TemporaryDirectory()
        self.addCleanup(scope.cleanup)
        self.root = Path(scope.name).resolve()

    def simple(self, body, columns=2):
        example(self.root, SIMPLE.format(body=body), columns=columns)
        return capture(self.root, "out")

    def test_exact_singleton_with_two_outputs_and_trainable_state(self):
        reports = generate(self.root / "example")
        self.assertEqual(len(reports), 4)
        self.assertLess(max(max(row.values()) for row in reports), 1e-5)

    def test_python_singleton_branch_is_not_erased_by_the_conventional_floor(self):
        # The unguarded torch.export result for sample [3,2] advertises [1,8]
        # but returns -21 rather than +11 on a zero row in the pinned build.
        proof = self.simple("        if x.shape[0] == 1: return x + 11\n        return x - 21")
        self.assertEqual(proof["capture"]["guards"]["singleton"]["symbol"], "rows")
        engine, _ = session(self.root / "out")
        for rows in range(1, 9):
            x = np.zeros((rows, 2), dtype=np.float32)
            compare(engine, {"x": x}, {"scores": x + (11 if rows == 1 else -21)})

    def test_ordinary_axis_needs_no_second_profile(self):
        proof = self.simple("        if x.shape[0] > 8: return x * 2\n        return x + 1")
        self.assertNotIn("singleton", proof["capture"]["guards"])
        self.assertNotIn("If", proof["graph"]["operators"])

    def test_integer_truth_uses_the_same_domain_as_an_explicit_comparison(self):
        proof = self.simple("        if x.shape[0] - 1: return x - 1\n        return x + 1")
        self.assertEqual(proof["capture"]["guards"]["singleton"]["symbol"], "rows")
        engine, _ = session(self.root / "out")
        for rows in (1, 2, 8):
            x = np.zeros((rows, 2), dtype=np.float32)
            compare(engine, {"x": x}, {"scores": x + (1 if rows == 1 else -1)})

    def test_explicit_nonunit_squeeze_is_an_identity(self):
        proof = self.simple("        return x.squeeze(-1) + 2")
        self.assertNotIn("singleton", proof["capture"]["guards"])
        self.assertNotIn("Squeeze", proof["graph"]["operators"])
        engine, _ = session(self.root / "out")
        for rows in (1, 2, 8):
            x = np.arange(rows * 2, dtype=np.float32).reshape(rows, 2)
            compare(engine, {"x": x}, {"scores": x + 2})

    def test_squeeze_tuple_removes_only_the_selected_unit_axes(self):
        body = "        return x[:, None, None, :].squeeze((1, 2, -1)) + 1"
        proof = self.simple(body)
        self.assertNotIn("singleton", proof["capture"]["guards"])
        engine, _ = session(self.root / "out")
        for rows in (1, 3, 8):
            x = np.arange(rows * 2, dtype=np.float32).reshape(rows, 2)
            compare(engine, {"x": x}, {"scores": x + 1})

    def test_variable_squeeze_rank_rejected_before_billing(self):
        for index, expression in enumerate(("x.squeeze()", "x.squeeze(0)")):
            directory = self.root / str(index)
            example(directory, SIMPLE.format(body=f"        return {expression}"))
            with self.subTest(expression=expression), self.assertRaisesRegex(BridgeError, "unsupported_guard"):
                capture(directory, "out")
            self.assertFalse((directory / "out/model.onnx").exists())

    def test_squeeze_preserves_a_scalar_result_in_both_profiles(self):
        proof = self.simple("        return x.squeeze(0).sum()")
        self.assertIn("singleton", proof["capture"]["guards"])
        engine, _ = session(self.root / "out")
        for rows in (1, 2, 8):
            x = np.arange(rows * 2, dtype=np.float32).reshape(rows, 2)
            compare(engine, {"x": x}, {"scores": x.sum()})

    def test_select_requires_valid_indices_throughout_the_domain(self):
        for index in (1, -2):
            directory = self.root / str(index)
            example(directory, SIMPLE.format(body=f"        return x[{index}]"))
            with self.subTest(index=index), self.assertRaisesRegex(BridgeError, "unsupported_guard"):
                capture(directory, "out")
            self.assertFalse((directory / "out/model.onnx").exists())

    def test_narrowed_select_profile_is_checked_independently(self):
        proof = self.simple("        if x.shape[0] == 1: return x[0]\n        return x[1]")
        self.assertIn("singleton", proof["capture"]["guards"])
        engine, _ = session(self.root / "out")
        for rows in (1, 2, 8):
            x = np.arange(rows * 2, dtype=np.float32).reshape(rows, 2)
            compare(engine, {"x": x}, {"scores": x[min(rows - 1, 1)]})

    def test_select_with_declared_minimum_and_relative_index(self):
        example(self.root, SIMPLE.format(body="        return x[1] + x[x.size(0)-1]"))
        path = self.root / "request.json"
        request = json.loads(path.read_text())
        request["dimensions"]["rows"]["min"] = 2
        save(path, request)
        proof = capture(self.root, "out")
        self.assertNotIn("singleton", proof["capture"]["guards"])
        engine, _ = session(self.root / "out")
        for rows in (2, 3, 8):
            x = np.arange(rows * 2, dtype=np.float32).reshape(rows, 2)
            compare(engine, {"x": x}, {"scores": x[1] + x[-1]})

    def test_singleton_examples_remain_publicly_dynamic_and_eager_runs_are_unchanged(self):
        x = np.array([[0.5, 1.75]], dtype=np.float32)
        code = SIMPLE.format(body="        if x.shape[0] == 1: return x + 3\n        return x * 2")
        for file in ("x.npy", None):
            directory = self.root / ("concrete" if file else "synthetic")
            example(directory, code, file=file)
            if file:
                np.save(directory / file, x, allow_pickle=False)
                eager = capture(directory, "eager", exporting=False)
                np.testing.assert_array_equal(eager_values(directory, "eager", eager)["scores"], x + 3)
            else:
                path = directory / "request.json"
                request = json.loads(path.read_text())
                request["dimensions"]["rows"]["example"] = 1
                save(path, request)
            proof = capture(directory, "out")
            self.assertEqual(proof["inputs"][0]["shape"], ["rows", 2])
            self.assertIn("singleton", proof["capture"]["guards"])
            engine, _ = session(directory / "out")
            for rows in (1, 2, 8):
                values = np.repeat(x, rows, axis=0)
                compare(engine, {"x": values}, {"scores": values + 3 if rows == 1 else values * 2})

    def test_representative_preserves_affine_axes_original_prefix_and_gradients(self):
        spec = TensorInput("x", "float32", ("rows", "extent", "rows"))
        request = SimpleNamespace(inputs=(spec,), relations={"extent": Relation("rows", 2, 1)},
                                  dimensions={"rows": Dimension(1, 8, 1), "extent": Dimension(3, 17, 3)})
        x = torch.arange(3, dtype=torch.float32).view(1, 3, 1).requires_grad_()
        y, = trace_inputs(request, (x,), Limits())
        torch.testing.assert_close(y, x.repeat(2, 2, 2)[:, :5])
        torch.testing.assert_close(y[:1, :3, :1], x)
        self.assertTrue(y.requires_grad and y.is_leaf and y.is_contiguous())
        self.assertEqual(x.shape, (1, 3, 1))

    def test_trace_buffers_share_the_original_input_budget(self):
        request = SimpleNamespace(inputs=(TensorInput("x", "float32", ("rows", 100_000)),),
                                  dimensions={"rows": Dimension(1, 8, 1)}, relations={})
        with self.assertRaisesRegex(BridgeError, "limit_exceeded"):
            trace_inputs(request, (torch.ones(1, 100_000),), Limits(input_mib=1))

    def test_ambiguous_independent_specializations_are_rejected(self):
        with self.assertRaisesRegex(BridgeError, "unsupported_guard"):
            self.simple("        if x.shape[0] == 1 or x.shape[1] == 1: return x + 2\n"
                        "        return x - 1", "width")
        self.assertFalse((self.root / "out/model.onnx").exists())

    def test_incompatible_return_is_rejected(self):
        with self.assertRaisesRegex(BridgeError, "unsupported_guard"):
            self.simple("        if x.shape[0] == 1: return x[0]\n        return x - 1")

    def test_range_evidence_covers_declared_boundaries(self):
        from torch.utils._sympy.value_ranges import ValueRanges

        class Add(torch.nn.Module):
            def forward(self, x):
                return x + 3

        exported = torch.export.export(Add(), (torch.zeros(3, 2),),
                                       dynamic_shapes=({0: torch.export.Dim("rows", min=1, max=8)},), strict=True)
        request = SimpleNamespace(dimensions={"rows": Dimension(1, 8, 3)}, relations={})
        ports = [TensorInput("x", "float32", ("rows", 2)).value()]
        key, = exported.range_constraints
        exported.range_constraints[key] = ValueRanges(2, 8)
        self.assertEqual(verify(exported, request, ports, []).singleton, "rows")
        for limits in (ValueRanges(3, 8), ValueRanges(1, 7)):
            exported.range_constraints[key] = limits
            with self.assertRaisesRegex(BridgeError, "unsupported_guard"):
                verify(exported, request, ports, [])

    def test_runtime_assertions_are_not_blindly_erased(self):
        graph = torch.fx.Graph()
        value = graph.placeholder("x")
        value.meta["val"] = torch.zeros(3, 2)
        op = graph.call_function(torch.ops.aten._assert_tensor_metadata.default, args=(value,),
                                 kwargs={"dtype": torch.float32})
        graph.output(value)
        program = SimpleNamespace(graph_module=torch.fx.GraphModule({}, graph))
        self.assertEqual(checked_assertions(program), 1)
        op.kwargs = {"dtype": torch.int64}
        with self.assertRaisesRegex(BridgeError, "unsupported_guard"):
            checked_assertions(program)
        op.target = torch.ops.aten._assert_scalar.default
        with self.assertRaisesRegex(BridgeError, "unsupported_guard"):
            checked_assertions(program)


if __name__ == "__main__":
    unittest.main()
