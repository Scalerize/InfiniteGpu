"""Offline CPU exercise of the bundled Qwen4 MoE operators with small random weights.

Run this file alone with the packaged python.exe -I -B. The public checkpoint,
its tokenizer, answer quality and deployment memory requirements are not tested.
"""
from collections import Counter
import gc
import importlib.util
import json
from pathlib import Path
import string
import tempfile
import unittest
from unittest.mock import patch


REPO = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("adapter", REPO / "desktop/InfiniteGPU.Pipelines/worker.py")
adapter = importlib.util.module_from_spec(spec)
spec.loader.exec_module(adapter)


def save_miniature(folder):
    import torch
    import transformers as hf

    special = ["<|endoftext|>", "<|vision_start|>", "<|vision_end|>", "<|image_pad|>", "<|video_pad|>"]
    vocabulary = {token: i for i, token in enumerate([*special, *string.ascii_letters, *string.digits])}
    tokenizer = hf.Qwen3_5Tokenizer(vocab=vocabulary, merges=[], extra_special_tokens=special[1:], model_max_length=128)
    template = (
        "{% for item in messages[0]['content'] %}"
        "{% if item['type'] == 'image' %}<|vision_start|><|image_pad|><|vision_end|>"
        "{% else %}{{ item['text'] }}{% endif %}{% endfor %}"
    )
    image = hf.Qwen2VLImageProcessor(patch_size=16, temporal_patch_size=2, merge_size=2)
    processor = hf.Qwen3VLProcessor(image, tokenizer, hf.Qwen3VLVideoProcessor(), chat_template=template)
    text = hf.Qwen4MoeTextConfig(
        vocab_size=len(tokenizer), hidden_size=64, max_position_embeddings=128, pad_token_id=0, eos_token_id=0,
        num_hidden_layers=2, layer_types=["linear_attention", "indexed_attention"],
        num_attention_heads=4, num_key_value_heads=2, head_dim=16,
        linear_key_head_dim=16, linear_value_head_dim=16, linear_num_key_heads=2, linear_num_value_heads=4,
        moe_intermediate_size=32, shared_expert_intermediate_size=32, num_experts=4, num_experts_per_tok=2,
        hc_count=2, hc_lowrank=16, ple_layer_ids=[1], ple_embed_dim=32, heads_per_ngram=2,
        ngram_vocab_size_base=127, make_ngram_vocab_size_divisible_by=8, split_ngram_parts=1,
        indexer_n_heads=2, indexer_kv_heads=1, indexer_head_dim=16, indexer_budget=8, indexer_compress_ratio=4,
        rope_parameters={"rope_type": "default", "rope_theta": 10000.0, "mrope_section": [3, 3, 2]},
    )
    vision = hf.Qwen4MoeVisionConfig(
        depth=1, hidden_size=32, intermediate_size=64, num_heads=4, patch_size=16, spatial_merge_size=2,
        temporal_patch_size=2, out_hidden_size=text.hidden_size, num_position_embeddings=16,
    )
    config = hf.Qwen4MoeConfig(text_config=text, vision_config=vision, image_token_id=3, video_token_id=4,
                              vision_start_token_id=1, vision_end_token_id=2)
    torch.manual_seed(0)
    model = hf.Qwen4MoeForConditionalGeneration(config).eval()
    # Keep every randomly generated symbol decodable and prevent a premature EOS.
    model.generation_config.suppress_tokens = list(range(len(special)))
    model.save_pretrained(folder)
    processor.save_pretrained(folder)


class Qwen4Tests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        for target in ("socket.socket.connect", "socket.getaddrinfo"):
            cls.enterClassContext(patch(target, side_effect=AssertionError("Offline test")))
        cls.root = Path(cls.enterClassContext(tempfile.TemporaryDirectory()))
        adapter.prepare(cls.root, 1)
        cls.folder = cls.root / "mini-qwen4"
        save_miniature(cls.folder)
        gc.collect()

    def generate(self, prompt, with_image=False):
        import torch
        from PIL import Image

        self.assertEqual(adapter.compatible_model(self.folder)["model_type"], "qwen4_moe")
        self.assertLess((self.folder / "model.safetensors").stat().st_size, 4 << 20)
        inputs = {"prompt": prompt}
        if with_image:
            inputs["image"] = True
            Image.new("RGB", (64, 64), "red").save(self.root / "input.image", "PNG")

        calls = Counter()

        def observe(module, args, output):
            calls[type(module).__name__] += 1

        # A passive hook verifies which native operators ran after the worker reloaded SafeTensors.
        with torch.nn.modules.module.register_module_forward_hook(observe):
            response = adapter.run(self.root, self.folder, {
                "pipeline": "image-text-to-text", "inputs": inputs, "maxNewTokens": 3,
            })
        self.assertTrue(response["ok"])
        self.assertGreater(response["seconds"], 0)
        json.dumps(response, allow_nan=False, default=adapter.serialize)
        # Character tokens, plus two delimiters and four merged image patches for 64 x 64.
        self.assertEqual(response["inputUnits"], len(prompt) + (6 if with_image else 0))
        self.assertEqual(response["outputUnits"], 3)
        self.assertRegex(response["text"], r"^[A-Za-z0-9]{3}$")
        self.assertEqual(calls["Qwen4MoeVisionModel"], int(with_image))
        for name in ("GatedDeltaNet", "PLELayer", "QSAIndexer", "SparseMoeBlock"):
            self.assertGreater(calls["Qwen4MoeText" + name], 0, name)

    def test_text_only(self):
        self.generate("DescribeColor")

    def test_image_and_prompt(self):
        self.generate("DescribeColor", with_image=True)


if __name__ == "__main__":
    unittest.main(verbosity=2)
