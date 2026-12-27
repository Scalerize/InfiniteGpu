"""Tiny offline text checkpoints with a tokenizer separate from the weight metadata."""

from __future__ import annotations

import os
import sys
from pathlib import Path

os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["TRANSFORMERS_OFFLINE"] = "1"
os.environ["TOKENIZERS_PARALLELISM"] = "false"
HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import numpy as np
import torch

from bridge import validate
from engine.contract import Limits, read_request
from fixtures import expected, header_snapshot, save
from interop import compare, session
from library_fixtures import attach_payload
from worker import run

WORDS = ["[PAD]", "[UNK]", "[CLS]", "[SEP]", "[MASK]", "bonjour", "le", "monde", "des", "eta", "tests",
         "hors", "ligne", "!", "un", "exemple", "de", "texte", ".", "en", "francais", "et", "a", "deux"]


def make(root: Path, tiny=False):
    from transformers import BertConfig, BertForSequenceClassification, BertTokenizer

    root.mkdir()
    torch.manual_seed(456)
    config = BertConfig(vocab_size=len(WORDS), hidden_size=12, num_hidden_layers=1,
                        num_attention_heads=3, intermediate_size=24, max_position_embeddings=4 if tiny else 16)
    config._attn_implementation = "eager"
    model = BertForSequenceClassification(config).eval()
    model.save_pretrained(root / "reference", safe_serialization=True)
    headers = header_snapshot(root / "reference", root / "snapshot")
    tokenizer = BertTokenizer(vocab={word: i for i, word in enumerate(WORDS)}, model_max_length=32)
    tokenizer.save_pretrained(root / "processor")
    options = ({"text": "Bonjour le monde !"} if tiny else
               {"text": "Bonjour le monde !", "textPair": "Un exemple de texte en français.", "maxLength": 11})
    save(root / "request.json", {
        "version": 1, "source": {"kind": "transformers", "path": "snapshot", "revision": "a" * 40,
                                 "externalWeights": headers, "processor": options}
    })
    values = tokenizer(options["text"], text_pair=options.get("textPair"), truncation=True, return_tensors="pt",
                       max_length=min(config.max_position_embeddings, options.get("maxLength", 512)))
    for name, value in values.items():
        np.save(root / f"{name}.npy", value.numpy(), allow_pickle=False)
    with torch.no_grad():
        expected(root, {"logits": model(**values).logits})
    return model, tokenizer, values


def capture(root: Path, output="out"):
    request = read_request(root / "request.json", None, True)
    result = root / output
    result.mkdir()
    extra = run(request, True, False, Limits(), result)
    manifest = validate(result, True, Limits(), processor=extra["processor"])
    return manifest, {"ok": True, "manifest": "manifest.json", "model": "model.onnx"} | extra


def generate(root: Path, tiny=False):
    model, tokenizer, values = make(root, tiny)
    manifest, reply = capture(root)
    assert reply["processor"]["tokens"] == {name: x.tolist()[0] for name, x in values.items()}
    save(root / "reply.json", reply)
    attach_payload(root)
    engine, _ = session(root / "out")
    errors = []
    for inputs in (values, tokenizer("Bonjour", return_tensors="pt")):
        with torch.no_grad():
            logits = model(**inputs).logits.numpy()
        errors.append(compare(engine, {k: v.numpy() for k, v in inputs.items()}, {"logits": logits}))
    save(root / "parity.json", errors)
    return manifest, reply


if __name__ == "__main__":
    generate(Path(sys.argv[1]).resolve() / "processor-text")
