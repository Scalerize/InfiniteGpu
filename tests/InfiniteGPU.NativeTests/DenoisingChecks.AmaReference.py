"""Independent lossless flat test encoder for DenoisingChecks.PackedReference.py.
Layout per AmaLS367/AmaFloat d208609efd59dc9052a52b19183328f0b341a1f9,
amafloat-torch/src/lib.rs and kernels/flat.cu. No CUDA or model files.
"""
from copy import deepcopy
import json
import struct
import numpy as np
from safetensors.torch import save_file
import torch


def codebook(high):
    # A fixture needs a prefix code, not an optimal encoder. Frequently
    # occurring symbols use 1 and 5 bits, all remaining leaves use 8 bits.
    counts = np.bincount(high.ravel(), minlength=256)
    order = np.argsort(-counts, kind="stable")
    if (counts > 0).sum() <= 73:
        lengths = {int(k): (1 if i == 0 else 5 if i <= 8 else 8) for i, k in enumerate(order[:73])}
    else:
        lengths = {i: 8 for i in range(256)}
    codes, table = {}, []
    for symbol in sorted(lengths, key=lambda k: (lengths[k], k)):
        size = lengths[symbol]
        codes[symbol] = f"{len(table):08b}"[:size]
        table += [(symbol << 8) | size] * (1 << (8 - size))
    assert len(table) == 256
    return codes, np.asarray(table, dtype="<u2").tobytes()


def flat(value, groups_per_slice=3):
    bits = value.contiguous().view(torch.int16).numpy().view("<u2").ravel()
    padded = np.pad(bits, (0, -len(bits) % 1024))
    high = (padded >> 8).reshape(-1, 128, 8)
    codes, lookup = codebook(high)
    groups = len(high)
    slices = (groups + groups_per_slice - 1) // groups_per_slice
    stream = bytearray()
    offsets = [0]
    for s in range(slices):
        batch = high[s * groups // slices:(s + 1) * groups // slices]
        sequences = ["".join(codes[int(symbol)] for symbol in lane.ravel()) for lane in batch.transpose(1, 0, 2)]
        width = max(2, (max(map(len, sequences)) + 31) // 32)
        for word in range(width):
            for seq in sequences:
                stream += struct.pack("<I", int(seq[word * 32:(word + 1) * 32].ljust(32, "0"), 2))
        offsets.append(len(stream) // 4)
    stream += bytes(512 * 4)
    body = bytearray(lookup)
    body += np.asarray(offsets, dtype="<u4").tobytes()
    body += bytes(-len(body) % 256)
    start = len(body)
    body += stream
    low = len(body)
    body += (padded & 255).astype("uint8").tobytes()
    spec = dict(shape=list(value.shape), stride=[value.shape[1], 1], n=len(bits), rows=groups * 4,
                slices=slices, offsets=[0, 512, start, low],
                src="f16" if value.dtype == torch.float16 else "bf16", tied=[], grid=None)
    return torch.frombuffer(body, dtype=torch.uint8), spec


def generate(root, model, vae, prompt, render, joined):
    folder = root / "states"
    folder.mkdir(exist_ok=True)
    for name, dtype in (("lossless", torch.bfloat16), ("separate", torch.float16)):
        target = deepcopy(model)
        for key, layer in target.named_modules():
            if isinstance(layer, torch.nn.Linear) and key.startswith(("transformer_blocks.", "token_refiner.",
                                                                      "context_embedder", "norm_out.")):
                layer.weight.copy_(layer.weight.to(dtype).float())
        state = joined(target) if name == "lossless" else target.state_dict()
        tensors, schema = {}, {}
        for module, data in state.items():
            selected = module.startswith(("transformer_blocks.", "blocks.", "token_refiner.", "context_embedder.",
                                          "norm_out.", "condition_proj.", "final_layer.adaln_proj."))
            if not selected or data.ndim != 2 or not module.endswith(".weight"):
                tensors[module] = data
                continue
            key = module[:-7]
            tensors["amaf::" + key], schema[key] = flat(data.to(dtype))
        save_file(tensors, folder / (name + ".safetensors"), metadata={"amafloat": json.dumps(schema)})
        (root / name).mkdir()
        render(root / name, None, vae, prompt, target)
        if name == "lossless":
            first = next(iter(schema))
            schema[first]["offsets"][2] += 4
            save_file(tensors, folder / "offset.safetensors", metadata={"amafloat": json.dumps(schema)})
