"""Build offline fixtures for 'denoising --native <dir>' using the reference PyTorch modules.

    python -I -B tests/InfiniteGPU.NativeTests/DenoisingChecks.Reference.py <Wan2.2 checkout> <new directory>

The local upstream checkout must be Wan-Video/Wan2.2 at commit
1ea34ff48f87168174e12956e200b1d908b1c5ff. Only the five checksum-verified sources below
are used. No network, real checkpoint, CUDA hardware or Diffusers install is needed.
Requires numpy, torch, einops, pillow, safetensors and tokenizers.
WAN_CHECKPOINT_ADAPTERS=1 generates GGUF + LoRA oracles for --checkpoint-adapters.
"""

import ast
import hashlib
import inspect
import json
import logging
import math
import os
from pathlib import Path
import runpy
import sys
from types import SimpleNamespace
from typing import List, Optional, Tuple, Union
import warnings

from einops import rearrange
import numpy as np
from PIL import Image
from safetensors.torch import save_file
from tokenizers import Tokenizer, models, pre_tokenizers, processors
import torch
from torch import nn
import torch.nn.functional as F

SOURCES = {
    "modules/model.py": "8b39115298ca7322806c19b3165b3f435a94fe4a58f0624aec24f8e7f4997432",
    "modules/t5.py": "8b0cebf3192c542f92a344255a06c203df3ba24160715899a055cc8de0cd930f",
    "modules/vae2_1.py": "d0dfe9eccd0cdbcb37ffde9887579be58f4c1bb6fc2dbb1b72e8916e170df180",
    "modules/vae2_2.py": "eab5ce4aa1ce03af2978f2a8e8364c419f5fbb8535d265ac86b0b02ddcf0c1f6",
    "utils/fm_solvers_unipc.py": "0dec8c7ed17f6f2049275c6848113314da6ccec1c8db5bdc89df43c05c6038d9",
}


def flash_attention(q, k, v, k_lens=None, window_size=(-1, -1)):
    # Our miniature examples have full-length attention and no padding.
    assert window_size == (-1, -1)
    assert k_lens is None or k_lens.tolist() == [k.size(1)]
    heads = (x.transpose(1, 2) for x in (q, k, v))
    return F.scaled_dot_product_attention(*heads).transpose(1, 2)


def register_to_config(init):
    def wrapper(self, *args, **kwargs):
        config = inspect.signature(init).bind(self, *args, **kwargs)
        config.apply_defaults()
        self.config = SimpleNamespace(**config.arguments)
        init(self, *args, **kwargs)
    return wrapper


def load_reference(root, name):
    path = root / "wan" / name
    source = path.read_text(encoding="utf-8").rstrip().encode("utf-8") + b"\n"
    if hashlib.sha256(source).hexdigest() != SOURCES[name]:
        raise ValueError(f"{path} differs from the pinned test source")
    tree = ast.parse(source, filename=str(path))
    env = dict(globals(), ModelMixin=nn.Module, ConfigMixin=type("ConfigMixin", (), {}),
               SchedulerMixin=type("SchedulerMixin", (), {}), SchedulerOutput=tuple,
               KarrasDiffusionSchedulers=[], CACHE_T=2, amp=torch.cuda.amp)

    # Model definitions only. The upstream convenience wrappers import the tokenizer,
    # initialize CUDA and load files. Extract just the fixed VAE statistics from them.
    for node in tree.body:
        if isinstance(node, ast.ClassDef) and node.name in ("Wan2_1_VAE", "Wan2_2_VAE"):
            for item in ast.walk(node):
                if isinstance(item, ast.Assign) and isinstance(item.targets[0], ast.Name):
                    key = item.targets[0].id
                    if key in ("mean", "std"):
                        value = item.value.args[0] if isinstance(item.value, ast.Call) else item.value
                        env[key] = torch.tensor(ast.literal_eval(value))
    tree.body = [node for node in tree.body if isinstance(node, (ast.ClassDef, ast.FunctionDef))
                 and node.name not in ("T5EncoderModel", "Wan2_1_VAE", "Wan2_2_VAE")]
    exec(compile(tree, filename=str(path), mode="exec"), env)
    return SimpleNamespace(**env)


def save_json(path, data):
    path.write_text(json.dumps(data), encoding="utf-8")


def save_tensor(path, value):
    assert torch.isfinite(value).all()
    value.contiguous().numpy().astype("<f4").tofile(path)


def save_denoiser(folder, model, config):
    folder.mkdir(exist_ok=True)
    save_json(folder / "config.json", {"_class_name": "WanModel", **config})
    entries = list(model.state_dict().items())
    weight_map = {}
    for i in range(2):
        chunk = dict(entries[i::2])
        name = f"diffusion_pytorch_model-{i + 1:05d}-of-00002.safetensors"
        save_file(chunk, folder / name)
        weight_map.update({key: name for key in chunk})
    save_json(folder / "diffusion_pytorch_model.safetensors.index.json", {"weight_map": weight_map})


def prepare_image(folder, w, h):
    y, x = np.indices((h + 9, w + 23))
    source = np.stack([x * 3, y * 7, (x + y) * 5], -1).astype(np.uint8)
    frame = Image.fromarray(source)
    frame.save(folder / "input.png")
    scale = max(w / frame.width, h / frame.height)
    frame = frame.resize((round(frame.width * scale), round(frame.height * scale)), Image.Resampling.LANCZOS)
    x, y = (frame.width - w) // 2, (frame.height - h) // 2
    crop = np.array(frame.crop((x, y, x + w, y + h)))
    return (torch.from_numpy(crop).float().permute(2, 0, 1) / 255 - 0.5).div(0.5)[None, :, None]


def pack_fp8(folder, experts):
    packed = {}

    def quantize(x, scale):
        return (x / scale).clamp(-448, 448).to(torch.float8_e4m3fn)

    def prepare_input(module, args):
        return (quantize(args[0], input_scale).float() * input_scale,)

    # Keep one full precision layer and one FP8 layer in each expert. The fixture
    # contains the encoded matrices as well as the two independent calibration scales.
    input_scale = torch.tensor(1.0 / 32.0)
    operators = {
        "self_attn.q": "attn1.to_q", "self_attn.k": "attn1.to_k",
        "self_attn.v": "attn1.to_v", "self_attn.o": "attn1.to_out.0",
        "cross_attn.q": "attn2.to_q", "cross_attn.k": "attn2.to_k",
        "cross_attn.v": "attn2.to_v", "cross_attn.o": "attn2.to_out.0",
        "ffn.0": "ffn.net.0.proj", "ffn.2": "ffn.net.2",
    }
    for role, expert in zip(("transformer", "transformer_2"), experts):
        for origin, target in operators.items():
            linear = expert.blocks[1].get_submodule(origin)
            name = role + ".blocks.1." + target
            scale = linear.weight.abs().max() / 448
            quantized = quantize(linear.weight, scale)
            packed[name + ".weight"] = quantized
            packed[name + ".weight_scale"] = scale
            packed[name + ".input_scale"] = input_scale.clone()
            linear.weight.copy_(quantized.float() * scale)
            linear.register_forward_pre_hook(prepare_input)
    folder.mkdir()
    save_file(packed, folder / "model.safetensors")


save_gguf = runpy.run_path(str(Path(__file__).with_name("DenoisingChecks.GgufReference.py")))["save_gguf"]


def adapt_quantized(folder, experts):
    # save_gguf has already replaced the private PyTorch matrices by the
    # dequantized Q4 values, leaving the bytes of the base unchanged.
    values = {}
    with torch.random.fork_rng(devices=[]):
        torch.manual_seed(712)
        for i, expert in enumerate(experts):
            prefix = "transformer." if i == 0 else "transformer_2."
            for name in ("blocks.0.self_attn.q", "blocks.1.ffn.2", "head.head"):
                weight = expert.get_submodule(name).weight
                a = torch.randn(3, weight.shape[1]) * .012
                b = torch.randn(weight.shape[0], 3) * .014
                weight.add_(b @ a)  # .75 * alpha / rank = .75 * 4 / 3
                values[prefix + name + ".lora_A.weight"] = a
                values[prefix + name + ".lora_B.weight"] = b
    directory = folder / "adapters"
    directory.mkdir()
    save_file(values, directory / "video.safetensors")


@torch.inference_mode()
def generate(refs, output, variant):
    torch.manual_seed(47)
    ti2v, dual = variant in ("ti2v", "gguf"), variant in ("dual", "fp8", "dual-gguf")
    gguf = variant.endswith("gguf")
    z, stride = (48, 16) if ti2v else (16, 8)
    width, height, frames, steps = 64, 32, 9, 5
    folder = output / variant
    snapshot = folder / "source"
    tokens = snapshot / "google" / "umt5-xxl"
    tokens.mkdir(parents=True)
    vocab = {"<unk>": 0, "</s>": 1, **{f"v{i}": i + 2 for i in range(30)}}
    tokenizer = Tokenizer(models.WordLevel(vocab, unk_token="<unk>"))
    tokenizer.pre_tokenizer = pre_tokenizers.WhitespaceSplit()
    tokenizer.post_processor = processors.TemplateProcessing(single="$A </s>", special_tokens=[("</s>", 1)])
    tokenizer.save(str(tokens / "tokenizer.json"))
    save_json(tokens / "tokenizer_config.json", {"eos_token": "</s>", "unk_token": "<unk>"})
    text = refs["modules/t5.py"].T5Encoder(vocab=32, dim=16, dim_attn=16, dim_ffn=24,
                                          num_heads=2, num_layers=2, num_buckets=8,
                                          shared_pos=False, dropout=0).eval()
    torch.save(text.state_dict(), snapshot / "aux_b.pth")
    source = refs[f"modules/vae2_{2 if ti2v else 1}.py"]
    codec = source.WanVAE_(dim=8, z_dim=z, temperal_downsample=[False, True, True],
                           **({"dec_dim": 8} if ti2v else {})).eval()
    scale = [source.mean, source.std.reciprocal()]
    torch.save(codec.state_dict(), snapshot / "aux_a.pth")

    config = dict(model_type="ti2v" if ti2v else "t2v", text_len=12, in_dim=z, out_dim=z,
                  dim=24, ffn_dim=40, freq_dim=12, text_dim=16, num_heads=3, num_layers=2)
    if gguf:
        config.update(dim=256, ffn_dim=256, num_heads=16)
    dit = []
    for path in (["high_noise_model", "low_noise_model"] if dual else [""]):
        model = refs["modules/model.py"].WanModel(**config).eval()
        # The reference initializes the final projection to zero before loading weights.
        nn.init.normal_(model.head.head.weight, std=0.07)
        save_denoiser(snapshot / path, model, config)
        if gguf:
            role = "HighNoise" if path == "high_noise_model" else "LowNoise"
            target = role + "/Small-" + role if dual else "Small"
            save_gguf(folder / "quantized" / (target + "-Q4_K_M.gguf"), model.state_dict())
        dit.append(model)
    if gguf and os.environ.get("WAN_CHECKPOINT_ADAPTERS"):
        adapt_quantized(folder, dit)
    if variant == "fp8":
        pack_fp8(folder / "packed", dit)

    prompts = [text(torch.tensor([ids]))[0] for ids in ([0, 1], [3, 6, 10, 1])]
    save_tensor(folder / "text.f32", torch.stack([F.pad(p, (0, 0, 0, 12 - len(p))) for p in prompts]))
    frame = codec.encode(prepare_image(folder, width, height), scale) if ti2v else None
    if frame is not None:
        save_tensor(folder / "image.f32", frame)
    for image in ([False, True] if ti2v else [False]):
        key = "image" if image else "text"
        generator = torch.Generator(device="cpu").manual_seed(42)
        samples = torch.randn((1, z, 1 + (frames - 1) // 4, height // stride, width // stride), generator=generator)
        schedule = refs["utils/fm_solvers_unipc.py"].FlowUniPCMultistepScheduler()
        schedule.set_timesteps(steps, device="cpu", shift=12.0 if dual else 5.0)
        first = (height // stride // 2) * (width // stride // 2)
        count = first * samples.shape[2]
        for t in schedule.timesteps:
            low = dual and t.item() < 875
            guidance = (3 if low else 4) if dual else 5
            times = t.expand(1, count).clone()
            if image:
                times[:, :first] = 0
                samples[:, :, :1] = frame
            negative, positive = (dit[int(low)](list(samples), t=times, context=[p], seq_len=count)[0]
                                  for p in prompts)
            prediction = negative + guidance * (positive - negative)
            samples = schedule.step(prediction[None], t, samples, return_dict=False)[0]
            if image:
                samples[:, :, :1] = frame
        save_tensor(folder / f"{key}.latents.f32", samples)
        save_tensor(folder / f"{key}.frames.f32", codec.decode(samples, scale))
        print(variant, key, schedule.timesteps.tolist(), tuple(samples.shape))


if __name__ == "__main__":
    if len(sys.argv) != 3:
        raise SystemExit("Expected <local Wan2.2 checkout> <new fixture directory>")
    torch.set_num_threads(1)
    warnings.filterwarnings("ignore", message=".*CUDA is not available.*")
    modules = {name: load_reference(Path(sys.argv[1]), name) for name in SOURCES}
    output_dir = Path(sys.argv[2])
    output_dir.mkdir(parents=True)
    variants = ("ti2v", "t2v", "dual", "fp8", "gguf", "dual-gguf")
    if os.environ.get("WAN_CHECKPOINT_ADAPTERS"):
        variants = variants[-2:]
    for kind in variants:
        generate(modules, output_dir, kind)
