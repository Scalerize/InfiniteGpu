"""Compare private image/audio generation with real Transformers encoders and decoders."""

from __future__ import annotations

import json
import shutil
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from composed_fixtures import make
from fixtures import expected, header_snapshot, save
from image_fixtures import picture
from interop import compare, session
from library_fixtures import attach_payload
from processor_fixtures import capture
from engine.text_processor import _metadata

import numpy as np
from PIL import Image
import torch
from transformers import BertTokenizer
from transformers.models.vit.image_processing_pil_vit import ViTImageProcessorPil


def _speech(root: Path):
    from transformers import BertConfig, BertLMHeadModel, SpeechEncoderDecoderModel, Wav2Vec2Config, Wav2Vec2Model

    torch.manual_seed(7109)
    speech = Wav2Vec2Config(hidden_size=16, num_hidden_layers=2, num_attention_heads=2, intermediate_size=32,
                           conv_dim=(8, 8), conv_kernel=(3, 3), conv_stride=(2, 2), num_conv_pos_embeddings=4,
                           num_conv_pos_embedding_groups=2, mask_time_prob=0, apply_spec_augment=False,
                           feat_extract_norm="layer")
    text = BertConfig(vocab_size=29, hidden_size=16, num_hidden_layers=2, num_attention_heads=2,
                      intermediate_size=32, max_position_embeddings=32, is_decoder=True,
                      add_cross_attention=True, decoder_start_token_id=2, pad_token_id=1, use_cache=False)
    speech._attn_implementation = text._attn_implementation = "eager"
    model = SpeechEncoderDecoderModel(encoder=Wav2Vec2Model(speech), decoder=BertLMHeadModel(text)).eval()
    model.generation_config.decoder_start_token_id = 2
    root.mkdir()
    model.save_pretrained(root / "reference", safe_serialization=True)
    headers = header_snapshot(root / "reference", root / "snapshot")
    save(root / "request.json", {
        "version": 1, "source": {"kind": "transformers", "path": "snapshot", "task": "auto",
                                 "revision": "9" * 40, "externalWeights": headers}
    })
    return model


def _input(root: Path, audio: bool):
    if audio:
        from audio_fixtures import CONFIG, reference, samples
        save(root / "processor" / "preprocessor_config.json", CONFIG)
        return "input_values", reference(samples(root))["input_values"]
    options = {"size": {"height": 16, "width": 16}, "image_mean": [0.47, 0.44, 0.41],
               "image_std": [0.23, 0.22, 0.21]}
    save(root / "processor" / "preprocessor_config.json", options | {"image_processor_type": "ViTImageProcessor"})
    picture(root)
    with Image.open(root / "image.bin") as original:
        return "pixel_values", ViTImageProcessorPil(**options)(images=original, return_tensors="pt")["pixel_values"]


def generate(root: Path, audio=False):
    model = _speech(root) if audio else make(root)
    steps = 7
    plan = model.generation_config
    plan.eos_token_id, plan.forced_bos_token_id, plan.forced_eos_token_id = 28, 6, 28
    plan.save_pretrained(root / "reference")
    shutil.copyfile(root / "reference" / "generation_config.json", root / "snapshot" / "generation_config.json")
    words = ["[UNK]", "[PAD]", "[CLS]", "[MASK]", "[SEP]"] + [f"word{i}" for i in range(24)]
    tokenizer = BertTokenizer(vocab={word: i for i, word in enumerate(words)}, model_max_length=32)
    tokenizer.save_pretrained(root / "processor")
    save(root / "decoder.json", {"className": type(tokenizer).__name__, "sha256": _metadata(root / "processor")[0]})
    name, values = _input(root, audio)
    request = json.loads((root / "request.json").read_bytes())
    selection = {"audio": "audio.wav"} if audio else {"image": "image.bin"}
    request["source"]["processor"] = selection | {"generation": {"maxNewTokens": steps}}
    save(root / "request.json", request)
    np.save(root / (name + ".npy"), values.numpy(), allow_pickle=False)
    proof, reply = capture(root)
    info = proof["capture"]["generation"]
    assert info["maxNewTokens"] == steps and info["encoderInput"] == name
    assert info["tokenizerClass"] == type(tokenizer).__name__
    task = "automatic-speech-recognition" if audio else "image-to-text"
    assert proof["source"]["task"] == task and len(proof["inputs"]) == 1
    entry = reply["processor"]["tensors"][name]
    raw = (root / "out" / entry["file"]).read_bytes()
    np.testing.assert_array_equal(np.frombuffer(raw, "<f4").reshape(entry["shape"]), values.numpy())
    save(root / "reply.json", reply)
    attach_payload(root)
    engine, _ = session(root / "out")
    errors = []
    shifted = torch.cat([values.roll(-i, dims=-1) for i in range(5)])
    for batch in (values, torch.cat([values, values.neg(), values * 0.7]), shifted):
        with torch.no_grad():
            ids = model.generate(batch, max_new_tokens=steps, use_cache=False,
                                 do_sample=False, num_beams=1)[:, 1:]
        lengths = torch.full((len(batch),), ids.shape[1], dtype=torch.int64)
        for row in range(len(batch)):
            stop = (ids[row] == plan.eos_token_id).nonzero()
            if stop.numel():
                lengths[row] = stop[0, 0] + 1
        ids = torch.nn.functional.pad(ids, (0, steps - ids.shape[1]), value=plan.pad_token_id)
        assert ids[0, 0] == 6 and lengths[0] > 1
        gold = {"generated_ids": ids, "generated_length": lengths}
        if len(batch) == 1:
            expected(root, gold)
            text = tokenizer.decode(ids[0, :lengths[0]], skip_special_tokens=True, clean_up_tokenization_spaces=False)
            save(root / "expected-text.json", {"text": text})
        if len(batch) == 5:
            folder = root / "cases" / "batch5"
            (folder / "expected").mkdir(parents=True)
            np.save(folder / (name + ".npy"), batch.numpy(), allow_pickle=False)
            for key, value in gold.items():
                np.save(folder / "expected" / (key + ".npy"), value.numpy(), allow_pickle=False)
        errors.append(compare(engine, {name: batch.numpy()}, {k: v.numpy() for k, v in gold.items()}))
    save(root / "parity.json", errors)
    return errors


if __name__ == "__main__":
    import argparse
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("folder", type=Path)
    parser.add_argument("--audio", action="store_true")
    args = parser.parse_args()
    print(generate(args.folder.resolve(), args.audio))
