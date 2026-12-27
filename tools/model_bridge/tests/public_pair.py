"""Tiny, pinned reference for the same public checkpoint in two formats.

Collection is opt-in. The reference runs offline, with installed Transformers
classes and verified SafeTensors only. Never invoke code from the repository.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import urllib.request


REPO = "hf-internal-testing/tiny-random-bert"
REV = "f171d7baecaf37b5da5a3616d8833b9969753535"
FILES = {
    "config.json": (548, "54f9f0001ec62b6a53072a7c9d1b630e346ae51fca14a5799e54f0d918281872"),
    "model.safetensors": (520212, "965f02b6a7e5520fc12f710e4e3b6132f697f1c8f648819553c5ade86752d2de"),
    "onnx/model.onnx": (449599, "083459756ab4f6e37a2ebbd0c9ab4cebbda7638d2015958dd2a7ac9047588f93"),
}
SHAPES = ((3, 11), (1, 3), (4, 7))


def collect(path, name, size, digest, allow):
    if path.exists():
        if path.stat().st_size != size:
            raise ValueError(f"Bad size for {name}")
        data = path.read_bytes()
    elif allow:
        request = urllib.request.Request(
            f"https://huggingface.co/{REPO}/resolve/{REV}/{name}",
            headers={"Accept-Encoding": "identity"},
        )
        with urllib.request.urlopen(request, timeout=30) as response:
            if response.status != 200 or not response.geturl().startswith("https://"):
                raise ValueError(f"Bad response for {name}")
            data = response.read(size + 1)
    else:
        raise FileNotFoundError(f"Missing {name}. Run once with --collect.")
    if len(data) != size or hashlib.sha256(data).hexdigest() != digest:
        raise ValueError(f"Unexpected content for {name}")
    if not path.exists():
        path.parent.mkdir(parents=True, exist_ok=True)
        with path.open("xb") as target:
            target.write(data)


def reference(root):
    os.environ["HF_HUB_OFFLINE"] = "1"
    os.environ["TRANSFORMERS_OFFLINE"] = "1"
    import torch
    import transformers
    import numpy as np
    from safetensors.torch import load_file
    from transformers import BertConfig, BertModel

    torch.set_num_threads(1)
    config = BertConfig.from_json_file(root / "config.json")
    config._attn_implementation = "eager"
    model = BertModel(config).eval()
    checkpoint = load_file(str(root / "model.safetensors"))
    # Select exactly the backbone. The archive also includes several independent heads.
    keys = model.state_dict().keys()
    model.load_state_dict({k: checkpoint["bert." + k] for k in keys}, strict=True)
    records = []
    with torch.inference_mode():
        for index, (batch, steps) in enumerate(SHAPES):
            ids = torch.arange(batch * steps, dtype=torch.int64).view(batch, steps)
            ids = 5 + (ids * 79 + index * 31) % (config.vocab_size - 5)
            mask = torch.ones_like(ids)
            for row in range(batch):
                if row:
                    mask[row, -(row % (steps - 1)):] = 0
            values = dict(input_ids=ids, attention_mask=mask, token_type_ids=torch.zeros_like(ids))
            result = model(**values)
            outputs = dict(last_hidden_state=result.last_hidden_state, pooler_output=result.pooler_output)
            for name, tensor in {**values, **outputs}.items():
                if not torch.isfinite(tensor).all():
                    raise ValueError("Non-finite reference")
                np.save(root / f"{index}-{name}.npy", tensor.contiguous().numpy(), allow_pickle=False)
            records.append(dict(batch=batch, steps=steps, values=result.last_hidden_state.numel()))
    report = dict(repository=REPO, revision=REV, files=FILES, torch=torch.__version__,
                  transformers=transformers.__version__, parameters=len(keys), cases=records)
    (root / "reference.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(f"PASS {len(keys)} strict tensors, {len(records)} inputs, "
          f"{sum(x['values'] for x in records)} reference values per format")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--collect", action="store_true", help="Fetch the three pinned artifacts, 970359 bytes.")
    parser.add_argument("--files-only", action="store_true", help="Do not launch the offline PyTorch reference.")
    args = parser.parse_args()
    for asset, (length, expected) in FILES.items():
        collect(args.directory / asset, asset, length, expected, args.collect)
    print(f"Verified {len(FILES)} files at {REV}, {sum(size for size, _ in FILES.values())} bytes.")
    if not args.files_only:
        reference(args.directory)
