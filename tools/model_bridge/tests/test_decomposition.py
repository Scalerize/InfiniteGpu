"""The retry must transform a known failing ATen overload exactly once."""

from __future__ import annotations

import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import torch
from torch.onnx._internal.exporter._errors import ConversionError

from engine import decomposition, export
from engine.contract import BridgeError
from guard_fixtures import SIMPLE, example, generate
from test_interop import capture


class DecompositionTests(unittest.TestCase):
    def setUp(self):
        scope = tempfile.TemporaryDirectory()
        self.addCleanup(scope.cleanup)
        self.root = Path(scope.name).resolve()

    def test_real_missing_dim_translation(self):
        reports = generate(self.root / "example", decomposition=True)
        self.assertEqual(len(reports), 4)
        self.assertLess(max(max(row.values()) for row in reports), 1e-5)

    def test_no_retry_when_direct_translation_succeeds(self):
        example(self.root, SIMPLE.format(body="        return x + 3"))
        with patch.object(decomposition, "retry", side_effect=AssertionError("unexpected retry")):
            proof = capture(self.root, "out")
        self.assertNotIn("decomposition", proof["capture"])

    def test_no_retry_by_text_or_resource_exception(self):
        example(self.root, SIMPLE.format(body="        return torch.repeat_interleave(x, 2)"))
        fake = ConversionError("Error when translating node %repeat_interleave aten.repeat_interleave.self_int")
        with patch.object(export, "_serialize", side_effect=fake) as invoke:
            with self.assertRaisesRegex(BridgeError, "dynamic_required"):
                capture(self.root, "text")
        self.assertEqual(invoke.call_count, 1)
        with patch.object(export, "_serialize", side_effect=MemoryError) as invoke:
            with self.assertRaises(MemoryError):
                capture(self.root, "memory")
        self.assertEqual(invoke.call_count, 1)

    def test_no_unbounded_retries(self):
        example(self.root, SIMPLE.format(body="        return torch.repeat_interleave(x, 2)"))
        original = export._serialize
        attempts = 0

        def fail_again(*args):
            nonlocal attempts
            attempts += 1
            if attempts == 1:
                return original(*args)
            raise ConversionError("second failure")

        with patch.object(export, "_serialize", side_effect=fail_again):
            with self.assertRaisesRegex(BridgeError, "dynamic_required"):
                capture(self.root, "out")
        self.assertEqual(attempts, 2)
        self.assertFalse((self.root / "out/model.onnx").exists())

    def test_mutations_randomness_and_unknown_code_are_ineligible(self):
        graph = torch.fx.Graph()
        value = graph.placeholder("x")
        node = graph.call_function(torch.ops.aten.add_.Tensor, (value, value))
        graph.output(node)
        signature = SimpleNamespace(buffers_to_mutate={}, user_inputs_to_mutate={})
        captured = SimpleNamespace(graph=graph, graph_signature=signature)
        self.assertFalse(decomposition._safe_graph(captured))
        node.target = torch.ops.aten.rand_like.default
        self.assertFalse(decomposition._safe_graph(captured))
        node.target = lambda *_: 3
        self.assertFalse(decomposition._safe_graph(captured))
        self.assertIsNone(decomposition._recipe(torch.ops.aten.view.default))
        op = torch.ops.aten.repeat_interleave.self_int
        with patch.object(torch.export, "default_decompositions", return_value={op: node.target}):
            self.assertIsNone(decomposition._recipe(op))

    def test_graph_budget_precedes_the_retry(self):
        oversized = SimpleNamespace(graph=SimpleNamespace(nodes=range(decomposition.MAX_SOURCE_NODES + 1)))
        with patch.object(decomposition, "_failed_operator", side_effect=AssertionError("budget bypass")):
            self.assertIsNone(decomposition.retry(oversized, ConversionError("failed"), None, None))


if __name__ == "__main__":
    unittest.main()
