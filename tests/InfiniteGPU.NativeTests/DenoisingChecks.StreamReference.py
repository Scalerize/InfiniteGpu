"""Offline PyTorch references for 'denoising --streams <dir>'.

Run Python -I -B DenoisingChecks.StreamReference.py CHECKOUT NEW_DIRECTORY.
Use the local Wan checkout and packages from DenoisingChecks.Reference.py plus
the following files in the same checkout. No third-party model is downloaded.

  wan_video_dit.py = diffsynth/models/wan_video_dit.py from diffsynth 2.0.2
  unityvideo/ = JIA-Lab-research/UnityVideo at e79e9b6bd1c498dd919dceb4cdea47e20417bf70
  krea/ = krea-ai/realtime-video at acf4b7b4e1a3049a0e04782e751d12203334038d

Load only verified definitions from the public implementations. The causal
test compares a real per-layer key/value cache with the memory-bounded C#
implementation that recomputes its prefix. Both use the fixed first frame.
"""
import ast
import copy
import functools
import hashlib
import json
import math
from pathlib import Path
import runpy
import sys
import warnings
from typing import Optional, Tuple

from einops import rearrange
from safetensors.torch import save_file
import torch
from torch import nn
import torch.nn.functional as F

COMMON = runpy.run_path(str(Path(__file__).with_name("DenoisingChecks.Reference.py")))
SOURCES = {
    "wan_video_dit.py": "ac630418eb18a1bd40e44cdaee75bcd940bec9d2a21be512a1b300fe1b555adf",
    "unityvideo/model.py": "28aa982824f5fe0f1fcdbfa038f5c3a5b2fa201f07a120897f57477623ea756d",
    "unityvideo/inference.py": "be5756ee1868940f7bcf6fabe1c73dbe286342523e7e93b9a2cd9d202d1b6863",
    "krea/wan/modules/model.py": "5235174a4ce14c785fa1bfee1fc426a037e8671142020495b971bb27cd85c0c4",
    "krea/wan/modules/causal_model.py": "56141137e31d27942beedb2955e811aa48a54baaf14c5e0a93d8bb970d394a8f",
    "krea/utils/scheduler.py": "4194ef1324bb06527621749c7f9a82f431ccf011823aa65099cb7bdf116b642e",
    "krea/v2v.py": "b8f9dcdbe434a49b8f2364a0b585dca40eea24d7307f36b2c6818cf2b11237d7",
}


def definitions(root, name, env, only=None):
    source = (root / name).read_text(encoding="utf-8").rstrip().encode("utf-8") + b"\n"
    if hashlib.sha256(source).hexdigest() != SOURCES[name]:
        raise ValueError(f"{name} differs from the pinned test source")
    # Replace the fixed GPU and production patch grid by CPU and the test grid.
    source = source.replace(b"torch.cuda.current_device()", b"'cpu'")
    source = source.replace(b"frame_seqlen = 1560", b"frame_seqlen = 8")
    tree = ast.parse(source, filename=name)
    tree.body = [node for node in tree.body if isinstance(node, (ast.ClassDef, ast.FunctionDef))
                 and (only is None or node.name in only)]
    exec(compile(tree, filename=name, mode="exec"), env)


def text_context(folder, model, ids):
    negative, prompt = (model(torch.tensor([tokens]))[0] for tokens in (ids, [3, 6, 10, 1]))
    pair = torch.stack([F.pad(row, (0, 0, 0, 12 - len(row))) for row in (negative, prompt)])
    COMMON["save_tensor"](folder / "text.f32", pair)
    return pair


def paired(root, folder, model_config, encoder):
    env = dict(globals(), FLASH_ATTN_2_AVAILABLE=False, FLASH_ATTN_3_AVAILABLE=False, SAGE_ATTN_AVAILABLE=False,
               MODALITIES=("depth", "raft", "segmentation", "skeleton", "densepose"))
    definitions(root, "wan_video_dit.py", env)
    definitions(root, "unityvideo/model.py", env)
    definitions(root, "unityvideo/inference.py", env, {"denoise"})
    config = {k: v for k, v in model_config.items() if k not in ("model_type", "text_len")}
    model = env["UnifiedWanModel"](env["WanModel"](**config, patch_size=(1, 2, 2),
                                                   eps=1e-6, has_image_input=False)).eval()
    nn.init.normal_(model.flow_in.weight, std=0.1)
    nn.init.normal_(model.modality_embeddings["depth"], std=0.1)
    nn.init.normal_(model.flow_head.head.weight, std=0.15)
    target = folder / "weights" / "inference.safetensors"
    target.parent.mkdir()
    save_file(model.state_dict(), target)
    digest = hashlib.sha256(target.read_bytes()).hexdigest()
    COMMON["save_json"](folder / "config.json", {
        "architecture": "UnifiedWanModel", "base_model": "local/components",
        "checkpoint_sha256": {"ema": digest}, "tasks": ["text2all"], "modalities": list(env["MODALITIES"])
    })
    contexts = text_context(folder, encoder, [0] * 11 + [1])
    generator = torch.Generator().manual_seed(42)
    rgb, auxiliary = (torch.randn(1, 48, 3, 2, 4, generator=generator) for _ in range(2))
    rgb, _ = env["denoise"](model, rgb, auxiliary, contexts[1:], contexts[:1], "depth", 5, True, True)
    return rgb


def causal(root, folder, config, encoder):
    env = dict(globals(), ModelMixin=nn.Module, ConfigMixin=type("ConfigMixin", (), {}), BlockMask=object,
               register_to_config=COMMON["register_to_config"], SAGEATTN_AVAILABLE=False, SAGE_ATTN_AVAILABLE=False,
               FLASH_ATTN_2_AVAILABLE=True, FLASH_ATTN_3_AVAILABLE=False, flash_attention=COMMON["flash_attention"],
               attention=COMMON["flash_attention"])
    definitions(root, "krea/wan/modules/model.py", env, {"WanSelfAttention", "WanT2VCrossAttention", "WanLayerNorm",
                                                        "WanRMSNorm", "sinusoidal_embedding_1d", "rope_params"})
    env["WAN_CROSSATTENTION_CLASSES"] = {"t2v_cross_attn": env["WanT2VCrossAttention"]}
    definitions(root, "krea/wan/modules/causal_model.py", env)
    definitions(root, "krea/utils/scheduler.py", env, {"FlowMatchScheduler"})
    definitions(root, "krea/v2v.py", env, {"get_denoising_schedule"})
    model = env["CausalWanModel"](**config).eval()
    nn.init.normal_(model.head.head.weight, std=0.07)
    target = folder / "transformer"
    target.mkdir()
    save_file(model.state_dict(), target / "diffusion_pytorch_model.safetensors")
    COMMON["save_json"](target / "config.json", {"_class_name": "CausalWanModel", **config})
    index = dict(_class_name="WanModularPipeline", _blocks_class_name="WanRTBlocks",
                 num_frames_per_block=3, kv_cache_num_frames=3)
    for role, library, kind in (("text_encoder", "transformers", "UMT5EncoderModel"),
                                ("tokenizer", "transformers", "T5TokenizerFast"),
                                ("vae", "diffusers", "AutoencoderKLWan"),
                                ("scheduler", "diffusers", "UniPCMultistepScheduler"),
                                ("transformer", "diffusers", "AutoModel")):
        repo = "local/fixture" if role == "transformer" else "local/components"
        index[role] = [None, None, dict(type_hint=[library, kind], repo=repo, subfolder=role)]
    COMMON["save_json"](folder / "modular_model_index.json", index)
    prompt = text_context(folder, encoder, [1])[1:]
    scheduler = env["FlowMatchScheduler"](shift=5, sigma_min=0.0, extra_one_step=True)
    scheduler.set_timesteps(1000, training=True)
    times = env["get_denoising_schedule"](F.pad(scheduler.timesteps, (0, 1)), 1.0, 5)
    generator = torch.Generator().manual_seed(42)
    trajectory = torch.randn((1, 9, 16, 4, 8), generator=generator)
    cross = [dict(is_init=False) for _ in model.blocks]
    for first in range(0, 9, 3):
        cache = [dict(k=torch.zeros(1, 48, 3, 8), v=torch.zeros(1, 48, 3, 8),
                      global_end_index=0, local_end_index=0) for _ in model.blocks]

        def predict(sample, t, offset):
            return model(sample.transpose(1, 2), t=t.expand(1, 3), context=prompt, seq_len=24,
                         kv_cache=cache, crossattn_cache=cross, current_start=offset).transpose(1, 2)

        if first:
            history = torch.cat((trajectory[:, :1], trajectory[:, first - 2:first]), 1)
            predict(history, torch.tensor(0.), 0)
        sample = trajectory[:, first:first + 3]
        for i, t in enumerate(times):
            velocity = predict(sample, t, 24 if first else 0)
            sigma = scheduler.sigmas[(scheduler.timesteps - t).abs().argmin()]
            clean = (sample.double() - sigma.double() * velocity.double()).float()
            if i + 1 < len(times):
                noise = torch.randn(*clean.flatten(0, 1).shape, generator=generator)
                sample = scheduler.add_noise(clean.flatten(0, 1), noise, times[i + 1].expand(3)).unsqueeze(0)
        trajectory[:, first:first + 3] = clean
    return trajectory[:, :7].transpose(1, 2)


@torch.inference_mode()
def generate(root, output):
    refs = {name: COMMON["load_reference"](root, name) for name in COMMON["SOURCES"]}
    for kind, variant, z in (("paired", "ti2v", 48), ("causal", "t2v", 16)):
        COMMON["generate"](refs, output, variant)
        folder = output / kind
        folder.mkdir()
        source = output / variant / "source"

        def restore(module, name):
            module.load_state_dict(torch.load(source / name, map_location="cpu", weights_only=True))
            return module.eval()

        encoder = restore(refs["modules/t5.py"].T5Encoder(vocab=32, dim=16, dim_attn=16, dim_ffn=24,
                          num_heads=2, num_layers=2, num_buckets=8, shared_pos=False, dropout=0), "aux_b.pth")
        module = refs["modules/vae2_2.py" if z == 48 else "modules/vae2_1.py"]
        codec = restore(module.WanVAE_(dim=8, z_dim=z, temperal_downsample=[False, True, True],
                                      **({"dec_dim": 8} if z == 48 else {})), "aux_a.pth")
        settings = json.loads((source / "config.json").read_bytes())
        settings.pop("_class_name")
        samples = (paired if kind == "paired" else causal)(root, folder, settings, encoder)
        COMMON["save_tensor"](folder / "text.latents.f32", samples)
        decoded = codec.decode(samples, [module.mean, module.std.reciprocal()])
        COMMON["save_tensor"](folder / "text.frames.f32", decoded)
        print(kind, samples.shape, decoded.shape)


if __name__ == "__main__":
    torch.set_num_threads(1)
    warnings.filterwarnings("ignore", message=".*CUDA is not available.*")
    target = Path(sys.argv[2])
    target.mkdir(parents=True)
    generate(Path(sys.argv[1]), target)
