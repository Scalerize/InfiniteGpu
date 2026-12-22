"""Run with the bundled python.exe -I -B. No network or external model code.

Small, deterministic fixtures run without any checkpoints. For the optional
integration cases use PipelineTests fetch artifacts/hf/models owner/model@sha
with the names and immutable revisions below. TDT uses the packaged VITS
dictionary, so run it with the interpreter from the extracted release archive.
"""
import base64
import gc
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

repo = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location('adapter', repo / 'desktop/InfiniteGPU.Pipelines/worker.py')
adapter = importlib.util.module_from_spec(spec)
spec.loader.exec_module(adapter)


def invoice():
    words = ["Invoice", "number:", "12345", "Date", "2026", "Total", "USD", "42"]
    return [[word, [40 + 100 * (i % 3), 30 + 110 * (i // 3), 120 + 100 * (i % 3), 105 + 110 * (i // 3)]]
            for i, word in enumerate(words)]


class AdapterTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        for target in ('socket.socket.connect', 'socket.getaddrinfo'):
            cls.enterClassContext(patch(target, side_effect=AssertionError('External requests are forbidden')))
        cls.root = Path(cls.enterClassContext(tempfile.TemporaryDirectory()))
        adapter.prepare(cls.root, 2)
        from PIL import Image
        Image.new("RGB", (192, 192), color="red").save(cls.root / "input.image", "PNG")

    def tearDown(self):
        gc.collect()

    def checkpoint(self, name, revision):
        path = repo / 'artifacts/hf/models' / name.replace('/', '_') / revision
        if not path.is_dir():
            self.skipTest(f"Optional checkpoint {name}@{revision} not staged")
        return path

    def execute(self, model, task, **inputs):
        # Production starts a fresh, seeded process for each request. Earlier
        # synthetic models must not change the waveform VITS produces here.
        import torch
        torch.manual_seed(0)
        response = adapter.run(self.root, model, dict(pipeline=task, inputs=inputs, maxNewTokens=8))
        self.assertTrue(response['ok'])
        self.assertGreater(response['seconds'], 0)
        json.dumps(response, allow_nan=False, default=adapter.serialize)
        return response

    def test_blip_visual_answer(self):
        model = self.checkpoint('Salesforce/blip-vqa-base', '787b3d35d57e49572baabd22884b3d5a05acf072')
        response = self.execute(model, 'visual-question-answering', image=True, question="What color is the image?")
        self.assertEqual('red', response['json']['answer'])
        self.assertGreater(response['inputUnits'], 0)
        self.assertTrue(0 < response['outputUnits'] <= 8)

    def test_vilt_long_question(self):
        model = self.checkpoint('SergioAnaut/vilt-finetuned-fashion-vqa-1000', 'f4306494e02a25e164e9694ed954881b977b7ad7')
        response = self.execute(model, 'visual-question-answering', image=True, question='What color? ' * 60)
        self.assertEqual(40, response['inputUnits'])
        self.assertEqual("red", response['json']['answer'].lower())
        self.assertTrue(0 <= response['json']['score'] <= 1)

    def test_layoutlm_invoice(self):
        model = self.checkpoint('impira/layoutlm-document-qa', 'beed3c4d02d86017ebca5bd0fdf210046b907aa6')
        result = self.execute(model, 'document-question-answering',
                              question="What is the invoice number?", word_boxes=invoice())
        self.assertEqual({'answer': '12345', 'start': 2, 'end': 2}, result['json'])

    def test_clap_labels(self):
        import numpy as np
        from scipy.io import wavfile
        model = self.checkpoint('laion/clap-htsat-fused', '365dea6ef167def6676140ed93bbc43f84dabb28')
        signal = np.sin(np.arange(32000) * (440 * 2 * np.pi / 16000))
        wavfile.write(self.root / 'input.audio', 16000, (signal * 12000).astype('int16'))
        result = self.execute(model, 'zero-shot-audio-classification', audio=True,
                              labels=['sine wave', 'traffic', 'shouting'])
        self.assertEqual('sine wave', result['json'][0]['label'])
        self.assertAlmostEqual(1, sum(entry['score'] for entry in result['json']), places=5)

    def test_parakeet_tdt(self):
        if importlib.util.find_spec("infinitegpu_voice") is None:
            self.skipTest("Use the extracted release runtime for VITS")
        model = self.checkpoint('FastFlowLM/Parakeet-TDT-0.6B-v2-NPU2', '222a14eb7705e76b3a3dddd060f1f190507e2c6a')
        voice = self.checkpoint("kakao-enterprise/vits-ljs", "3bcb8321394f671bd948ebf0d086d694dda95464")
        audio = self.execute(voice, "text-to-audio", text='Hello, welcome to the test.')
        (self.root / "input.audio").write_bytes(base64.b64decode(audio['binary']))
        transcript = self.execute(model, "automatic-speech-recognition", audio=True)
        self.assertIn('hello', transcript['text'].lower())
        self.assertIn('test', transcript['text'].lower())

    def test_blip2_decoder_only_and_encoder_decoder(self):
        import transformers as hf
        for encoder_decoder in (False, True):
            with self.subTest(encoder_decoder=encoder_decoder):
                path = self.root / ('blip2-t5' if encoder_decoder else 'blip2-opt')
                vocab = ["red", "[UNK]", "[PAD]", "[CLS]", "[SEP]", "[MASK]", "what", "color", "?", "question", "answer", ":"]
                tok = hf.BertTokenizer(vocab={c: i for i, c in enumerate(vocab)}, model_max_length=64)
                image = hf.BlipImageProcessor(size={'height': 32, 'width': 32})
                processor = hf.Blip2Processor(image, tok, num_query_tokens=2)
                tiny = dict(hidden_size=16, num_hidden_layers=1, num_attention_heads=2, intermediate_size=32)
                text = dict(vocab_size=len(tok), bos_token_id=3, eos_token_id=4, pad_token_id=2)
                if encoder_decoder:
                    decoder = hf.T5Config(d_model=16, d_kv=8, d_ff=32, num_layers=1, num_heads=2,
                                          decoder_start_token_id=3, **text)
                else:
                    decoder = hf.OPTConfig(hidden_size=16, num_hidden_layers=1, num_attention_heads=2,
                                           ffn_dim=32, word_embed_proj_dim=16, max_position_embeddings=64, **text)
                config = hf.Blip2Config(vision_config=hf.Blip2VisionConfig(**tiny, image_size=32, patch_size=16),
                                        qformer_config=hf.Blip2QFormerConfig(**tiny), text_config=decoder,
                                        num_query_tokens=2, image_token_index=tok.convert_tokens_to_ids("<image>"))
                model = hf.Blip2ForConditionalGeneration(config).eval()
                # Deterministic argmax at vocabulary position 0, not a special token.
                for parameter in model.parameters():
                    parameter.zero_()
                model.save_pretrained(path)
                processor.save_pretrained(path)
                response = self.execute(path, 'visual-question-answering', image=True, question="What color? " * 35)
                self.assertEqual(['red'] * 8, response['json']['answer'].split())
                self.assertEqual(8, response['outputUnits'])

    def test_document_windows_and_image_tokens(self):
        import transformers as hf
        from tokenizers.pre_tokenizers import ByteLevel
        path = self.root / 'layoutlmv3'
        vocabulary = ["<s>", "<pad>", "</s>", "<unk>", "<mask>", *sorted(ByteLevel.alphabet())]
        tok = hf.LayoutLMv3Tokenizer(vocab={c: i for i, c in enumerate(vocabulary)}, merges=[], model_max_length=64)
        # OCR defaults to True in the checkpoint. The worker must disable it.
        image = hf.LayoutLMv3ImageProcessor(size={'height': 32, 'width': 32})
        proc = hf.LayoutLMv3Processor(image, tok)
        config = hf.LayoutLMv3Config(vocab_size=len(vocabulary), hidden_size=24, num_hidden_layers=1,
                                     num_attention_heads=4, intermediate_size=32, coordinate_size=4, shape_size=4,
                                     max_position_embeddings=66, input_size=32, patch_size=16)
        model = hf.LayoutLMv3ForQuestionAnswering(config).eval()
        model.save_pretrained(path)
        proc.save_pretrained(path)
        words = invoice()
        calls = []
        original = hf.LayoutLMv3ForQuestionAnswering.forward

        def forward(instance, **kwargs):
            result = original(instance, **kwargs)
            calls.append(kwargs['pixel_values'].shape)
            # Make the question and image more likely than every source word.
            # The best legal span is in the second window.
            for logits in [result.start_logits, result.end_logits]:
                logits[0, 1] = 100
                logits[0, -1] = 100
                logits[0, -7] = len(calls) * 10
            return result

        with patch.object(hf.LayoutLMv3ForQuestionAnswering, 'forward', forward):
            response = self.execute(path, 'document-question-answering', image=True, word_boxes=words,
                                    question='What is the invoice number?')
        self.assertEqual([(1, 3, 32, 32)] * 2, calls)
        self.assertEqual({'answer': '42', 'start': 7, 'end': 7}, response['json'])

    def test_configured_limits(self):
        import numpy as np
        limits = adapter.Limits(maxWordBoxes=1, maxImageSide=48, maxAudioOutputSeconds=1, maxOutputMiB=1)
        self.assertEqual(adapter.load_image(self.root, limits).size, (48, 48))
        with self.assertRaisesRegex(ValueError, "word_boxes"):
            adapter.document_words(invoice(), limits)
        with self.assertRaisesRegex(ValueError, "invalid wave"):
            adapter.wav(np.zeros(8001), 8000, limits)
        self.assertEqual(adapter.wav(np.zeros(8000), 8000, limits)["format"], "wav")
        with self.assertRaisesRegex(ValueError, "binary budget"):
            adapter.as_file(bytes(1048577), "png", limits)

    def test_invalid_document_boxes(self):
        self.assertEqual((['a'], [[0, 0, 1000, 1000]]), adapter.document_words([['a', [0, 0, 1000, 1000]]]))
        for data in [None, [], {}, ["word"], [['a']], [[' ', [0] * 4]], [['ü' * 65, [0] * 4]],
                     [['a', [0] * 4]] * 513, [['a' * 128, [0] * 4]] * 500,
                     *([["word", box]] for box in ([1, 2], [0, 0, 3, 1001], [True, 1, 2, 3], [0, 1, 2, 3.0],
                                                  [3, 0, 1, 2], [0, 5, 1, 2], [-1, 0, 1, 2]))]:
            with self.subTest(length=len(data) if data else 0), self.assertRaises(ValueError):
                adapter.document_words(data)

    def test_reject_incompatible_checkpoint_before_loading(self):
        path = self.root / "invalid"
        path.mkdir()
        (path / 'model.safetensors').write_bytes(b'not a checkpoint')
        for task, model, head in [('visual', 'blip', 'BlipForConditionalGeneration'),
                                  ('document', 'layoutlmv2', 'LayoutLMv2ForQuestionAnswering')]:
            (path / 'config.json').write_text(json.dumps({'model_type': model, 'architectures': [head]}))
            with self.assertRaisesRegex(ValueError, 'incompatible question-answering checkpoint'):
                self.execute(path, task + '-question-answering', question='What?', image=True)

    def test_missing_qa_head_is_not_initialized_randomly(self):
        import transformers as hf
        from safetensors.torch import save_file
        path = self.root / "missing"
        config = hf.LayoutLMConfig(vocab_size=16, hidden_size=16, num_hidden_layers=1,
                                   num_attention_heads=2, intermediate_size=32)
        config.save_pretrained(path)
        state = hf.LayoutLMForQuestionAnswering(config).state_dict()
        del state["qa_outputs.weight"]
        save_file(state, path / "model.safetensors")
        with self.assertRaisesRegex(ValueError, 'incomplete question-answering checkpoint'):
            self.execute(path, 'document-question-answering', word_boxes=invoice(), question='What?')


if __name__ == '__main__':
    unittest.main(verbosity=2)
