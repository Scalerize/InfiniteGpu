"""Capture the same local video network under two pipeline time layouts."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from video_fixtures import attach_payload, create, examples
import torch

from fixtures import save
from interop import compare, session
from test_interop import capture
from engine.contract import Limits, read_request
from engine.signatures import automatic_inputs


class PatchDenoiserTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        torch.set_num_threads(1)

    def test_all_exported_networks_match_each_latent_and_decoded_frame(self):
        from video_chain import create as chain
        with tempfile.TemporaryDirectory() as tmp:
            errors = chain(Path(tmp).resolve() / "chain")
            self.assertEqual(set(errors), {"step0", "step1", "step2", "frames"})
            self.assertLess(max(errors.values()), 2e-5)

    def test_causal_codec_with_spatial_patches_infers_the_latent_layout(self):
        from diffusers import AutoencoderKLWan
        with tempfile.TemporaryDirectory() as tmp, torch.no_grad():
            root = Path(tmp).resolve()
            (root / "codec").mkdir()
            codec = AutoencoderKLWan(base_dim=4, z_dim=4, num_res_blocks=1,
                                     in_channels=12, out_channels=12, patch_size=2,
                                     scale_factor_spatial=16, scale_factor_temporal=4,
                                     latents_mean=[0.] * 4, latents_std=[1.] * 4).eval()
            source = {"kind": "diffusers", "path": "codec"}
            args = {}
            for operation in ("encode", "decode"):
                save(root / "request.json", {"version": 1, "source": source | {"operation": operation}})
                request = read_request(root / "request.json", None, True)
                _, (args[operation],) = automatic_inputs(codec, request, Limits(), {})
            self.assertEqual(args["encode"].shape, (2, 3, 5, 64, 64))
            self.assertEqual(args["decode"].shape, (2, 4, 2, 4, 4))
            latents = codec.encode(args["encode"]).latent_dist.mode()
            self.assertEqual(latents.shape, args["decode"].shape)
            self.assertEqual(codec.decode(latents).sample.shape, args["encode"].shape)

    def test_patch_layout_and_time_follow_the_pipeline_configuration(self):
        for expanded in (True, False):
            with self.subTest(expanded=expanded), tempfile.TemporaryDirectory() as tmp:
                root = Path(tmp).resolve() / "video"
                model = create(root, expanded)
                metadata = capture(root, "external")
                self.assertEqual(len(model.state_dict()), len(metadata["externalWeights"]))
                self.assertEqual({"hidden_states": ["batch", 4, 2, 4, 4],
                                  "timestep": ["batch", 8] if expanded else ["batch"],
                                  "encoder_hidden_states": ["batch", 8, 24]},
                                 {v["name"]: v["shape"] for v in metadata["inputs"]})
                self.assertEqual(metadata["outputs"][0]["shape"], ["batch", 4, 2, 4, 4])
                attach_payload(root, root / "external")
                engines = [session(root / "external")[0]]
                if expanded:
                    payload = json.loads((root / "request.json").read_text())
                    payload["source"].pop("externalWeights")
                    payload["source"]["path"] = "reference"
                    save(root / "request.json", payload)
                    full = capture(root, "embedded")
                    self.assertFalse(full["externalWeights"])
                    self.assertEqual(full["inputs"], metadata["inputs"])
                    engines.append(session(root / "embedded")[0])
                for count in (1, 2, 3, 4, 7):
                    values = examples(count, expanded)
                    with torch.no_grad():
                        expected = model(**values).sample.numpy()
                    for engine in engines:
                        compare(engine, {k: v.numpy() for k, v in values.items()}, {"sample": expected}, atol=2e-6)


if __name__ == "__main__":
    unittest.main()
