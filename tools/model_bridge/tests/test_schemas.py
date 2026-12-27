"""Wire-format tests. No PyTorch or ONNX import is required to read schemas."""

from __future__ import annotations

import gzip
import json
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]


class SchemaTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        payload = (HERE / "schemas-v1.json.gz").read_bytes()
        cls.document = json.loads(gzip.decompress(payload))
        cls.schemas = {(s["domain"], s["name"], s["overload"], s["since"]): s
                       for s in cls.document["operators"]}

    def test_inventory_keys_have_no_execution_assertion(self):
        self.assertEqual(1, self.document["version"])
        self.assertEqual({"onnx": "1.21.0", "torch": "2.10.0+cpu"}, self.document["sources"])
        self.assertEqual(len(self.schemas), len(self.document["operators"]))
        self.assertEqual(635, sum(s["dialect"] == "onnx" for s in self.schemas.values()))
        self.assertEqual(3835, sum(s["dialect"] == "aten" for s in self.schemas.values()))
        for schema in self.schemas.values():
            self.assertTrue({"supported", "provider", "kernel", "executable"}.isdisjoint(schema))
            if schema["dialect"] == "aten":
                self.assertIsNone(schema["since"])
                ports = schema["inputs"] + schema["attributes"]
                self.assertEqual(list(range(len(ports))), sorted(p["position"] for p in ports))
            else:
                self.assertGreater(schema["since"], 0)

    def test_onnx_version_history_optional_variadic_and_attributes(self):
        conv = self.schemas["", "Conv", "", 11]
        self.assertEqual("optional", conv["inputs"][2]["option"])
        group = next(a for a in conv["attributes"] if a["name"] == "group")
        self.assertEqual(("INT", False, True, "1"),
                         (group["type"], group["required"], group["hasDefault"], group["default"]))
        self.assertIn("tensor(float)", conv["types"]["T"])
        concat = self.schemas["", "Concat", "", 13]["inputs"][0]
        self.assertEqual(("variadic", 1), (concat["option"], concat["minArity"]))
        self.assertEqual("variadic", self.schemas["", "Split", "", 18]["outputs"][0]["option"])
        self.assertEqual(1, len(self.schemas["", "Split", "", 11]["inputs"]))
        self.assertEqual(2, len(self.schemas["", "Split", "", 13]["inputs"]))

    def test_aten_overload_defaults_aliases_and_out_parameters(self):
        add = self.schemas["aten", "add", "Tensor", None]
        self.assertFalse(add["mutable"])
        self.assertEqual(["self", "other"], [v["name"] for v in add["inputs"]])
        (alpha,) = add["attributes"]
        self.assertEqual((2, True, "1"), (alpha["position"], alpha["keywordOnly"], alpha["default"]))
        inplace = self.schemas["aten", "add_", "Tensor", None]
        self.assertTrue(inplace["mutable"])
        self.assertTrue(inplace["inputs"][0]["alias"]["write"])
        self.assertEqual(inplace["inputs"][0]["alias"], inplace["outputs"][0]["alias"])
        view = self.schemas["aten", "view", "", None]
        self.assertFalse(view["mutable"])
        self.assertEqual(["a"], view["outputs"][0]["alias"]["before"])
        tensor = self.schemas["aten", "linear", "", None]["inputs"][-1]
        self.assertTrue(tensor["nullable"])
        self.assertEqual("optional", tensor["option"])
        self.assertTrue(self.schemas["aten", "add", "out", None]["inputs"][-1]["out"])
        split = self.schemas["aten", "split", "Tensor", None]
        self.assertTrue(split["outputs"][0]["list"])
        self.assertIn("Tensor(a)[]", split["signature"])


if __name__ == "__main__":
    unittest.main()
