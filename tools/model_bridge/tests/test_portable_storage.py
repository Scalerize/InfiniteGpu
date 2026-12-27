"""Lightweight staging and result guards. No .NET process or Python model is launched."""

from __future__ import annotations

import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent))

from portable_layout import FORMATS, PROGRAM, Program
from portable_storage import dotnet, environment, staged_snapshot, verify_results


class StorageGuards(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.root = Path(work.name).resolve()
        self.revision = "9" * 40

    def _stage(self, sample: str):
        folder = self.root / sample
        folder.mkdir()
        (folder / "model.py").write_bytes(PROGRAM)
        headers = []
        for i in range(2 if sample == "shards" else 1):
            key = f"tensor{i}"
            payload = {key: {"dtype": "F32", "shape": [2], "data_offsets": [0, 8]}}
            data = json.dumps(payload).encode()
            name = f"state-{i:05d}.safetensors"
            (folder / name).write_bytes(len(data).to_bytes(8, "little") + data)
            headers.append({"file": name, "bytes": len(data) + 16})
        request = {
            "version": 1, "source": {"kind": "module", "path": "model.py", "entry": "build",
                                       "revision": self.revision, "externalWeights": headers},
            "inputs": [{"name": "x", "dtype": "float32", "shape": [2, 3, 4, 7]}], "outputs": ["scores"],
        }
        (folder / "request.json").write_text(json.dumps(request), encoding="utf-8")
        return folder

    def test_only_the_reviewed_source_and_header_only_files_are_accepted(self):
        for sample in ("zip", "shards"):
            path = self._stage(sample)
            actual = staged_snapshot(path, self.revision)
            self.assertEqual(len(actual.external), 2 if sample == "shards" else 1)
            with self.assertRaises(ValueError):
                staged_snapshot(path, "8" * 40)
            (path / "model.py").write_bytes(PROGRAM + b"\n")
            with self.assertRaises(ValueError):
                staged_snapshot(path, self.revision)
            (path / "model.py").write_bytes(PROGRAM)
            with (path / "state-00000.safetensors").open("ab") as file:
                file.write(b"\0" * 8)
            with self.assertRaises(ValueError):
                staged_snapshot(path, self.revision)

    def test_stage_flag_never_reaches_normal_execution_and_skips_fail_the_check(self):
        with patch.dict(os.environ, {"INFINITEGPU_STAGE_STORAGE": "1"}):
            env = environment(self.root)
        self.assertNotIn("INFINITEGPU_STAGE_STORAGE", env)
        folder = self.root / "multiformat" / "results"
        folder.mkdir(parents=True)
        passed = '<UnitTestResult outcome="Passed"/>'
        for stage, name in ((True, "stage.trx"), (False, "execute.trx")):
            trx = folder / name
            trx.write_text("<TestRun>" + passed * len(FORMATS) + "</TestRun>")
            with patch("portable_storage.subprocess.run") as run:
                dotnet(self.root, env, "Release", stage=stage, build=stage)
            kwargs = run.call_args.kwargs
            self.assertEqual(kwargs["env"].get("INFINITEGPU_STAGE_STORAGE"), "1" if stage else None)
            self.assertEqual("--no-build" in run.call_args.args[0], not stage)
            self.assertIn("--no-restore", run.call_args.args[0])
            self.assertIn("FullyQualifiedName~PortableStorageTests.PartitionFromRealDirectory",
                          run.call_args.args[0])
            for bad in ("", passed * (len(FORMATS) - 1) + '<UnitTestResult outcome="NotExecuted"/>'):
                trx.write_text("<TestRun>" + bad + "</TestRun>")
                with self.assertRaises(RuntimeError):
                    verify_results(trx)

    def test_quantized_model_requires_its_own_approved_source(self):
        root = self._stage("gguf")
        with self.assertRaises(ValueError):
            staged_snapshot(root, self.revision, program=Program.PROJECTION)
        (root / "model.py").write_bytes(Program.PROJECTION.code)
        with self.assertRaises(ValueError):
            staged_snapshot(root, self.revision)
        result = staged_snapshot(root, self.revision, program=Program.PROJECTION)
        self.assertEqual(len(result.external), 1)


if __name__ == "__main__":
    unittest.main()
