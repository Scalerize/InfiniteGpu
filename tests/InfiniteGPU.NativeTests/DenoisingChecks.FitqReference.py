"""Generate independent FITQ 1.0 projection references on a synthetic transformer.
PACKED_FITQ_SPEC must be a local copy of fitq_comfy/spec.py from
IHaBiS02/ComfyUI-FITQ a2bcf58d026b52ce99f8e5274bb274e9ca26464b
(Apache-2.0, format by Morrowmake CC BY 4.0). No remote access.
"""
from pathlib import Path
from copy import deepcopy
import hashlib
import json
import runpy
import numpy as np
from safetensors.torch import save_file
import torch


def reference(path):
    source = Path(path).read_bytes().replace(b"\r\n", b"\n")
    if hashlib.sha256(source).hexdigest() != "f86ca9c6eeb9b5d5c58ca6cb509abac621821ef8d653801dc6b6a58af3804808":
        raise RuntimeError("The reference must be the pinned FITQ 1.0 specification.")
    return runpy.run_path(str(path))


def basis(size):
    h = torch.ones(1, 1)
    while len(h) < size:
        h = torch.kron(h, torch.tensor([[1., 1.], [1., -1.]]))
    return h / (size ** .5)


def generate(root, model, vae, prompt, render, joined, path):
    oracle = reference(path)
    codes = list(oracle["CODE_SPECS"].values())
    folder = root / "states"
    folder.mkdir(exist_ok=True)
    target = deepcopy(model)
    tensors = {key: value.clone() for key, value in joined(target).items()}
    rng = np.random.default_rng(312)
    names = [name for name in tensors if name.endswith((".mlp.fc1.weight", ".mlp.fc2.weight",
                                                        ".attn.qkv_proj.weight", ".attn.out_proj.weight"))]
    for i, name in enumerate(names):
        spec = codes[i % len(codes)]
        matrix = tensors[name]
        rows, columns = matrix.shape
        streams = rng.integers(0, 2**32, (rows // 16, columns // 16 * spec.W), dtype=np.uint32)
        scales = rng.uniform(.002, .02, rows).astype(np.float16)
        signs = rng.choice([-1, 1], size=columns)
        rot = min(128, columns & -columns)
        flag = dict(format="fitq", code=spec.name, unit=spec.default_unit, rot_in=rot, rot_out=1)
        tensors[name] = torch.from_numpy(streams.view(np.int32))
        tensors[name + "_sign_in"] = torch.from_numpy(oracle["pack_sign_bits"](signs).view(np.int32))
        tensors[name + "_scale"] = torch.from_numpy(scales)
        tensors[name[:-6] + "comfy_quant"] = torch.tensor(list(json.dumps(flag, separators=(",", ":")).encode()),
                                                        dtype=torch.uint8)
        tiles = oracle["decode_tiles"](spec, streams.reshape(-1, spec.W))
        q = tiles.reshape(rows // 16, columns // 16, 16, 16).transpose(0, 2, 1, 3).reshape(rows, columns)
        w = torch.from_numpy(oracle["packed_weight_f32"](spec, q, spec.default_unit, scales))
        weight = (w.reshape(-1, rot) @ basis(rot)).reshape(rows, columns) * torch.tensor(signs).float()
        key = name.replace("token_refiner.blocks.", "token_refiner.refiner_blocks.")
        if key.startswith("blocks."):
            key = "transformer_" + key
        if key.endswith("attn.qkv_proj.weight"):
            for part, tensor in zip("qkv", weight.chunk(3)):
                target.get_submodule(key.replace(".qkv_proj.weight", ".to_" + part)).weight.copy_(tensor)
            continue
        if key.endswith(".mlp.fc1.weight"):
            weight = torch.cat(weight.chunk(2)[::-1])
        dst = key[:-7].replace(".attn.out_proj", ".attn.to_out.0")
        target.get_submodule(dst.replace(".mlp.fc1", ".ff.net.0.proj").replace(".mlp.fc2", ".ff.net.2")).weight.copy_(weight)
    assert len(names) >= len(codes)
    save_file(tensors, folder / "trellis.safetensors", metadata={"format": "fitq"})
    (root / "trellis").mkdir()
    render(root / "trellis", None, vae, prompt, target)
