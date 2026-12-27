"""Offline torch.save reference for --tied-checkpoint. No external files or code."""
import argparse
import json
from pathlib import Path
import zipfile


def save(root, model, duplicate):
    import torch

    root.mkdir(parents=True, exist_ok=False)
    model.config.to_json_file(root / "config.json", use_diff=False)
    state = model.state_dict()
    embedding = state["transformer.wte.weight"]
    head = "lm_head.weight"
    assert state[head].data_ptr() == embedding.data_ptr()
    if duplicate:
        # Same shape and even the same values. A header cannot establish that
        # two different physical ranges are equal, so guessing is forbidden.
        state[head] = state[head].clone()

    file = root / "pytorch_model.bin"
    torch.save(state, file)
    # Independent byte locations from the reference library. The test HTTP
    # handler checks that capture never needs to see these parameter bytes.
    reader = torch._C.PyTorchFileReader(str(file))
    with zipfile.ZipFile(file) as checkpoint:
        spans = []
        for record in reader.get_all_records():
            if record.startswith("data/"):
                entry = checkpoint.getinfo(f"{file.stem}/{record}")
                assert entry.compress_type == zipfile.ZIP_STORED
                spans.append([reader.get_record_offset(record), entry.file_size])
    assert len(spans) == len(state) - int(not duplicate)
    (root / "regions.json").write_text(json.dumps(sorted(spans)) + "\n", encoding="utf-8")
    print(f"{root.name} nameCount={len(state)} distinctRegions={len(spans)} bytes={file.stat().st_size}")


def generate(root):
    import numpy as np
    import torch
    from transformers import GPT2Config, GPT2LMHeadModel

    torch.set_num_threads(1)
    torch.manual_seed(741)
    config = GPT2Config(vocab_size=64, n_positions=64, n_embd=32, n_inner=64,
                        n_layer=2, n_head=4, tie_word_embeddings=True,
                        bos_token_id=1, eos_token_id=2, pad_token_id=0, use_cache=False)
    config._attn_implementation = "eager"
    model = GPT2LMHeadModel(config).eval()
    shared = root / "shared"
    save(shared, model, False)
    save(root / "clone", model, True)
    with torch.inference_mode():
        total = 0
        for index, (batch, steps) in enumerate(((3, 11), (1, 3), (4, 7))):
            ids = torch.arange(batch * steps).view(batch, steps) * 7
            ids = 3 + (ids + 19 * index) % (config.vocab_size - 3)
            mask = torch.ones_like(ids)
            for row in range(1, batch):
                mask[row, -(1 + row % (steps - 1)):] = 0
            values = dict(input_ids=ids, attention_mask=mask)
            logits = model(**values).logits
            assert tuple(logits.shape) == (batch, steps, config.vocab_size)
            assert torch.isfinite(logits).all()
            for name, tensor in {**values, "logits": logits}.items():
                np.save(shared / f"{index}-{name}.npy", tensor.contiguous().numpy(), allow_pickle=False)
            total += logits.numel()
    print(f"PASS {total} reference logits across three input shapes, torch={torch.__version__}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    generate(parser.parse_args().directory)
