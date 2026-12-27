"""Verify the frozen-weight handshake without importing native ML libraries."""

from __future__ import annotations

import copy
import hashlib
import json
import struct
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from desktop import Launch, _authorize
from engine.contract import BridgeError, Limits, read_request
from engine.frozen_contract import (
    SELECTION, TRAINABLE, read_selection, selecting, selection, validate_selection, write_selection,
)
from engine.weights import inspect_source
from frozen_source import APPROVAL, CODE


class FrozenContractTests(unittest.TestCase):
    def setUp(self):
        scope = tempfile.TemporaryDirectory()
        self.addCleanup(scope.cleanup)
        self.root = Path(scope.name).resolve()
        source = self.root / "snapshot"
        source.mkdir()
        (source / "config.json").write_bytes(b'{"model_type":"bert"}')
        header = b'{"weight":{"dtype":"BF16","data_offsets":[0,8],"shape":[2,2]}}'
        self.file = source / "state-00000.safetensors"
        self.file.write_bytes(struct.pack("<Q", len(header)) + header)
        self.binding = {"parameter": "classifier.weight", "file": self.file.name, "name": "weight"}
        self.payload = {
            "version": 1,
            "source": {"kind": "transformers", "path": "snapshot", "revision": "c" * 40,
                       "externalWeights": [{"file": self.file.name, "bytes": self.file.stat().st_size + 8}]},
            "training": {"artifacts": "sgd", "frozen": {"version": 1, "selection": "automatic"},
                         "objective": {"kind": "mse", "output": "logits", "target": "labels"}},
        }

    def request(self, payload=None, *, trust=None, exporting=True):
        file = self.root / "request.json"
        file.write_text(json.dumps(payload or self.payload))
        return read_request(file, trust, exporting)

    def explicit(self, kind):
        source = self.payload["source"]
        source["kind"] = kind
        if kind == "module":
            source.update(path="model.py", entry="build")
            (self.root / "model.py").write_bytes(CODE)
            self.file = self.file.rename(self.root / self.file.name)
        else:
            source.update(component="unet", task="auto")
            folder = self.file.parent
            (folder / "unet").mkdir()
            (folder / "config.json").rename(folder / "unet" / "config.json")
            (folder / "model_index.json").write_text(
                '{"_class_name":"DDPMPipeline","unet":["diffusers","UNet2DModel"]}')
        self.payload.update(inputs=[{"name": "x", "dtype": "float32", "shape": [2, 2]}],
                            outputs=["logits"])
        self.payload["training"].update(frozen={"version": 1, "selection": "explicit"},
                                        parameters=[self.binding["parameter"]])

    def test_module_requires_exact_approval_in_both_processes(self):
        self.explicit("module")
        for first in (True, False):
            with self.subTest(first=first):
                for trust in (None, "0" * 64, hashlib.sha256(CODE[3:]).hexdigest()):
                    with self.assertRaisesRegex(BridgeError, "untrusted_code"):
                        self.request(trust=trust)
                request = self.request(trust=APPROVAL)
                _authorize(self.root, request, Launch(trust=APPROVAL))
                self.assertEqual(selecting(request), first)
                self.assertEqual(request.source.code, CODE)
                with self.assertRaises(BridgeError):
                    self.request(trust=APPROVAL, exporting=False)
                if first:
                    source = inspect_source(request.source, Limits())
                    write_selection(self.root, selection(source.fingerprint, [self.binding]))
                    (self.root / TRAINABLE).write_bytes(bytes(32))

    def test_new_approval_does_not_authorize_an_old_selection(self):
        self.explicit("module")
        request = self.request(trust=APPROVAL)
        output = self.root / "out"
        output.mkdir()
        source = inspect_source(request.source, Limits())
        write_selection(output, selection(source.fingerprint, [self.binding]))
        validate_selection(output, request, Limits())
        changed = CODE + b"\n"
        (self.root / "model.py").write_bytes(changed)
        with self.assertRaisesRegex(BridgeError, "untrusted_code"):
            self.request(trust=APPROVAL)
        updated = self.request(trust=hashlib.sha256(changed).hexdigest())
        with self.assertRaisesRegex(BridgeError, "invalid_result"):
            validate_selection(output, updated, Limits())

    def _must_be_explicit(self, kind, trust=None):
        self.explicit(kind)
        for key in ("inputs", "outputs"):
            with self.subTest(key=key), self.assertRaises(BridgeError):
                self.request(self.payload | {key: []}, trust=trust)
        implicit = copy.deepcopy(self.payload)
        implicit["training"]["frozen"]["selection"] = "automatic"
        del implicit["training"]["parameters"]
        with self.assertRaisesRegex(BridgeError, "invalid_training"):
            self.request(implicit, trust=trust)
        for changed in ({"parameters": []}, {"parameters": None}, {"inputs": ["x"]}):
            with self.subTest(changed=changed), self.assertRaises(BridgeError):
                self.request(self.payload | {"training": self.payload["training"] | changed}, trust=trust)

    def test_module_requires_explicit_signature_and_parameters(self):
        self._must_be_explicit("module", APPROVAL)

    def test_component_requires_explicit_signature_and_parameters(self):
        self._must_be_explicit("diffusers")

    def test_component_requires_one_pinned_index_and_no_sibling_code(self):
        self.explicit("diffusers")
        request = self.request()
        _authorize(self.root, request, Launch())
        self.assertEqual(request.source.task, "auto")
        self.assertIsNone(request.source.entry)
        folder = self.file.parent
        for name in ("config.json", "unet/load.py", "modular_model_index.json", "unet/checkpoint.index.json"):
            unexpected = folder / name
            unexpected.write_text("{}")
            with self.subTest(name=name), self.assertRaises(BridgeError):
                self.request()
            unexpected.unlink()
        for index in ({"unet": ["local", "MyNet"]}, {"unet": ["diffusers", "Net", {"subfolder": "../unet"}]},
                      {"unet": ["diffusers", "Net"], "auto_map": {"AutoModel": "other.Model"}},
                      {"other": ["transformers", "BertModel"]}, {"unet": ["transformers", "lib.Type"]}):
            (folder / "model_index.json").write_text(json.dumps(index))
            with self.subTest(index=index), self.assertRaises(BridgeError):
                self.request()
        (folder / "model_index.json").unlink()
        with self.assertRaises(BridgeError):
            self.request()

    def test_receipt_is_the_only_first_pass_output(self):
        request = self.request()
        self.assertTrue(selecting(request))
        output = self.root / "out"
        output.mkdir()
        source = inspect_source(request.source, Limits())
        message = selection(source.fingerprint, [self.binding])
        write_selection(output, message)
        validate_selection(output, request, Limits())
        self.assertEqual(read_selection(output / SELECTION), message)
        (output / "model.onnx").write_bytes(b"unexpected")
        with self.assertRaises(BridgeError):
            validate_selection(output, request, Limits())

    def test_both_second_pass_files_required(self):
        request = self.request()
        source = inspect_source(request.source, Limits())
        write_selection(self.root, selection(source.fingerprint, [self.binding]))
        with self.assertRaises(BridgeError):
            self.request()
        (self.root / TRAINABLE).write_bytes(bytes(32))
        self.assertFalse(selecting(self.request()))
        (self.root / SELECTION).unlink()
        with self.assertRaises(BridgeError):
            self.request()

    def test_refuse_unpinned_or_invalid_subset(self):
        for changed in ({"frozen": None}, {"frozen": {"version": True, "selection": "automatic"}},
                        {"frozen": {"version": 1, "selection": "adapter"}},
                        {"frozen": {"version": 1, "selection": "explicit"}},
                        {"frozen": {"version": 1, "selection": "explicit"}, "parameters": None},
                        {"parameters": ["weight"]}, {"inputs": ["x"]}, {"artifacts": None}):
            payload = copy.deepcopy(self.payload)
            payload["training"].update(changed)
            with self.subTest(changed=changed), self.assertRaises(BridgeError):
                self.request(payload)
        del self.payload["source"]["revision"]
        with self.assertRaises(BridgeError):
            self.request()

    def test_refuse_unknown_or_duplicate_tensor_binding(self):
        request = self.request()
        source = inspect_source(request.source, Limits())
        output = self.root / "out"
        output.mkdir()
        for changed in ({"name": "other.weight"}, {"file": "../not-the-shard"}):
            write_selection(output, selection(source.fingerprint, [self.binding | changed]))
            with self.assertRaises(BridgeError):
                validate_selection(output, request, Limits())
            (output / SELECTION).unlink()
        for changed in ({"name": "other.weight"}, {"parameter": "other"}):
            with self.assertRaises(BridgeError):
                selection(source.fingerprint, [self.binding, self.binding | changed])
        with self.assertRaises(BridgeError):
            selection(source.fingerprint, [self.binding | {"parameter": "__metadata__"}])

    def test_reject_full_checkpoint_in_header_mode(self):
        self.file.write_bytes(self.file.read_bytes() + bytes(8))
        with self.assertRaises(BridgeError):
            self.request()

    def test_explicit_scalar_loss_and_parameter_limit(self):
        self.payload["outputs"] = ["loss"]
        self.payload["training"] = {
            "artifacts": "sgd", "frozen": {"version": 1, "selection": "explicit"},
            "loss": "loss", "parameters": [f"weight{i}" for i in range(1023)],
        }
        self.assertTrue(selecting(self.request()))
        self.payload["training"]["parameters"].append("overflow")
        with self.assertRaises(BridgeError):
            self.request()


if __name__ == "__main__":
    unittest.main()
