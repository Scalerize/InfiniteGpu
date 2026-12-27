"""Differential checks against installed PIL image processors and CPU inference."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import numpy as np
from PIL import Image

from image_fixtures import expected_pixels, generate, make, picture
from processor_fixtures import capture
from engine.contract import BridgeError, Limits, read_request
from engine.processing import inputs
from fixtures import save


class ImageProcessorTests(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.root = Path(work.name).resolve() / "miniature"

    def request(self):
        return read_request(self.root / "request.json", None, True)

    def test_pixels_stay_in_private_files(self):
        report, result = generate(self.root)
        proof = report["capture"]["processor"]
        self.assertEqual(set(proof), {"className", "sha256"})
        self.assertEqual(proof["className"], "ViTImageProcessorPil")
        self.assertEqual(proof["sha256"], self.request().source.processor.sha256)
        self.assertNotIn(b"processor000.bin", (self.root / "out" / "manifest.json").read_bytes())
        self.assertNotIn(b"processor000.bin", (self.root / "out" / "model.onnx").read_bytes())
        picture(self.root, offset=97)
        second, updated = capture(self.root, "second")
        self.assertNotEqual(updated["processor"]["tensors"], result["processor"]["tensors"])
        self.assertEqual(second["graph"]["sha256"], report["graph"]["sha256"])
        self.assertEqual(second["source"]["sha256"], report["source"]["sha256"])
        self.assertEqual(second["capture"]["processor"], proof)

    def test_nested_class_and_center_crop(self):
        report, result = generate(self.root, nested=True, format="JPEG")
        self.assertEqual(result["processor"]["className"], "CLIPImageProcessorPil")
        self.assertEqual(report["inputs"][0]["shape"], ["batch", 3, 8, 8])
        (self.root / "processor" / "preprocessor_config.json").unlink()
        second, private = capture(self.root, "nested-only")
        self.assertNotEqual(private["processor"]["sha256"], result["processor"]["sha256"])
        self.assertEqual(private["processor"]["tensors"], result["processor"]["tensors"])
        self.assertEqual(report["graph"]["sha256"], second["graph"]["sha256"])

    def test_legacy_config_supported_formats_and_trace_placeholders(self):
        model, _ = make(self.root)
        config = self.root / "processor" / "preprocessor_config.json"
        options = json.loads(config.read_bytes())
        del options["image_processor_type"]
        save(config, options | {"feature_extractor_type": "ViTFeatureExtractor"})
        for kind, settings in (("PNG", {}), ("JPEG", {}), ("BMP", {}),
                               ("WEBP", {}), ("WEBP", {"lossless": True})):
            with self.subTest(kind=kind, settings=settings):
                picture(self.root, kind, **settings)
                _, examples, prepared = inputs(model, self.request(), Limits(), {})
                self.assertEqual(len(prepared.payloads), 1)
                self.assertEqual(prepared.payloads[0], expected_pixels(self.root).numpy().tobytes())
                self.assertEqual(tuple(examples[0].shape), (2, 3, 8, 8))
                self.assertFalse(examples[0].any().item())

    def test_unsafe_geometry_is_refused_before_any_resize(self):
        model, _ = make(self.root)
        with patch("PIL.Image.open", side_effect=Image.DecompressionBombError):
            with self.assertRaisesRegex(BridgeError, "limit_exceeded"):
                inputs(model, self.request(), Limits(), {})
        Image.new("RGB", (8192, 2)).save(self.root / "image.bin", format="PNG")
        config = self.root / "processor" / "preprocessor_config.json"
        save(config, {"image_processor_type": "CLIPImageProcessor", "size": {"shortest_edge": 224},
                      "crop_size": {"height": 8, "width": 8}})
        with patch.object(Image.Image, "resize", side_effect=AssertionError) as resize:
            with self.assertRaisesRegex(BridgeError, "limit_exceeded"):
                inputs(model, self.request(), Limits(), {})
            resize.assert_not_called()
        save(config, {"image_processor_type": "BertModel", "size": 8})
        with self.assertRaisesRegex(BridgeError, "unsupported_processor"):
            inputs(model, self.request(), Limits(), {})
        before = self.request()
        picture(self.root, offset=44)
        with self.assertRaisesRegex(BridgeError, "invalid_processor"):
            inputs(model, before, Limits(), {})

    def test_only_model_ports_and_supported_numeric_data_are_forwarded(self):
        import torch
        from types import SimpleNamespace

        class WithMask(torch.nn.Module):
            config = SimpleNamespace()
            main_input_name = "pixel_values"

            def forward(self, pixel_values, pixel_mask):
                return pixel_values * pixel_mask

        make(self.root)
        model, request = WithMask(), self.request()
        features = {"pixel_values": np.array([[[1, 2], [3, 4]]], dtype=">f4"),
                    "pixel_mask": np.array([[[True, False], [False, True]]]), "info": "ignored"}
        with patch("engine.image_processor.extract", return_value=("Processor", features)):
            resolved, _, prepared = inputs(model, request, Limits(), {})
            self.assertEqual([port.name for port in resolved.inputs], ["pixel_values", "pixel_mask"])
            self.assertEqual(prepared.payloads[0], features["pixel_values"].astype("<f4").tobytes())
            self.assertEqual(prepared.payloads[1], bytes([1, 0, 0, 1]))
            for invalid in (np.array([np.nan], dtype=np.float32), np.zeros((2, 3), dtype=np.float32),
                            np.array([0], dtype=object), np.array([0], dtype=np.float64)):
                features["pixel_values"] = invalid
                with self.assertRaises(BridgeError):
                    inputs(model, request, Limits(), {})


if __name__ == "__main__":
    unittest.main()
