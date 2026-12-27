"""Numerical parity of joint denoising with two distinct local schedules."""

from __future__ import annotations

import json
import shutil
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from packed_fixtures import create, examples
from fixtures import save
from test_interop import capture
from interop import compare, session
from engine.contract import BridgeError
from engine.diffusion_index import component
from engine.sources import _modular_blocks

import numpy as np
import torch


class PackedTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        torch.set_num_threads(1)

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve() / "packed"
        self.model = create(self.root)
        self.ref = self.root / "reference"
        self.snapshot = self.root / "snapshot"

    def test_numeric_multi_stream_export(self):
        meta = capture(self.root, "external")
        directory = self.root / "external"
        file, = (self.ref / "transformer").glob("*.safetensors")
        shutil.copyfile(file, directory / "state-00000.safetensors")
        self.assertEqual(len(meta["inputs"]), 10)
        self.assertEqual({v["name"] for v in meta["outputs"]}, {"sample", "audio_sample"})
        self.assertTrue(meta["externalWeights"])
        engine, _ = session(directory)
        for dims in ((2, 4, 5, 3), (1, 3, 4, 7), (3, 7, 9, 2)):
            with self.subTest(dims=dims), torch.no_grad():
                values = examples(*dims)
                output = self.model(**values)
                compare(engine, {k: v.numpy() for k, v in values.items()},
                        {k: v.numpy() for k, v in output.items()}, atol=1e-5)
        self._compare_iterations(engine)

    def _compare_iterations(self, engine):
        from diffusers import MiniMaxH3Scheduler

        def trajectory(exported):
            streams = [("hidden_states", "sample"), ("audio_hidden_states", "audio_sample")]
            schedulers = [MiniMaxH3Scheduler.from_pretrained(self.ref / name, local_files_only=True)
                          for name in ("scheduler", "audio_scheduler")]
            for scheduler in schedulers:
                scheduler.set_timesteps(4)
            self.assertFalse(torch.equal(schedulers[0].timesteps, schedulers[1].timesteps))
            state = examples(1, 6, 3, 4)
            history = []
            for video, audio in zip(*(s.timesteps for s in schedulers), strict=True):
                state["timestep"] = torch.stack((video, video.new_zeros(()), audio))
                if exported:
                    values = engine.run([s[1] for s in streams], {k: v.numpy() for k, v in state.items()})
                    predictions = {key: torch.from_numpy(v) for (_, key), v in zip(streams, values, strict=True)}
                else:
                    with torch.no_grad():
                        predictions = self.model(**state)
                for schedule, time, (latent, output) in zip(schedulers, (video, audio), streams, strict=True):
                    state[latent] = schedule.step(predictions[output], time, state[latent]).prev_sample
                    history.append(state[latent].numpy())
            return history

        expected = trajectory(False)
        self.assertEqual(len(expected), 6)
        for reference, actual in zip(expected, trajectory(True), strict=True):
            np.testing.assert_allclose(actual, reference, rtol=2e-5, atol=2e-5)

    def test_modular_triplets_and_rejected_overrides(self):
        index = json.loads((self.ref / "modular_model_index.json").read_text())
        self.assertEqual(component(index, "transformer"), ("diffusers", type(self.model).__name__))
        for patch in ({"subfolder": "../outside"}, {"type_hint": ["diffusers", "another"]},
                      {"custom_pipeline": "source.py"}, {"repo": {"network": True}}):
            damaged = json.loads(json.dumps(index))
            damaged["transformer"][2].update(patch)
            with self.subTest(patch=patch), self.assertRaisesRegex(BridgeError, "unsafe_source"):
                component(damaged, "transformer")
        save(self.snapshot / "modular_model_index.json", index | {"auto_map": {"AutoModel": "bad.Class"}})
        with self.assertRaisesRegex(BridgeError, "unsafe_source"):
            capture(self.root, "forbidden")

    def test_installed_workflow_prunes_unused_partitions(self):
        index = json.loads((self.ref / "modular_model_index.json").read_text())
        _, video = _modular_blocks(index, "t2va")
        _, reference = _modular_blocks(index, "ref2va")
        self.assertIn("transformer", {s.name for s in video.expected_components})
        self.assertNotIn("transformer_ref", {s.name for s in video.expected_components})
        self.assertIn("transformer_ref", {s.name for s in reference.expected_components})
        self.assertNotIn("transformer", {s.name for s in reference.expected_components})
        with self.assertRaisesRegex(BridgeError, "unsupported_model"):
            _modular_blocks(index, "unknown")


if __name__ == "__main__":
    unittest.main()
