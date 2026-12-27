"""Physical ties must agree with the program as well as a native header-only directory."""

from __future__ import annotations

import hashlib
import json
import sys
import tempfile
import unittest
from dataclasses import replace
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import torch
from torch import nn

from engine.contract import BridgeError, Limits, read_request
from engine.parameter_binding import bind_external, matches
from engine.weight_conversions import LogicalWeight
from engine.weights import inspect_source
from generation_fixtures import make_model


class SharedViewTests(unittest.TestCase):
    def setUp(self):
        working = tempfile.TemporaryDirectory()
        self.addCleanup(working.cleanup)
        root = Path(working.name).resolve()
        (root / "snapshot").mkdir()
        self.header = root / "snapshot" / "state-00000.safetensors"
        self.file = root / "request.json"
        self.module = nn.Module()
        self.module.a = nn.Parameter(torch.ones(2, 3))
        self.module.b = self.module.a

    def stage(self, state, *, metadata=None):
        # Reproduce the sender's proof from real storage views. The staged
        # directory uses disjoint logical offsets even for physical aliases.
        storage, entries, pairs = {}, {}, []
        cursor = 0
        for i, (name, tensor) in enumerate(state.items()):
            key = (tensor.data_ptr(), tensor.nbytes, tensor.dtype, tuple(tensor.shape), tensor.stride())
            anchor = storage.setdefault(key, i)
            if anchor != i:
                pairs.append([anchor, i])
            entries[name] = {"shape": list(tensor.shape), "dtype": {torch.float32: "F32", torch.int32: "I32"}[tensor.dtype],
                             "data_offsets": [cursor, cursor + tensor.nbytes]}
            cursor += tensor.nbytes
        if metadata:
            entries["__metadata__"] = metadata
        raw = json.dumps(entries).encode()
        self.header.write_bytes(len(raw).to_bytes(8, "little") + raw)
        header = {"file": self.header.name, "bytes": len(raw) + 8 + cursor}
        if pairs:
            header["sharedViews"] = {"headerSha256": hashlib.sha256(raw).hexdigest(), "pairs": pairs}
        return header

    def read(self, header, native=True):
        request = {"version": 1, "source": {"kind": "transformers", "path": "snapshot", "revision": "c" * 40,
                                            "externalWeights": [header]}}
        self.file.write_text(json.dumps(request), encoding="utf-8")
        source = read_request(self.file, None, True, native_headers=native).source
        return inspect_source(source, Limits()).external

    def test_transformer_state_dict_binds_once_for_each_real_tie(self):
        for paired in (False, True):
            with self.subTest(paired=paired):
                model = make_model(paired)
                state = model.state_dict()
                header = self.stage(state)
                self.assertGreaterEqual(len(header["sharedViews"]["pairs"]), 1)
                weights = self.read(header)
                groups = matches(model, weights)
                self.assertEqual(len(state) - len(header["sharedViews"]["pairs"]), len(groups))
                bound, _ = bind_external(model, weights)
                for anchor, index in header["sharedViews"]["pairs"]:
                    names = list(state)
                    self.assertIs(bound[names[anchor]], bound[names[index]])
                    self.assertNotIn("_view", bound[names[anchor]].value())

    def test_independent_parameters_remain_independent_even_when_storage_is_shared(self):
        weights = self.read(self.stage(self.module.state_dict()))
        self.module.b = nn.Parameter(self.module.a.detach().clone())
        bound, _ = bind_external(self.module, weights)
        self.assertIsNot(self.module.a, self.module.b)
        self.assertIsNot(bound["a"], bound["b"])

    def test_clones_metadata_and_cli_are_not_proof(self):
        header = self.stage(self.module.state_dict())
        with self.assertRaises(BridgeError):
            self.read(header, native=False)
        clone = {"a": self.module.a, "b": self.module.a.clone()}
        for metadata in (None, {"sharedViews": json.dumps(header["sharedViews"])}):
            with self.assertRaisesRegex(BridgeError, "invalid_weights"):
                matches(self.module, self.read(self.stage(clone, metadata=metadata)))

    def test_bad_indices_cycles_digest_and_payload_are_rejected(self):
        header = self.stage(self.module.state_dict())
        for pairs in ([], [[0, 0]], [[0, 1], [0, 1]], [[0, 1], [1, 2]], [[0, 2]],
                      [[False, 1]], [[0, 1.0]], [[1, 0]], [[-1, 0]], [[0, 1, 2]]):
            with self.subTest(pairs=pairs), self.assertRaises(BridgeError):
                self.read(header | {"sharedViews": header["sharedViews"] | {"pairs": pairs}})
        with self.assertRaisesRegex(BridgeError, "invalid_weights"):
            self.read(header | {"sharedViews": header["sharedViews"] | {"headerSha256": "0" * 64}})
        raw = self.header.read_bytes()
        self.header.write_bytes(raw + bytes(header["bytes"] - len(raw)))
        with self.assertRaisesRegex(BridgeError, "invalid_weights"):
            self.read(header)

    def test_reject_different_headers_layout_dtype_and_conversion(self):
        header = self.stage(self.module.state_dict())
        weights = self.read(header)
        other = self.read(header)
        right = weights["b"]
        for invalid in (other["b"], replace(right, file="other.safetensors"), replace(right, shape=(3, 2)),
                        replace(right, dtype="int32"), LogicalWeight("b", right.shape, right.dtype, right.bytes, None)):
            with self.assertRaisesRegex(BridgeError, "invalid_weights"):
                matches(self.module, weights | {"b": invalid})
        for b in (self.module.a.view(3, 2), self.module.a.int()):
            changed = self.stage({"a": self.module.a, "b": b})
            changed["sharedViews"] = {"headerSha256": hashlib.sha256(self.header.read_bytes()[8:]).hexdigest(),
                                      "pairs": [[0, 1]]}
            with self.assertRaisesRegex(BridgeError, "invalid_weights"):
                self.read(changed)


if __name__ == "__main__":
    unittest.main()
