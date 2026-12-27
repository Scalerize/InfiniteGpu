"""Image bounds and binary sidecars. No torch, Pillow or network needed."""

from __future__ import annotations

import hashlib
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

HERE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(HERE))

from bridge import validate
from engine.contract import BridgeError, Limits
from engine.image_limits import MAX_PIXELS, bounds, check_cost, check_webp
from engine.media_processor import specification
from engine.processing import descriptors, verified_reply


def digest(body):
    return hashlib.sha256(body).hexdigest()


def webp(*chunks):
    data = b"WEBP"
    for name, body in chunks:
        data += name + len(body).to_bytes(4, "little") + body + bytes(len(body) % 2)
    return b"RIFF" + len(data).to_bytes(4, "little") + data


class ImageContractTests(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.root = Path(work.name).resolve()
        self.image = self.root / "image.bin"
        self.image.write_bytes(b"synthetic")
        self.directory = self.root / "processor"
        self.directory.mkdir()
        self.config = self.directory / "preprocessor_config.json"
        self.config.write_bytes(b'{"size":8}')
        self.spec = specification(self.root, {"image": "image.bin"})

    def test_metadata_uses_only_configuration_bytes(self):
        self.image.write_bytes(b"other")
        other = specification(self.root, {"image": "image.bin"})
        self.assertEqual(self.spec.sha256, other.sha256)
        self.assertNotEqual(self.spec.file_sha256, other.file_sha256)
        for payload in ({"image": "foreign"}, {"image": "image.bin", "text": "test"},
                        {"image": "image.bin", "path": "../"}):
            with self.assertRaises(BridgeError):
                specification(self.root, payload)
        with patch("engine.media_processor.MAX_INPUT", 4), self.assertRaisesRegex(BridgeError, "limit_exceeded"):
            specification(self.root, {"image": "image.bin"})
        os.link(self.image, self.root / "duplicate")
        with self.assertRaisesRegex(BridgeError, "invalid_path"):
            specification(self.root, {"image": "image.bin"})

    def test_reject_redirects_and_extra_files(self):
        nested = self.directory / "processor_config.json"
        for key in ("auto_map", "config_file", "subfolder", "model_path", "trust_remote_code"):
            nested.write_text(json.dumps({"image_processor": {key: "x"}}))
            with self.subTest(key=key), self.assertRaisesRegex(BridgeError, "unsafe_source"):
                specification(self.root, {"image": "image.bin"})
        nested.unlink()
        (self.directory / "model.py").write_bytes(b"")
        with self.assertRaisesRegex(BridgeError, "unsafe_source"):
            specification(self.root, {"image": "image.bin"})

    def test_preflight_before_resize_crop_and_pad(self):
        bounds(4096, 4096, MAX_PIXELS)
        check_cost({"size": {"shortest_edge": 224, "longest_edge": 512}},
                   (2, 8192), final=True)
        for options in ({"size": {"shortest_edge": 224}, "crop_size": 8},
                        {"size": {"height": 8192, "width": 8192}, "crop_size": 8},
                        {"size": 8, "pad_size": 100000}, {"size": 2048}, {"crop_size": 5000}):
            with self.subTest(options=options), self.assertRaisesRegex(BridgeError, "limit_exceeded"):
                check_cost(options, (2, 8192), final=True)
        with self.assertRaisesRegex(BridgeError, "limit_exceeded"):
            bounds(4096, 4097, MAX_PIXELS)

    def test_webp_canvas_checked_before_native_decoder(self):
        frame = b"VP8L", b"/" + (8 + (8 << 14)).to_bytes(4, "little")
        canvas = b"VP8X", bytes(4) + (8).to_bytes(3, "little") * 2
        check_webp(webp(frame))
        check_webp(webp(canvas, frame))
        for chunks in ((frame, frame), ((b"ANIM", b""), frame),
                       ((b"VP8X", b"\x02" + bytes(9)), frame),
                       ((b"VP8X", bytes(4) + b"\xff" * 6), frame),
                       ((b"VP8X", bytes(10)), frame), ((b"VP8L", b"/"),)):
            with self.assertRaises(BridgeError):
                check_webp(webp(*chunks))

    def test_sidecar_integrity_and_fixed_name(self):
        out = self.root / "out"
        out.mkdir()
        graph = {"file": "model.onnx", "sha256": digest(b"abc"), "bytes": 3}
        (out / graph["file"]).write_bytes(b"abc")
        proof = {"className": "ImageProcessorPil", "sha256": self.spec.sha256}
        port = {"name": "pixel_values", "role": "input", "shape": ["batch", 3, 2, 2], "dtype": "float32"}
        manifest = {"version": 1, "runtime": "onnx", "mode": "inference", "inputs": [port],
                    "capture": {"processor": proof}, "graph": graph}
        (out / "manifest.json").write_text(json.dumps(manifest))
        body = bytes(48)
        entry = {"file": "processor000.bin", "sha256": digest(body), "bytes": len(body),
                 "dtype": "float32", "shape": [1, 3, 2, 2]}
        reply = proof | {"tensors": {"pixel_values": entry}}
        request = SimpleNamespace(source=SimpleNamespace(processor=self.spec))
        self.assertEqual(verified_reply(request, manifest, reply), {"processor": reply})
        with self.assertRaisesRegex(BridgeError, "invalid_result"):
            verified_reply(request, manifest, reply | {"tokens": {}})
        file = out / entry["file"]
        file.write_bytes(body)
        self.assertEqual(manifest, validate(out, True, Limits(), processor=reply))
        with self.assertRaisesRegex(BridgeError, "invalid_result"):
            validate(out, True, Limits())
        for wrong in ({"file": "../image.bin"}, {"file": "processor001.bin"}, {"dtype": "float64"},
                      {"shape": [2, 3, 2, 2]}, {"shape": [True, 3, 2, 2]}, {"bytes": 49}, {"metadata": {}}):
            altered = reply | {"tensors": {"pixel_values": entry | wrong}}
            with self.subTest(wrong=wrong), self.assertRaisesRegex(BridgeError, "invalid_result"):
                descriptors(manifest, altered)
        file.write_bytes(bytes([7]) * 48)
        with self.assertRaisesRegex(BridgeError, "invalid_result"):
            validate(out, True, Limits(), processor=reply)
        file.write_bytes(body)
        os.link(file, self.root / "duplicate")
        with self.assertRaisesRegex(BridgeError, "invalid_result"):
            validate(out, True, Limits(), processor=reply)


if __name__ == "__main__":
    unittest.main()
