"""Whole-pipeline parity, provenance and rejections before handling user data."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from pipeline_fixtures import prepare, verify
from fixtures import save
from test_interop import capture

import torch

from engine.contract import BridgeError, Limits, read_request
from engine.pipeline import _check_path
from engine.pipeline_contract import profile
from engine.weights import inspect_source


class PipelineTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()

    def test_tokens_guidance_solver_and_decoder_share_a_single_external_graph(self):
        for task in ("text-to-video", "image-to-video"):
            with self.subTest(task=task):
                root = self.root / task
                prepare(root, task)
                manifest = capture(root, "out")
                self.assertEqual(manifest["capture"]["method"], "make_fx+torch.export")
                self.assertEqual(set(manifest["capture"]["pipeline"]["tokens"]),
                                 {"input_ids", "negative_input_ids", "attention_mask", "negative_attention_mask"})
                self.assertEqual("image" in {port["name"] for port in manifest["inputs"]}, task == "image-to-video")
                self.assertLess(max(verify(root)), 2e-5)

    def test_native_image_token_length_and_an_encoder_without_mask(self):
        root = self.root / "text-to-image"
        prepare(root, "text-to-image")
        proof = capture(root, "out")
        pipeline = proof["capture"]["pipeline"]
        self.assertEqual(pipeline["profile"]["max_sequence_length"], 8)
        self.assertEqual(set(pipeline["tokens"]), {"input_ids", "negative_input_ids"})
        self.assertEqual(proof["outputs"][0]["shape"], [1, 3, 16, 16])
        self.assertLess(max(verify(root)), 2e-5)

    def test_packed_transformer_reuses_local_rule_in_qualified_component_scope(self):
        from component_fixtures import generate

        isolated, complete = generate(self.root)
        self.assertEqual(isolated["dimensions"]["sequence"]["max"], 8)
        self.assertEqual(complete["outputs"][0]["shape"], [1, 3, 16, 16])
        for report, role in ((isolated, ""), (complete, "text_encoder.")):
            physical = ("infinitegpu.component." if role else "") + role + "layers.0.attn.Wqkv.weight"
            logical = [role + "layers.0.self_attn." + p + "_proj.weight" for p in ("q", "k", "v")]
            self.assertEqual(report["capture"]["weightConversions"], [
                {"sources": [physical], "targets": logical, "operations": ["Chunk"]}])
            self.assertEqual(sum(w["name"] == physical for w in report["externalWeights"]), 1)
            self.assertTrue(set(logical) <= {p["name"] for p in report["parameters"]})
            self.assertTrue(set(logical).isdisjoint(w["name"] for w in report["externalWeights"]))

    def test_local_sentencepiece_without_a_tokenizer_json(self):
        import io
        import sentencepiece
        from transformers import AutoTokenizer

        model = io.BytesIO()
        sentencepiece.SentencePieceTrainer.train(
            sentence_iterator=iter(["yellow cube", "blue sphere", "gray cube", "round shape"] * 8),
            model_writer=model, model_type="unigram", vocab_size=32, hard_vocab_limit=False,
            shuffle_input_sentence=False, num_threads=1, pad_id=0, eos_id=1, unk_id=2, bos_id=-1, minloglevel=2,
        )
        (self.root / "spiece.model").write_bytes(model.getvalue())
        save(self.root / "tokenizer_config.json", {"tokenizer_class": "T5Tokenizer", "extra_ids": 0,
                                                  "model_max_length": 32})
        native = sentencepiece.SentencePieceProcessor(model_proto=model.getvalue())
        tokenizer = AutoTokenizer.from_pretrained(self.root, local_files_only=True, trust_remote_code=False)
        prompt = "yellow cube"
        ids = tokenizer(prompt, add_special_tokens=False).input_ids
        self.assertEqual(ids, native.encode(prompt))

    def test_per_component_names_can_share_the_same_original_key(self):
        root = self.root
        folder = root / "snapshot"
        folder.mkdir()
        entries = []
        data = json.dumps({"projection.weight": {"shape": [4], "dtype": "F32", "data_offsets": [0, 16]}}).encode()
        header = len(data).to_bytes(8, "little") + data
        for i, key in enumerate(("left", "right")):
            alias = f"state-{i:05d}.safetensors"
            (folder / alias).write_bytes(header)
            entries.append({"file": alias, "bytes": len(header) + 16, "component": key})
        source = {"kind": "diffusers", "path": "snapshot", "task": "text-to-video", "revision": "c" * 40,
                  "externalWeights": entries}
        payload = {"version": 1, "source": source, "constants": {"prompt": "yellow cube"}}
        file = root / "request.json"
        save(file, payload)
        request = read_request(file, None, True)
        snapshot = inspect_source(request.source, Limits())
        self.assertEqual(set(snapshot.external), {"infinitegpu.component.left.projection.weight",
                                                  "infinitegpu.component.right.projection.weight"})
        self.assertEqual(snapshot.header_bytes, 2 * len(header))
        with self.assertRaises(BridgeError):
            read_request(file, None, False)
        for changes in ({"component": "left"}, {"adapters": []}, {"operation": "decode"},
                        {"externalWeights": entries[::-1]},
                        {"externalWeights": [entries[0], {"file": entries[1]["file"], "bytes": entries[1]["bytes"]}]},
                        {"externalWeights": [entries[0] | {"component": "../"}, entries[1]]}):
            save(file, payload | {"source": source | changes})
            with self.subTest(changes=changes), self.assertRaises(BridgeError):
                read_request(file, None, True)
        save(file, payload | {"training": {"loss": "frames"}})
        with self.assertRaises(BridgeError):
            read_request(file, None, True)
        (folder / entries[0]["file"]).write_bytes(header + bytes(16))
        with self.assertRaisesRegex(BridgeError, "invalid_weights"):
            inspect_source(request.source, Limits())

    def test_untrusted_control_options_and_unbounded_profiles_are_rejected(self):
        defaults = profile("text-to-video", {"prompt": "ok"})
        self.assertEqual(defaults["num_inference_steps"], 3)
        self.assertEqual(defaults["max_sequence_length"], 128)
        for patch in ({"prompt": " "}, {"prompt": "a" * 4097}, {"guidance_scale": float("nan")},
                      {"height": 15}, {"width": 18}, {"num_frames": True},
                      {"height": 2048, "width": 2048, "num_frames": 129},
                      {"num_inference_steps": 17}, {"max_sequence_length": 0},
                      {"guidance_scale": 1, "negative_prompt": "gray"},
                      {"output_type": "raw"}, {"callback": "whatever"}):
            with self.subTest(patch=patch), self.assertRaises(BridgeError):
                profile("image-to-video", defaults | patch)

    def test_values_cannot_select_an_unrecorded_python_branch(self):
        graph = torch.fx.Graph()
        source = graph.placeholder("latents")
        clock = graph.get_attr("clock")
        graph.call_function(torch.ops.aten._local_scalar_dense.default, (clock,))
        _check_path(graph, set())
        with self.assertRaisesRegex(BridgeError, "dynamic_required"):
            _check_path(graph, {"clock"})
        value = graph.call_function(torch.ops.aten.sum.default, (source,))
        graph.call_function(torch.ops.aten._local_scalar_dense.default, (value,))
        with self.assertRaisesRegex(BridgeError, "dynamic_required"):
            _check_path(graph, set())
        random_graph = torch.fx.Graph()
        random_graph.call_function(torch.ops.aten.randn.default, ([2, 2],))
        with self.assertRaisesRegex(BridgeError, "dynamic_required"):
            _check_path(random_graph, set())

    def test_graph_compaction_preserves_unbound_weight_ports(self):
        import numpy as np
        import onnxruntime as rt
        from onnx import TensorProto, helper
        from engine.export import _compact

        def port(key):
            return helper.make_tensor_value_info(key, TensorProto.FLOAT, [1, 3])

        nodes = [helper.make_node("Mul", ["x", "weights"], ["p0"])]
        for i in range(16):
            nodes.append(helper.make_node("Identity", [f"p{i}"], [f"p{i+1}"]))
        graph = helper.make_graph(nodes, "compact", [port("x"), port("weights")], [port("p16")])
        model = helper.make_model(graph, opset_imports=[helper.make_opsetid("", 18)], ir_version=10)
        self.assertIs(_compact(model), model)
        result = _compact(model, maximum=3)
        self.assertLessEqual(len(result.graph.node), 3)
        self.assertEqual([port.name for port in result.graph.input], ["x", "weights"])
        options = rt.SessionOptions()
        options.intra_op_num_threads = options.inter_op_num_threads = 1
        engine = rt.InferenceSession(result.SerializeToString(), sess_options=options,
                                     providers=["CPUExecutionProvider"])
        x = np.array([[.25, 1., -2.]], dtype=np.float32)
        for w in (x, -x):
            actual, = engine.run(None, {"x": x, "weights": w})
            np.testing.assert_array_equal(actual, x * w)


if __name__ == "__main__":
    unittest.main()
