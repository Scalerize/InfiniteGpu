"""Tiny random models, greedy references and an offline tokenizer for both LM families."""

from __future__ import annotations

import json
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from processor_fixtures import capture
from fixtures import expected, header_snapshot, save
from interop import compare, session
from library_fixtures import attach_payload

import numpy as np
import torch

WORDS = ("[PAD] [BOS] [EOS] [UNK] jour rouge ciel chat nuages le terre mer lune fleurs "
         "sur toit soleil vent un la de soir une en").split()


def make_model(paired: bool):
    from transformers import GPT2Config, GPT2LMHeadModel, T5Config, T5ForConditionalGeneration

    torch.manual_seed(187)
    common = dict(vocab_size=len(WORDS), eos_token_id=2, pad_token_id=0, use_cache=False)
    if paired:
        cls = T5ForConditionalGeneration
        config = T5Config(d_model=8, d_kv=4, d_ff=16, num_layers=1, num_decoder_layers=1, num_heads=2,
                          decoder_start_token_id=0, dropout_rate=0, **common)
    else:
        cls = GPT2LMHeadModel
        config = GPT2Config(n_layer=1, n_head=2, n_embd=8, n_inner=16, n_positions=32, n_ctx=32,
                            bos_token_id=1, **common)
    config._attn_implementation = "eager"
    model = cls(config).eval()
    if not paired:
        # Keep a visible nonspecial continuation in the decoding fixture.
        with torch.no_grad():
            model.get_output_embeddings().weight[:4].zero_()
    return model


def make_tokenizer():
    from tokenizers import Tokenizer, models, pre_tokenizers
    from transformers import PreTrainedTokenizerFast

    raw = Tokenizer(models.WordLevel({word: i for i, word in enumerate(WORDS)}, unk_token="[UNK]"))
    raw.pre_tokenizer = pre_tokenizers.Whitespace()
    return PreTrainedTokenizerFast(tokenizer_object=raw, bos_token="[BOS]", eos_token="[EOS]", pad_token="[PAD]",
                                   unk_token="[UNK]", model_input_names=["input_ids", "attention_mask"],
                                   model_max_length=32)


def oracle(model, inputs, steps, settings):
    from transformers import GenerationConfig

    defaults = dict(eos_token_id=2, pad_token_id=0, use_cache=False, do_sample=False)
    paired = model.config.is_encoder_decoder
    defaults.update({"decoder_start_token_id": 0} if paired else {"bos_token_id": 1})
    profile = GenerationConfig(**(defaults | settings))
    with torch.no_grad():
        tokens = model.generate(**inputs, max_new_tokens=steps, generation_config=profile)
    generated = tokens[:, 1 if paired else inputs["input_ids"].shape[1]:]
    ids = torch.full((len(tokens), steps), profile.pad_token_id, dtype=torch.int64)
    ids[:, :generated.shape[1]] = generated
    eos = profile.eos_token_id
    eos = eos if isinstance(eos, list) else [eos]
    counts = [next((n + 1 for n, value in enumerate(row.tolist()) if value in eos), steps) for row in generated]
    return {"generated_ids": ids, "generated_length": torch.tensor(counts, dtype=torch.int64)}


def make(root: Path, paired: bool, steps=4, settings=None, *, model=None, task="auto"):
    root.mkdir()
    if model is None:
        model = make_model(paired)
    assert model.config.is_encoder_decoder == paired
    model.save_pretrained(root / "reference", safe_serialization=True)
    headers = header_snapshot(root / "reference", root / "snapshot")
    tokenizer = make_tokenizer()
    tokenizer.save_pretrained(root / "processor")
    if settings is None:
        settings = {"forced_bos_token_id": 4, "forced_eos_token_id": [7, 2]} if paired else {}
    if settings:
        for directory in ("reference", "snapshot"):
            save(root / directory / "generation_config.json", settings)
    else:
        (root / "reference" / "generation_config.json").unlink(missing_ok=True)
    options = {"text": "jour rouge", "maxLength": 16, "generation": {"maxNewTokens": steps}}
    save(root / "request.json", {
        "version": 1, "source": {"kind": "transformers", "path": "snapshot", "revision": "d" * 40,
                                 "externalWeights": headers, "task": task, "processor": options}
    })
    inputs = tokenizer(options["text"], return_tensors="pt")
    for name, value in inputs.items():
        np.save(root / f"{name}.npy", value.numpy(), allow_pickle=False)
    outputs = oracle(model, inputs, steps, settings)
    expected(root, outputs)
    active = outputs["generated_ids"][0, :outputs["generated_length"][0]]
    text = tokenizer.decode(active, skip_special_tokens=True, clean_up_tokenization_spaces=False)
    save(root / "expected-text.json", {"text": text})
    return model, tokenizer, inputs, settings


def check(engine, model, feeds, steps, settings):
    ref = oracle(model, feeds, steps, settings)
    return compare(engine, {k: v.numpy() for k, v in feeds.items()},
                   {k: v.numpy() for k, v in ref.items()}, atol=0, rtol=0)


def rotated_batch(root: Path, paired: bool):
    """Five independent prompts for the partition and migration tests."""
    from safetensors.torch import load_file

    model = make_model(paired)
    weights = load_file(root / "reference" / "model.safetensors")
    state = model.state_dict()
    assert weights and all(torch.equal(value, state[key]) for key, value in weights.items())
    options = json.loads((root / "request.json").read_bytes())["source"]["processor"]
    profile = root / "reference" / "generation_config.json"
    settings = json.loads(profile.read_bytes()) if profile.exists() else {}
    steps = options["generation"]["maxNewTokens"]
    data = {}
    destination = root / "cases" / "batch5"
    destination.mkdir(parents=True)
    for name in ("input_ids", "attention_mask"):
        x = torch.from_numpy(np.load(root / (name + ".npy"), allow_pickle=False))
        assert x.ndim == 2 and x.shape[0] == 1
        data[name] = (torch.cat([torch.roll(x, -i, dims=1) for i in range(5)], dim=0)
                      if name == "input_ids" else x.repeat(5, 1))
        np.save(destination / (name + ".npy"), data[name].numpy(), allow_pickle=False)
    outputs = oracle(model, data, steps, settings)
    for name, value in outputs.items():
        original = np.load(root / "expected" / (name + ".npy"), allow_pickle=False)
        np.testing.assert_array_equal(original, value[:1].numpy())
    expected(destination, outputs)


def generate(root: Path, paired: bool, steps=4, settings=None, *, model=None, task="auto"):
    model, tokenizer, inputs, profile = make(root, paired, steps, settings, model=model, task=task)
    manifest, reply = capture(root)
    assert reply["processor"]["tokens"] == {name: x.tolist()[0] for name, x in inputs.items()}
    save(root / "reply.json", reply)
    attach_payload(root)
    engine, _ = session(root / "out")
    errors = [check(engine, model, feeds, steps, profile) for feeds in (
        inputs, tokenizer("ciel", return_tensors="pt"),
        tokenizer(["le chat rouge", "un jour rouge"], return_tensors="pt"),
    )]
    save(root / "parity.json", errors)
    return manifest, reply


if __name__ == "__main__":
    for kind in ("causal", "seq2seq"):
        folder = Path(sys.argv[1]).resolve() / ("generation-" + kind)
        report, _ = generate(folder, kind == "seq2seq")
        rotated_batch(folder, kind == "seq2seq")
        print(json.dumps(report["capture"]["generation"]))
