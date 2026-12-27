"""Fast refusal and input-boundary tests. No tensor runtime is imported."""

from __future__ import annotations

import hashlib
import json
import os
import struct
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(HERE))

from engine.contract import BridgeError, Header, Limits, decode, read_request
from engine.isolation import environment
from engine.weights import inspect_source, read_header
from desktop import _authorize, _launch, _scratch


class ContractTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        self.script = self.root / "author.py"
        self.script.write_bytes(b'raise RuntimeError("no module should be imported here")\n')
        self.approval = hashlib.sha256(self.script.read_bytes()).hexdigest()
        self.file = self.root / "request.json"
        self.request = {
            "version": 1, "source": {"kind": "module", "path": "author.py"},
            "inputs": [{"name": "x", "dtype": "float32", "shape": ["batch", 3]}],
            "outputs": ["y"], "dimensions": {"batch": {"min": 1, "max": 8}},
        }

    def parse(self):
        self.file.write_text(json.dumps(self.request), encoding="utf-8")
        return read_request(self.file, self.approval, True)

    def cli(self, operation, *additional):
        self.file.write_text(json.dumps(self.request), encoding="utf-8")
        result = subprocess.run(
            [sys.executable, "-I", "-B", str(HERE / "bridge.py"), operation, "request.json",
             "out", *additional], cwd=self.root, capture_output=True, timeout=30, check=False,
        )
        self.assertEqual(1, result.returncode)
        self.assertFalse(result.stderr)
        self.assertEqual(1, len(result.stdout.splitlines()))
        self.assertNotIn(str(self.root), result.stdout.decode())
        self.assertFalse((self.root / "out").exists())
        return json.loads(result.stdout)["code"]

    def test_digest_must_come_from_caller(self):
        self.assertEqual("untrusted_code", self.cli("export"))
        self.assertEqual("untrusted_code", self.cli("export", "--trust-code-sha256", "0" * 64))
        self.request["source"]["sha256"] = self.approval
        self.assertEqual("invalid_request", self.cli("export"))

    def test_replacing_code_after_approval_is_rejected(self):
        self.parse()
        self.script.write_bytes(b"raise SystemExit(0)\n")
        with self.assertRaisesRegex(BridgeError, "untrusted_code"):
            read_request(self.file, self.approval, True)

    def test_no_automatic_fallback(self):
        self.assertEqual("dynamic_denied", self.cli("run", "--trust-code-sha256", self.approval))

    def test_onnx_requires_one_explicit_objective_and_parameter_selection(self):
        source = self.root / "model.onnx"
        source.write_bytes(b"not parsed by contract")
        base = {"version": 1, "source": {"kind": "onnx", "path": "model.onnx"}}
        objective = {"kind": "mse", "target": "target", "output": "prediction"}
        valid = {"parameters": ["W"], "inputs": ["x"], "objective": objective}
        self.request = base | {"training": valid}
        self.assertEqual("mse", self.parse().training.objective.kind)
        with self.assertRaisesRegex(BridgeError, "invalid_source"):
            read_request(self.file, None, False)
        for spec in (None, {}, {"loss": "loss"}, {"loss": "loss", "parameters": []},
                     valid | {"loss": "loss"}, valid | {"parameters": ["W", "W"]},
                     valid | {"objective": objective | {"kind": "python"}},
                     valid | {"objective": objective | {"target": "x.py"}}):
            with self.subTest(training=spec), self.assertRaises(BridgeError):
                self.request = base | {"training": spec}
                self.parse()

    def test_desktop_requires_a_native_launch_with_an_exact_approval(self):
        self.parse()
        valid = ["--trust-code-sha256", self.approval]
        for switches in ([], ["--allow-dynamic", *valid], ["run", *valid],
                         ["export", *valid, "--allow-dynamic"], ["run", *valid, "--capture-segments"],
                         ["export", "--trust-code-sha256", "0" * 64], ["export", *valid]):
            process = subprocess.run(
                [sys.executable, "-I", "-B", str(HERE / "desktop.py"), *switches],
                cwd=self.root, capture_output=True, check=False, timeout=30,
            )
            self.assertEqual(1, process.returncode)
            self.assertFalse(json.loads(process.stdout)["ok"])
            self.assertFalse((self.root / "out").exists())

    def test_desktop_authorizes_only_module_files_at_fixed_locations(self):
        (self.root / "model.py").write_bytes(self.script.read_bytes())
        self.request["source"]["path"] = "model.py"
        flags = ["--trust-code-sha256", self.approval]
        export = _launch(["export", *flags])
        run = _launch(["run", *flags, "--allow-dynamic", "--capture-segments"])
        self.assertTrue(export.exporting)
        self.assertFalse(run.exporting)
        self.assertTrue(run.segments)
        _authorize(self.root, self.parse(), export)
        (self.root / "extra").mkdir()
        (self.root / "extra/x.npy").write_bytes(b"fixture")
        self.request["inputs"][0]["file"] = "extra/x.npy"
        with self.assertRaisesRegex(BridgeError, "invalid_path"):
            _authorize(self.root, self.parse(), export)
        self.request["inputs"][0].pop("file")
        (self.root / "other.safetensors").write_bytes(b"fixture")
        self.request["source"]["weights"] = "other.safetensors"
        with self.assertRaisesRegex(BridgeError, "unsafe_source"):
            _authorize(self.root, self.parse(), export)

    def test_desktop_scratch_is_new_writable_and_cleaned(self):
        with _scratch(self.root) as first:
            self.assertEqual(self.root, first.parent)
            (first / "cache").write_bytes(b"fixture")
            with _scratch(self.root) as second:
                self.assertNotEqual(first, second)
                self.assertEqual([], list(second.iterdir()))
                if os.name != "nt":
                    self.assertEqual(0o700, second.stat().st_mode & 0o777)
            self.assertFalse(second.exists())
        self.assertFalse(first.exists())

    def test_signature_conflicts(self):
        for values in (
            {"outputs": ["x"]}, {"outputs": ["y", "y"]}, {"version": True}, {"version": 2},
            {"dimensions": {"batch": {"min": 5, "max": 3}}},
            {"inputs": [{"name": "x", "shape": [-1, "batch"], "dtype": "float32"}]},
            {"inputs": [{"name": "_x", "shape": ["batch"], "dtype": "object"}]},
            {"inputs": [{"name": "x", "shape": ["tokens"], "dtype": "float32"}]},
            {"training": {"loss": "missing"}}, {"training": {"loss": "y", "inputs": ["bad"]}},
            {"training": {"loss": "y", "parameters": ["a", "a"]}},
            {"constants": {"x": 1}}, {"outputPaths": {"y": "__class__"}},
        ):
            with self.subTest(values=values), self.assertRaises(BridgeError):
                self.file.write_text(json.dumps(self.request | values))
                read_request(self.file, self.approval, True)

    def test_invalid_or_ambiguous_json(self):
        for data in (b'{"v":1,"v":2}', b'{"a":NaN}', b"[]", b"{bad", b'{"a":Infinity}'):
            with self.subTest(data=data), self.assertRaises(BridgeError):
                decode(data)

    def test_paths_must_stay_under_request_root(self):
        for path in ("../author.py", "./author.py", "author.py:extra", str(self.script), "https://example.test/x",
                     "folder//author.py", "a\\author.py", "\\\\host\\x", "author.py "):
            with self.subTest(path=path), self.assertRaisesRegex(BridgeError, "invalid_path"):
                self.request["source"]["path"] = path
                self.parse()

    def test_clean_environment(self):
        os.environ["INFINITEGPU_BRIDGE_TEST_SECRET"] = "nonsecret-fixture"
        try:
            env = environment(self.root)
        finally:
            del os.environ["INFINITEGPU_BRIDGE_TEST_SECRET"]
        self.assertNotIn("INFINITEGPU_BRIDGE_TEST_SECRET", env)
        self.assertEqual("1", env["HF_HUB_OFFLINE"])
        self.assertEqual("1", env["HF_HUB_DISABLE_IMPLICIT_TOKEN"])
        self.assertEqual("", env["CUDA_VISIBLE_DEVICES"])

    def test_worker_hook_denies_unrelated_io_network_and_children(self):
        # Audit hooks cannot be removed, so exercise these ordinary Python
        # operations in a short-lived interpreter without importing torch.
        sandbox = self.root / "sandbox"
        result = self.root / "out"
        sandbox.mkdir()
        result.mkdir()
        self.parse()
        script = """
import socket, subprocess, sys
from pathlib import Path
sys.path.insert(0, sys.argv[1])
from engine.contract import read_request
from engine.isolation import restrict
root = Path.cwd()
request = read_request(root / "request.json", sys.argv[2], True)
restrict(request, root / "sandbox", root / "out")
(root / "out" / "permitted").write_bytes(b"ok")
with socket.socket() as sock:
    for action in (lambda: (root / "request.json").read_bytes(),
                   lambda: (root / "outside").write_bytes(b"blocked"),
                   lambda: sock.bind(("127.0.0.1", 0)),
                   lambda: subprocess.run([sys.executable, "-V"])):
        try:
            action()
        except PermissionError:
            continue
        raise AssertionError("unconfined worker")
"""
        child = subprocess.run([sys.executable, "-I", "-B", "-c", script, str(HERE), self.approval],
                               cwd=self.root, capture_output=True, timeout=30, check=False)
        self.assertEqual(0, child.returncode, child.stderr)
        self.assertFalse((self.root / "outside").exists())
        self.assertEqual(b"ok", (result / "permitted").read_bytes())

    def test_shard_indexes_cannot_escape_the_declared_snapshot(self):
        folder = self.root / "snapshot"
        folder.mkdir()
        self.request["source"] = {"kind": "transformers", "path": "snapshot"}
        (self.root / "elsewhere.safetensors").write_bytes(b"not a weight")
        (folder / "model.safetensors.index.json").write_text(json.dumps({
            "weight_map": {"weight": "../elsewhere.safetensors"},
        }))
        with self.assertRaisesRegex(BridgeError, "invalid_path"):
            inspect_source(self.parse().source, Limits())

    def test_header_only_binding_rejects_mismatches(self):
        path = self.root / "state.safetensors"
        tensor = {"dtype": "F32", "shape": [2, 3], "data_offsets": [0, 24]}

        def write(entries, size):
            body = json.dumps(entries).encode()
            path.write_bytes(struct.pack("<Q", len(body)) + body)
            return Header(path.name, path.stat().st_size + size)

        header = write({"weight": tensor}, 24)
        (item,), total, _ = read_header(path, header)
        self.assertEqual(path.stat().st_size, total)
        self.assertEqual((item.offset, item.bytes, item.shape), (total, 24, (2, 3)))
        for entries, size in (
            ({"w": tensor}, 23), ({"w": tensor}, 25),
            ({"w": tensor, "z": tensor}, 24),
            ({"w": tensor | {"data_offsets": [1, 25]}}, 25),
            ({"w": tensor | {"dtype": "F16"}}, 24),
            ({"w": tensor | {"shape": [1 << 30] * 5}}, 24),
            ({"w": tensor | {"data_offsets": [-1, 23]}}, 24),
        ):
            with self.subTest(entries=entries), self.assertRaisesRegex(BridgeError, "invalid_weights"):
                read_header(path, write(entries, size))
        path.write_bytes(b"\xff" * 8)
        with self.assertRaisesRegex(BridgeError, "invalid_weights"):
            read_header(path, header)

    def test_header_cannot_be_used_as_real_weights(self):
        folder = self.root / "snapshot"
        folder.mkdir()
        (folder / "state.safetensors").write_bytes(b"invalid")
        self.request["source"] = {
            "kind": "transformers", "path": "snapshot", "revision": "1" * 40,
            "externalWeights": [{"file": "state.safetensors", "bytes": 128}],
        }
        self.parse()
        with self.assertRaisesRegex(BridgeError, "invalid_weights"):
            read_request(self.file, None, False)
        del self.request["source"]["revision"]
        with self.assertRaisesRegex(BridgeError, "invalid_weights"):
            self.parse()

    def test_no_pickle_plugins_or_custom_modules(self):
        folder = self.root / "snapshot"
        folder.mkdir()
        self.request["source"] = {"kind": "transformers", "path": "snapshot", "configOnly": True}
        for filename in ("model.py", "weights.bin", "extra.pt", "checkpoint.pth", "model.dll", "malicious.zip"):
            file = folder / filename
            file.write_bytes(b"refuse")
            with self.subTest(name=filename), self.assertRaisesRegex(BridgeError, "unsafe_source"):
                inspect_source(self.parse().source, Limits())
            file.unlink()
        (folder / "config.json").write_text('{"auto_map":{"AutoModel":"custom.X"}}')
        with self.assertRaisesRegex(BridgeError, "unsafe_source"):
            inspect_source(self.parse().source, Limits())

    def test_timeout_removes_staging(self):
        self.script.write_bytes(b"import time\ntime.sleep(10)\n")
        approved = hashlib.sha256(self.script.read_bytes()).hexdigest()
        self.assertEqual("timeout", self.cli("export", "--trust-code-sha256", approved, "--timeout", "1"))
        self.assertFalse(list(self.root.glob(".bridge-*")))


if __name__ == "__main__":
    unittest.main()
