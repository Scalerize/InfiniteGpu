"""Greedy decoding parity, stopping and graph-size checks without downloaded data."""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from generation_fixtures import WORDS, generate
from engine.contract import BridgeError
from engine.generation_loop import wrap
from engine.generation import resolve_head

import numpy as np
import onnx
from onnx import helper, TensorProto as T
import onnxruntime as rt
import torch


def synthetic(steps=5, **overrides):
    """Output one-hot scores of each last prefix token for deterministic stops."""
    profile = {"kind": "causal", "maxNewTokens": steps, "vocabSize": 12, "padTokenId": 0,
               "eosTokenIds": [3, 5], "forcedEosTokenIds": []} | overrides
    names = ("input_ids", "attention_mask")
    shape = ["batch", "sequence"]
    graph = helper.make_graph(
        [helper.make_node("Shape", ["attention_mask"], ["context_shape"]),
         helper.make_node("Reshape", ["input_ids", "context_shape"], ["tokens"]),
         helper.make_node("OneHot", ["tokens", "depth", "scores"], ["logits"])],
        "repeat_last",
        [helper.make_tensor_value_info(n, T.INT64, shape) for n in names],
        [helper.make_tensor_value_info("logits", T.FLOAT, [*shape, 12])],
        initializer=[helper.make_tensor("depth", T.INT64, [], [12]),
                     helper.make_tensor("scores", T.FLOAT, [2], [0., 1.])],
    )
    model = helper.make_model(graph, opset_imports=[helper.make_opsetid("", 18)], ir_version=10)
    outputs = [{"name": "logits", "shape": [*shape, 12]}]
    wrap(model, [{"name": name} for name in names], outputs, profile)
    onnx.checker.check_model(model, full_check=True)
    return model


def evaluate(model, batch):
    session = rt.SessionOptions()
    session.intra_op_num_threads = session.inter_op_num_threads = 1
    runtime = rt.InferenceSession(model.SerializeToString(), sess_options=session, providers=["CPUExecutionProvider"])
    x = np.asarray(batch, dtype=np.int64)
    ids, lengths = runtime.run(None, {"input_ids": x, "attention_mask": np.ones_like(x)})
    return ids.tolist(), lengths.tolist()


class LoopTests(unittest.TestCase):
    def test_batch_rows_stop_independently_on_either_eos(self):
        self.assertEqual(evaluate(synthetic(), [[7, 3], [7, 4], [7, 5]]),
                         ([[3, 0, 0, 0, 0], [4] * 5, [5, 0, 0, 0, 0]], [1, 5, 1]))
        self.assertEqual(evaluate(synthetic(), [[3], [5]]), ([[3, 0, 0, 0, 0], [5, 0, 0, 0, 0]], [1, 1]))

    def test_fully_bounded_without_eos(self):
        self.assertEqual(evaluate(synthetic(3, eosTokenIds=[]), [[3]]), ([[3] * 3], [3]))

    def test_forced_final_has_precedence_and_chooses_smallest_allowed_id(self):
        self.assertEqual(evaluate(synthetic(1, forcedBosTokenId=8, forcedEosTokenIds=[5, 3]), [[9]]),
                         ([[3]], [1]))
        model = synthetic(3, forcedBosTokenId=8, forcedEosTokenIds=[5, 3])
        self.assertEqual(evaluate(model, [[7]]), ([[8, 8, 3]], [3]))
        self.assertEqual(evaluate(model, [[4, 7]]), ([[7, 7, 3]], [3]))

    def test_no_unrolling(self):
        small, maximum = synthetic(2), synthetic(128)

        def sizes(model):
            loops = [n for n in model.graph.node if n.op_type == "Loop"]
            self.assertEqual(len(loops), 1)
            body = loops[0].attribute[0].g
            self.assertEqual(sum(n.op_type == "OneHot" for n in body.node), 1)
            self.assertTrue(any("context_shape" in n.output for n in model.graph.node))
            self.assertFalse(any("context_shape" in n.output for n in body.node))
            return len(model.graph.node), len(body.node)

        self.assertEqual(sizes(small), sizes(maximum))
        self.assertLess(maximum.ByteSize() - small.ByteSize(), 4096)

    def test_incompatible_generation_head_is_rejected(self):
        from transformers import GPT2Config, T5Config

        for config, task in ((GPT2Config(), "text2text-generation"), (T5Config(), "text-generation")):
            with self.assertRaises(BridgeError):
                resolve_head(config, task, None)
            with self.assertRaises(BridgeError):
                resolve_head(config, "auto", "BertModel")


class GenerationTests(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.root = Path(work.name).resolve() / "miniature"

    def case(self, paired):
        root = self.root
        manifest, reply = generate(root, paired)
        directory = root / "out"
        proof = manifest["capture"]["generation"]
        self.assertEqual(proof["kind"], "seq2seq" if paired else "causal")
        self.assertEqual(manifest["source"]["task"], "text2text-generation" if paired else "text-generation")
        self.assertEqual(proof["strategy"], "greedy")
        self.assertEqual(proof["maxNewTokens"], 4)
        self.assertEqual("decoderStartTokenId" in proof, paired)
        self.assertEqual(set(manifest["capture"]["processor"]), {"className", "sha256"})
        self.assertEqual(set(reply["processor"]["tokens"]), {"attention_mask", "input_ids"})
        self.assertEqual([o["shape"] for o in manifest["outputs"]], [["batch", 4], ["batch"]])
        self.assertEqual(manifest["dimensions"]["sequence"]["min"], 1)
        self.assertTrue(json.loads((root / "expected-text.json").read_text())["text"])
        for name in ("model.onnx", "manifest.json"):
            body = (directory / name).read_bytes()
            self.assertNotIn(b"jour rouge", body)
            self.assertNotIn(b'"tokens":', body)
        graph = onnx.load(directory / "model.onnx", load_external_data=False).graph
        self.assertEqual([n.op_type for n in graph.node].count("Loop"), 1)
        self.assertTrue(any(x.external_data for x in graph.initializer))
        body = next(n for n in graph.node if n.op_type == "Loop").attribute[0].g
        consumed = {port for n in (*graph.node, *body.node) for port in n.input}
        self.assertTrue(all(weight.name in consumed for weight in graph.initializer
                            if weight.name.startswith("iggen_")))
        if paired:
            transposes = {n.output[0]: n.input[0] for n in graph.node if n.op_type == "Transpose"}
            projections = {transposes.get(n.input[1]) for n in graph.node if n.op_type == "MatMul"}
            # The entire encoder and the two independent cross-attention
            # projections must be evaluated just once for every prompt.
            self.assertIn("encoder.block.0.layer.1.DenseReluDense.wo.weight", projections)
            for key in ("k", "v"):
                self.assertIn(f"decoder.block.0.layer.1.EncDecAttention.{key}.weight", projections)
        else:
            self.assertTrue(any(n.op_type == "Gather" and n.input[0] == "transformer.wpe.weight"
                                for n in graph.node))

    def test_encoder_decoder(self):
        self.case(True)

    def test_causal(self):
        self.case(False)

    def test_causal_stops_on_second_eos_id(self):
        generate(self.root, False, settings={"eos_token_id": [2, 5]})
        outputs = json.loads((self.root / "expected.json").read_text())
        self.assertEqual(outputs["generated_length"]["values"], [1])
        self.assertEqual(outputs["generated_ids"]["values"], [[5, 0, 0, 0]])

    def test_rotary_causal_with_grouped_query_attention(self):
        from transformers import LlamaConfig, LlamaForCausalLM

        torch.manual_seed(457)
        config = LlamaConfig(vocab_size=len(WORDS), num_hidden_layers=1, hidden_size=8,
                             num_attention_heads=2, num_key_value_heads=1, intermediate_size=16,
                             max_position_embeddings=32, pad_token_id=0, bos_token_id=1, eos_token_id=2,
                             use_cache=False)
        config._attn_implementation = "eager"
        generate(self.root, False, steps=5, model=LlamaForCausalLM(config).eval(), task="text-generation")

    def test_one_step_encoder_decoder_with_learned_positions(self):
        from transformers import BartConfig, BartForConditionalGeneration

        torch.manual_seed(523)
        config = BartConfig(vocab_size=len(WORDS), d_model=8, encoder_layers=1, decoder_layers=1,
                            encoder_attention_heads=2, decoder_attention_heads=2,
                            encoder_ffn_dim=16, decoder_ffn_dim=16, dropout=0, max_position_embeddings=32,
                            decoder_start_token_id=0, pad_token_id=0, bos_token_id=1, eos_token_id=2,
                            forced_eos_token_id=None, use_cache=False)
        config._attn_implementation = "eager"
        generate(self.root, True, steps=1, settings={}, model=BartForConditionalGeneration(config).eval(),
                 task="text2text-generation")


if __name__ == "__main__":
    unittest.main()
