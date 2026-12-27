"""Numerical parity for independent axes, related axes and explicit decoder state."""

from __future__ import annotations

import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace

sys.path.insert(0, str(Path(__file__).resolve().parent))

from structured_fixtures import check_decoder, generate
from engine.contract import Dimension, TensorInput
from engine.export import _axes
from engine.structured_inputs import Relation


class StructuredModelTests(unittest.TestCase):
    def test_reserved_math_names_remain_ordinary_axes(self):
        for symbol in ("N", "E", "I", "S", "sin", "True"):
            request = SimpleNamespace(
                dimensions={symbol: Dimension(1, 8, 3), "related": Dimension(3, 17, 7)},
                relations={"related": Relation(symbol, 2, 1)},
                inputs=(TensorInput("x", "float32", (symbol, "related")),))
            axes, = _axes(SimpleNamespace(request=request))
            self.assertNotEqual(axes[0].__name__, symbol)
            self.assertEqual((axes[1].min, axes[1].max), (3, 17))

    def exercise(self, name, count):
        with tempfile.TemporaryDirectory() as working:
            reports = generate(Path(working).resolve(), name)
            self.assertEqual(len(reports), count)
            self.assertEqual(len({tuple(case["size"]) for case in reports}), count)
            self.assertLess(max(max(case["errors"].values()) for case in reports), 2e-5)

    def test_graph(self):
        self.exercise("tree-graph", 5)

    def test_related_steps(self):
        self.exercise("tree-affine", 4)

    def test_static_cache(self):
        self.exercise("cache-static", 8)

    def test_dynamic_cache(self):
        self.exercise("cache-dynamic", 8)

    def test_tied_decoder_with_fused_projections(self):
        import torch
        from transformers import GPT2Config, GPT2LMHeadModel

        # Same signature with a different attention implementation. This
        # decoder uses a fused projection and tied input/output embeddings.
        config = GPT2Config(vocab_size=31, n_positions=32, n_embd=8, n_layer=2, n_head=2,
                            bos_token_id=1, eos_token_id=2, pad_token_id=0)
        config._attn_implementation = "eager"
        torch.manual_seed(321)
        model = GPT2LMHeadModel(config).eval()
        for kind in ("dynamic", "static"):
            with self.subTest(kind=kind), tempfile.TemporaryDirectory() as working:
                reports = check_decoder(Path(working).resolve(), kind, model)
                self.assertEqual(len(reports), 8)
                self.assertLess(max(max(step["errors"].values()) for step in reports), 2e-5)


if __name__ == "__main__":
    unittest.main()
