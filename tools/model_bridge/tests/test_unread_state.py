"""Only unused, independently declared parameters may be absent from an inference checkpoint."""

from __future__ import annotations

import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import torch
from torch import nn

from engine.contract import BridgeError
from engine.parameter_binding import bind_external, matches
from engine.unread_state import prove_unread
from engine.weights import Weight


class ProjectionPair(nn.Module):
    def __init__(self, use_auxiliary=False):
        super().__init__()
        self.inner = nn.ModuleDict({"main": nn.Linear(3, 5), "auxiliary": nn.Linear(3, 5)})
        self.use_auxiliary = use_auxiliary

    def forward(self, x):
        y = self.inner["main"](x)
        alternative = self.inner["auxiliary"](x).tanh()
        return y + alternative if self.use_auxiliary else y


class UnreadStateTests(unittest.TestCase):
    def setUp(self):
        self.model = ProjectionPair().eval()
        self.parameters = frozenset({"auxiliary.weight", "auxiliary.bias"})
        self.main = {name: Weight(name, "storage", 8, t.nbytes, "float32", tuple(t.shape))
                     for name, t in self.model.inner.state_dict().items() if name not in self.parameters}

    def capture(self):
        return torch.export.export(self.model, (torch.ones(2, 3),), strict=True)

    def test_dead_branch_is_removed_and_placeholder_retained_for_audit(self):
        captured = self.capture()
        proof = prove_unread(captured, self.parameters, False)
        self.assertEqual(self.parameters, {p["name"] for p in proof["parameters"]})
        placeholders = {node.name: node for node in captured.graph.nodes if node.op == "placeholder"}
        for item in proof["parameters"]:
            self.assertFalse(placeholders[item["node"]].users)
        self.assertEqual(sum(node.target == torch.ops.aten.linear.default for node in captured.graph.nodes), 1)

    def test_required_weight_training_and_unresolved_names_are_rejected(self):
        self.model.use_auxiliary = True
        with self.assertRaises(BridgeError):
            prove_unread(self.capture(), self.parameters, False)
        self.model.use_auxiliary = False
        for keys, training in [(self.parameters, True), ({"main.weight"}, False), ({"unknown"}, False)]:
            with self.assertRaises(BridgeError):
                prove_unread(self.capture(), frozenset(keys), training)

    def test_strict_binding_remains_default_and_no_missing_data_is_synthesized(self):
        with self.assertRaises(BridgeError):
            bind_external(self.model.inner, self.main)
        pending = set()
        bound, _ = bind_external(self.model.inner, self.main, pending=pending)
        self.assertEqual(pending, self.parameters)
        self.assertEqual(bound, self.main)

    def test_no_guessing_for_aliases_buffers_or_wrong_shapes(self):
        self.model.inner["auxiliary"].weight = self.model.inner["auxiliary"].bias
        with self.assertRaises(BridgeError):
            matches(self.model.inner, self.main, allow_unread=True)
        layer = nn.Linear(3, 5)
        layer.register_buffer("offset", torch.ones(5))
        with self.assertRaises(BridgeError):
            matches(layer, {}, allow_unread=True)
        model = ProjectionPair()
        with self.assertRaises(BridgeError):
            matches(model.inner, self.main | {"auxiliary.bias": self.main["main.weight"]}, allow_unread=True)


if __name__ == "__main__":
    unittest.main()
