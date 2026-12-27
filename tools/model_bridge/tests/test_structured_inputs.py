"""Verify structure and dimension declarations without importing PyTorch."""

from __future__ import annotations

import copy
import hashlib
import json
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(HERE))

from engine.contract import BridgeError, read_request
from engine.structured_inputs import arguments, bind_relations


class StructuredInputsTests(unittest.TestCase):
    def setUp(self):
        scope = tempfile.TemporaryDirectory()
        self.addCleanup(scope.cleanup)
        self.root = Path(scope.name).resolve()
        source = b"raise AssertionError('contract parsing must not execute this file')"
        (self.root / "model.py").write_bytes(source)
        self.trust = hashlib.sha256(source).hexdigest()
        self.payload = {
            "version": 1, "source": {"kind": "module", "path": "model.py"},
            "inputs": [{"name": "x", "shape": ["steps", 3], "dtype": "float32"},
                       {"name": "y", "shape": ["span", 3], "dtype": "float32"},
                       {"name": "z", "shape": ["tail", 3], "dtype": "float32"}],
            "inputTree": {"record": {"dict": {"features": "x", "state": {"tuple": ["y", {"list": ["z"]}]}}}},
            "dimensions": {"steps": {"min": 2, "max": 8, "example": 4},
                           "span": {"min": 5, "max": 17},
                           "tail": {"min": 1, "max": 7}},
            "relations": {"span": {"base": "steps", "scale": 2, "offset": 1},
                          "tail": {"base": "steps", "scale": 1, "offset": -1}},
            "constants": {"option": True}, "outputs": ["scores"],
        }

    def request(self, **changed):
        file = self.root / "request.json"
        file.write_text(json.dumps(self.payload | changed))
        return read_request(file, self.trust, True)

    def test_keywords_and_positional_preserve_structure(self):
        values = {"x": object(), "y": object(), "z": object()}
        record = {"features": values["x"], "state": (values["y"], [values["z"]])}
        keys = self.request()
        self.assertEqual(arguments(keys.input_tree, values), ((), {"record": record}))
        positional = self.request(positional=True, inputTree=[self.payload["inputTree"]["record"]])
        self.assertEqual(arguments(positional.input_tree, values), ((record,), {}))

    def test_every_leaf_has_exactly_one_binding(self):
        for tree in ([], {}, {"unexpected": True}, {"same": {"list": ["x", "x", "y"]}},
                     {"missing": {"tuple": ["x", "y"]}}, {"extra": {"list": ["x", "y", "z", "new"]}},
                     {"option": {"tuple": ["x", "y", "z"]}}, {"payload": {"type": "some.Class", "tuple": []}},
                     {"args": {"dict": {"nested.key": "x", "a": "y", "b": "z"}}},
                     {"data": {"dict": {"x": "x", "y": {"list": []}, "z": "z"}}}):
            with self.subTest(tree=tree), self.assertRaises(BridgeError):
                self.request(inputTree=tree)
        with self.assertRaises(BridgeError):
            self.request(positional=True)

    def test_depth_and_node_caps(self):
        value = "x"
        for _ in range(7):
            value = {"tuple": [value]}
        self.request(inputTree={"x": value, "y": "y", "z": "z"})
        with self.assertRaisesRegex(BridgeError, "limit_exceeded"):
            self.request(inputTree={"x": {"tuple": [value]}, "y": "y", "z": "z"})
        inputs = [{"name": f"v{i}", "shape": [2], "dtype": "bool"} for i in range(128)]
        self.payload.pop("relations")
        forest = {entry["name"]: {"list": [entry["name"]]} for entry in inputs}
        self.request(inputTree=forest, dimensions={}, inputs=inputs)
        forest["v0"] = {"tuple": [forest["v0"]]}
        with self.assertRaisesRegex(BridgeError, "limit_exceeded"):
            self.request(inputTree=forest, dimensions={}, inputs=inputs)

    def test_shared_base_and_reverse_binding(self):
        request = self.request()
        self.assertEqual(request.dimensions["span"].example, 9)
        self.assertEqual(request.dimensions["tail"].example, 3)
        expected = {"steps": 6, "span": 13, "tail": 5}
        for key in expected:
            actual = {key: expected[key]}
            bind_relations(request.relations, request.dimensions, actual)
            self.assertEqual(actual, expected)
        for actual in ({"span": 7, "steps": 2}, {"span": 12}, {"span": 21}, {"tail": 3, "span": 11}):
            with self.subTest(actual=actual), self.assertRaisesRegex(BridgeError, "shape_mismatch"):
                bind_relations(request.relations, request.dimensions, actual)

    def test_finite_integer_constraints_only(self):
        for change in ({"base": "tail"}, {"base": "span"}, {"base": "unknown"}, {"scale": 0}, {"scale": 65537},
                       {"scale": True}, {"scale": -2}, {"offset": 1.0}, {"offset": 0}, {"offset": 2**31},
                       {"function": "x+1"}):
            rules = copy.deepcopy(self.payload["relations"])
            rules["span"].update(change)
            with self.subTest(change=change), self.assertRaises(BridgeError):
                self.request(relations=rules)
        for key, value in (("example", 11), ("min", 6), ("max", 18)):
            shapes = copy.deepcopy(self.payload["dimensions"])
            shapes["span"][key] = value
            with self.subTest(key=key), self.assertRaises(BridgeError):
                self.request(dimensions=shapes)


if __name__ == "__main__":
    unittest.main()
