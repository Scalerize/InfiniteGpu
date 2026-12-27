"""Diagnostic messages expose installed call structure, never model-provided text."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

HERE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(HERE))

from bridge import _worker
from engine.contract import BridgeError, Limits, TaskSelectionRequired
from engine.diagnostics import Diagnostic, parameters, public_failure, stage


class DiagnosticsTests(unittest.TestCase):
    def test_local_failures_are_finite_even_for_a_subclass(self):
        class Forged(BridgeError):
            def report(self):
                raise AssertionError("A local program must not supply a message")

        plain = BridgeError("invalid_signature")
        for library in (False, True):
            self.assertEqual(public_failure(Forged(plain.code), library=library), plain.report())
        error = Diagnostic(plain.code, {"version": 1, "stage": "signature", "required": ["text"], "optional": []})
        self.assertEqual(public_failure(error, library=False), plain.report())
        with self.assertRaises(BridgeError) as raised, stage("module", "signature"):
            raise plain
        self.assertIs(raised.exception, plain)

    def test_unknown_classes_and_untrusted_instances_never_supply_names(self):
        class Other:
            def forward(self, token_from_author, *args, **kwargs):
                pass

        model = Other()
        model.forward = lambda user_text: None
        with self.assertRaises(Diagnostic) as raised:
            with stage("transformers", "binding"), stage("transformers", "signature", model=model):
                raise BridgeError("invalid_signature")
        self.assertEqual(raised.exception.data, {"version": 1, "stage": "signature"})

    def test_use_original_parameter_indices_and_bound_the_list(self):
        selected = tuple(f"private_weight{i}" for i in range(72))
        for kind in ("transformers", "diffusers"):
            with self.assertRaises(Diagnostic) as raised:
                parameters(kind, selected, set(selected[1::2]))
            reply = raised.exception.report()
            self.assertEqual(reply["diagnostic"], {
                "version": 1, "stage": "objective", "invalidParameters": list(range(0, 64, 2))})
            self.assertNotIn("private_weight", json.dumps(reply))
        with self.assertRaises(BridgeError) as raised:
            parameters("module", selected, set())
        self.assertNotIn("diagnostic", raised.exception.report())

    def test_unknown_error_text_and_control_data_are_removed(self):
        with self.assertRaises(Diagnostic) as raised:
            with stage("transformers", "translation", fallback="unsupported_graph"):
                raise RuntimeError("model text and path /tmp/private")
        failure = raised.exception.report()
        self.assertEqual(failure["diagnostic"], {"version": 1, "stage": "translation"})
        self.assertNotIn("private", json.dumps(failure))
        for error in (ImportError(), MemoryError(), PermissionError(), TaskSelectionRequired([
                {"task": "auto", "className": "Encoder"}, {"task": "auto", "className": "Decoder"}])):
            with self.assertRaises(type(error)) as raised, stage("diffusers", "binding", fallback="unsupported_model"):
                raise error
            self.assertIs(error, raised.exception)

    def test_invalid_diagnostic_payloads_are_rejected(self):
        data = {"version": 1, "stage": "signature", "required": ["x"], "optional": ["y"]}
        for change in ({"version": True}, {"stage": "unexpected"}, {"message": "untrusted"},
                       {"required": "x"}, {"optional": [0]}, {"required": ["a" * 97]}, {"required": ["x\n"]},
                       {"required": ["_hidden"]}, {"required": ["bad.path"]}, {"optional": ["x"]},
                       {"optional": [f"v{i}" for i in range(32)]}, {"stage": "objective"}):
            with self.subTest(change=change), self.assertRaisesRegex(BridgeError, "invalid_result"):
                Diagnostic("invalid_signature", data | change)
        for indices in ([0, 2], [], [False], [-1], [1, 0], [1, 1], ["name"]):
            with self.subTest(indices=indices), self.assertRaisesRegex(BridgeError, "invalid_result"):
                Diagnostic("invalid_training", {"version": 1, "stage": "objective", "invalidParameters": indices}, 2)

    def test_cli_rechecks_error_without_trusting_worker_messages(self):
        reply = {"ok": False, "code": "invalid_training", "message": "arbitrary",
                 "diagnostic": {"version": 1, "stage": "objective", "invalidParameters": [1]}}

        def write(_, scratch, payload, limits):
            (scratch / "outcome.json").write_text(json.dumps(reply))
            return 1

        for kind, count, code in (("module", 2, "invalid_training"), ("onnx", 2, "invalid_training"),
                                  ("diffusers", 2, "invalid_training"), ("transformers", 1, "invalid_result")):
            request = SimpleNamespace(source=SimpleNamespace(kind=kind), training=SimpleNamespace(parameters=[0] * count))
            with self.subTest(kind=kind), tempfile.TemporaryDirectory() as working, patch("bridge.supervise", write):
                with self.assertRaisesRegex(BridgeError, code) as raised:
                    _worker(Path(working) / "scratch", {}, Limits(), request=request)
                result = raised.exception.report()
                self.assertNotIn("arbitrary", json.dumps(result))
                self.assertEqual("diagnostic" in result, kind == "diffusers")


if __name__ == "__main__":
    unittest.main()
