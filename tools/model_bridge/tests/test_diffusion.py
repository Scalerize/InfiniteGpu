"""Local Diffusers composition, subgraph export and failure on partial snapshots."""

from __future__ import annotations

import copy
import json
import os
import shutil
import sys
import tempfile
import unittest
from pathlib import Path

os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["DIFFUSERS_OFFLINE"] = "1"
os.environ["TRANSFORMERS_OFFLINE"] = "1"
os.environ["OMP_NUM_THREADS"] = "1"
os.environ["MKL_NUM_THREADS"] = "1"
HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import numpy as np
import torch
from diffusers import DDPMPipeline, DDPMScheduler, UNet2DModel
from safetensors.torch import load_file, save_file

from engine.contract import BridgeError
from fixtures import header_snapshot, save
from interop import compare, session
from test_interop import capture


class DiffusionTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        torch.set_num_threads(1)
        torch.manual_seed(19)
        cls.network = UNet2DModel(
            sample_size=8, in_channels=3, out_channels=3, layers_per_block=1, block_out_channels=(8,),
            down_block_types=("DownBlock2D",), up_block_types=("UpBlock2D",), norm_num_groups=4,
            add_attention=False,
        ).eval()
        cls.pipeline = DDPMPipeline(unet=cls.network, scheduler=DDPMScheduler(num_train_timesteps=4))
        cls.pipeline.set_progress_bar_config(disable=True)

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        self.snapshot = self.root / "snapshot"
        self.pipeline.save_pretrained(self.snapshot, safe_serialization=True)
        self.source = {"kind": "diffusers", "path": "snapshot"}
        self.request = self.root / "request.json"
        self.checkpoint = next((self.snapshot / "unet").glob("*.safetensors"))
        self.dynamic = {"version": 1, "source": self.source, "inputs": [], "outputs": ["images"],
                        "constants": {"num_inference_steps": 2, "output_type": "np"}, "seed": 38}

    def test_composed_scheduler_and_denoiser_are_executed_in_sequence(self):
        save(self.request, self.dynamic)
        with self.assertRaisesRegex(BridgeError, "dynamic_required"):
            capture(self.root, "not_one_module")
        meta = capture(self.root, "pipeline", exporting=False)
        self.assertEqual("DDPMPipeline", meta["source"]["className"])
        result = np.load(self.root / "pipeline" / meta["outputs"][0]["file"], allow_pickle=False)
        torch.manual_seed(38)
        expected = self.pipeline(num_inference_steps=2, output_type="np").images
        self.assertEqual((1, 8, 8, 3), result.shape)
        np.testing.assert_allclose(result, expected, rtol=1e-5, atol=1e-6)

    def test_from_text_to_decoded_video_with_one_and_two_denoisers(self):
        from video_fixtures import pipeline, video_request

        for dual in (False, True):
            with self.subTest(two_stages=dual):
                video = pipeline(dual)
                folder = self.root / ("two" if dual else "one")
                video.save_pretrained(folder, safe_serialization=True)
                constants = video_request()
                request = {"version": 1, "source": {"kind": "diffusers", "path": folder.name,
                                                   "task": "text-to-video"},
                           "inputs": [], "outputs": ["frames"], "constants": constants, "seed": 132}
                save(self.request, request)
                out = f"result-{folder.name}"
                report = capture(self.root, out, exporting=False)
                actual = np.load(self.root / out / report["outputs"][0]["file"], allow_pickle=False)
                torch.manual_seed(request["seed"])
                calls = []
                video.transformer.register_forward_pre_hook(lambda *_: calls.append(0))
                if dual:
                    video.transformer_2.register_forward_pre_hook(lambda *_: calls.append(1))
                expected = video(**constants).frames.numpy()
                self.assertEqual(set(calls), {0, 1} if dual else {0})
                self.assertEqual(expected.shape, (1, 5, 3, 16, 16))
                np.testing.assert_allclose(actual, expected, rtol=2e-5, atol=1e-5)

    def test_modular_pipeline_uses_only_supplied_local_components(self):
        from diffusers import WanBlocks, WanModularPipeline
        from video_fixtures import pipeline, video_request

        video = pipeline()
        folder = self.root / "modular"
        video.save_pretrained(folder, safe_serialization=True)
        pairs = json.loads((folder / "model_index.json").read_text())
        index = {"_class_name": "WanModularPipeline", "_blocks_class_name": "WanBlocks"}
        components = {}
        for key in ("tokenizer", "text_encoder", "transformer", "scheduler", "vae"):
            index[key] = [*pairs[key], {"type_hint": pairs[key], "subfolder": key,
                                      "pretrained_model_name_or_path": "offline-only/never-download"}]
            components[key] = getattr(video, key)
        save(folder / "modular_model_index.json", index)
        constants = video_request()
        del constants["guidance_scale"]
        request = {"version": 1, "source": {"kind": "diffusers", "path": folder.name, "task": "auto"},
                   "inputs": [], "outputs": ["videos"], "constants": constants, "seed": 132}
        save(self.request, request)
        report = capture(self.root, "workflow", exporting=False)
        actual = np.load(self.root / "workflow" / report["outputs"][0]["file"], allow_pickle=False)
        direct = WanModularPipeline(blocks=WanBlocks())
        direct.update_components(**components)
        torch.manual_seed(request["seed"])
        expected = direct(**constants, output="videos")
        self.assertEqual(expected.shape, (1, 5, 3, 16, 16))
        np.testing.assert_allclose(actual, expected.numpy(), rtol=2e-5, atol=1e-5)
        del index["text_encoder"]
        save(folder / "modular_model_index.json", index)
        with self.assertRaisesRegex(BridgeError, "invalid_source"):
            capture(self.root, "missing_text", exporting=False)

    def test_latent_denoising_and_decoder_match_installed_pipeline(self):
        from diffusers import DDIMScheduler, LDMPipeline, VQModel

        torch.manual_seed(73)
        decoder = VQModel(
            sample_size=8, latent_channels=3, block_out_channels=(8,), norm_num_groups=4,
            num_vq_embeddings=12, mid_block_add_attention=False,
        ).eval()
        sampler = DDIMScheduler(num_train_timesteps=16)
        pipeline = LDMPipeline(vqvae=decoder, scheduler=sampler, unet=copy.deepcopy(self.network))
        pipeline.set_progress_bar_config(disable=True)
        pipeline.save_pretrained(self.root / "latent", safe_serialization=True)
        request = self.dynamic | {"source": {"kind": "diffusers", "path": "latent"}}
        save(self.request, request)
        report = capture(self.root, "decoded", exporting=False)
        result = np.load(self.root / "decoded" / report["outputs"][0]["file"], allow_pickle=False)
        torch.manual_seed(request["seed"])
        oracle = pipeline(**request["constants"]).images
        self.assertEqual((1, 8, 8, 3), result.shape)
        np.testing.assert_allclose(result, oracle, rtol=2e-5, atol=1e-5)

    def test_autoencoder_routes_are_independent_numeric_graphs(self):
        from diffusers import AutoencoderKL

        torch.manual_seed(47)
        codec = AutoencoderKL(sample_size=8, latent_channels=2, block_out_channels=(8,),
                              norm_num_groups=4, mid_block_add_attention=False).eval()
        folder = self.root / "codec"
        codec.save_pretrained(folder, safe_serialization=True)
        headers = header_snapshot(folder, self.root / "codec-headers")
        source = {"kind": "diffusers", "path": "codec-headers", "revision": "c" * 40,
                  "externalWeights": headers}
        sessions = {}
        for operation in ("encode", "decode"):
            save(self.request, {"version": 1, "source": source | {"operation": operation}})
            report = capture(self.root, operation)
            self.assertEqual(report["source"]["operation"], operation)
            out = self.root / operation
            shutil.copyfile(next(folder.glob("*.safetensors")), out / "state-00000.safetensors")
            sessions[operation], _ = session(out)
        for batch in (1, 2, 4):
            image = torch.randn(batch, 3, 8, 8)
            with torch.no_grad():
                latents = codec.encode(image).latent_dist.mode()
                decoded = codec.decode(latents).sample.numpy()
            compare(sessions["encode"], {"sample": image.numpy()}, {"latents": latents.numpy()}, atol=1e-5)
            actual, = sessions["encode"].run(None, {"sample": image.numpy()})
            compare(sessions["decode"], {"latents": actual}, {"sample": decoded}, atol=2e-5)
        save(self.request, {"version": 1, "source": source | {"operation": "from_pretrained"}})
        with self.assertRaisesRegex(BridgeError, "invalid_source"):
            capture(self.root, "invalid")

    def test_submodule_uses_same_onnx_contract_with_or_without_payload(self):
        source = self.source | {"component": "unet"}
        for headers in (False, True):
            with self.subTest(headers=headers):
                if headers:
                    reference = self.checkpoint
                    # The normal loader may retain a read-only memory map on
                    # Windows. Use a separate data-only snapshot.
                    snapshot = self.root / "headers-only"
                    shutil.copytree(self.snapshot, snapshot, ignore=shutil.ignore_patterns("*.safetensors"))
                    with self.checkpoint.open("rb") as stream:
                        prefix = stream.read(8)
                        header = stream.read(int.from_bytes(prefix, "little"))
                    (snapshot / "unet" / self.checkpoint.name).write_bytes(prefix + header)
                    source.update(path=snapshot.name, revision="a" * 40, externalWeights=[{
                        "file": self.checkpoint.relative_to(self.snapshot).as_posix(), "bytes": reference.stat().st_size,
                    }])
                save(self.request, {"version": 1, "source": source})
                destination = "headers" if headers else "full"
                metadata = capture(self.root, destination)
                out = self.root / destination
                if headers:
                    (out / "unet").mkdir()
                    shutil.copyfile(reference, out / "unet" / self.checkpoint.name)
                    self.assertTrue(metadata["externalWeights"])
                engine, _ = session(out)
                for batch in (1, 3):
                    sample = torch.rand(batch, 3, 8, 8)
                    step = torch.arange(batch, dtype=torch.int64)
                    target = self.network(sample=sample, timestep=step).sample
                    compare(engine, {"sample": sample.numpy(), "timestep": step.numpy()},
                            {"output_sample": target.detach().numpy()}, atol=3e-6)

    def test_convolutional_adapter_on_an_independent_component(self):
        from peft import LoraConfig, get_peft_model_state_dict, inject_adapter_in_model

        model = copy.deepcopy(self.network)
        config = LoraConfig(target_modules=["conv_in", "conv_out"], r=2, lora_alpha=3,
                            init_lora_weights=False, inference_mode=True)
        inject_adapter_in_model(config, model)
        model.eval()
        adapter = self.root / "peft"
        config.save_pretrained(adapter)
        weights = {"unet." + k: v for k, v in get_peft_model_state_dict(
            model, save_embedding_layers=False).items()}
        state = adapter / "adapter_model.safetensors"
        save_file(weights, state)
        side = header_snapshot(adapter, self.root / "adapter-00000", "adapter_config.json", "adapter")
        base = self.root / "headers"
        base.mkdir()
        shutil.copyfile(self.snapshot / "model_index.json", base / "model_index.json")
        headers = header_snapshot(self.snapshot / "unet", base / "unet")
        for item in headers:
            item["file"] = "unet/" + item["file"]
        source = self.source | {"component": "unet", "path": "headers", "revision": "a" * 40,
                                "externalWeights": headers, "adapters": [{
                                    "path": "adapter-00000", "revision": "b" * 40, "externalWeights": side,
                                }]}
        save(self.request, {"version": 1, "source": source})
        metadata = capture(self.root, "adapted")
        self.assertEqual(len(metadata["source"]["adapters"][0]["targets"]), 2)
        out = self.root / "adapted"
        (out / "unet").mkdir()
        shutil.copyfile(self.checkpoint, out / headers[0]["file"])
        shutil.copyfile(state, out / side[0]["file"])
        engine, _ = session(out)
        sample = torch.rand(3, 3, 8, 8)
        step = torch.arange(3, dtype=torch.int64)
        with torch.no_grad():
            target = model(sample=sample, timestep=step).sample
        compare(engine, {"sample": sample.numpy(), "timestep": step.numpy()},
                {"output_sample": target.numpy()}, atol=3e-6)

    def test_incomplete_weights_and_unavailable_components(self):
        data = load_file(self.checkpoint)
        data.pop(next(iter(data)))
        save_file(data, self.checkpoint, metadata={"format": "pt"})
        for exporting in (True, False):
            save(self.request, ({"version": 1, "source": self.source | {"component": "unet"}}
                                if exporting else self.dynamic))
            with self.assertRaisesRegex(BridgeError, "invalid_weights|unsupported_model"):
                capture(self.root, f"missing{exporting}", exporting=exporting)
        save(self.request, {"version": 1, "source": self.source | {"component": "absent"}})
        with self.assertRaisesRegex(BridgeError, "invalid_source"):
            capture(self.root, "absent")
        save(self.request, {"version": 1, "source": self.source | {
            "component": "unet", "className": "UNet2DConditionModel"}})
        with self.assertRaisesRegex(BridgeError, "invalid_source"):
            capture(self.root, "overridden")
        index = self.snapshot / "model_index.json"
        save(index, json.loads(index.read_text()) | {"unet": ["downloaded_code", "SomePipeline"]})
        save(self.request, self.dynamic)
        with self.assertRaisesRegex(BridgeError, "unsafe_source"):
            capture(self.root, "unsafe", exporting=False)


if __name__ == "__main__":
    unittest.main()
