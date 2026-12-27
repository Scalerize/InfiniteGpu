"""Generate independent low-rank regression fixtures from the existing *synthetic* videos.

python -I -B DenoisingChecks.VideoAdapterReference.py OUT WAN COG HUNYUAN [GLYPH [PAN [SANA]]]
python -I -B DenoisingChecks.VideoAdapterReference.py --streams OUT STREAMS
python -I -B DenoisingChecks.VideoAdapterReference.py --experts OUT WAN
All inputs are outputs from DenoisingChecks.Reference, CogReference, HunyuanReference, GlyphReference,
ParallelReference and AudioVideoReference. Every expected activation comes from the
original PyTorch program, including the image path. Subtract B @ A from a
private copy of the miniature checkpoint. The worker's separate projections
must recover the unmodified model at every stage. No network or pickle loading.
"""
import hashlib
import json
from pathlib import Path
import shutil
import sys

import numpy as np
from safetensors.numpy import load_file, save_file


class Adapter:
    def __init__(self, source, root, nested=False, directory="source"):
        self.target = root / "library"
        if nested:
            self.target /= "nested"
        template = source / directory
        if sum(path.stat().st_size for path in template.rglob("*") if path.is_file()) > 32 << 20:
            raise ValueError("Use the generated miniature fixture only.")
        references = source / (directory + "-reference")
        expected = references if references.is_dir() else source
        if not (expected / "text.frames.f32").is_file():
            raise ValueError("The expected CPU reference is missing.")
        shutil.copytree(template, self.target, ignore=shutil.ignore_patterns("*.f32"))
        for part in expected.iterdir():
            if part.suffix == ".f32" or part.name == "input.png":
                shutil.copyfile(part, root / part.name)
        self.folder = root / "adapters"
        self.folder.mkdir()
        self.rng = np.random.default_rng(216)
        self.data = {}
        self.source = {}
        self.indices = {}
        self.changed = set()
        self.used = set()
        for path in self.target.rglob("*.safetensors"):
            if path.parent.name not in ("transformer", "480p_t2v", "high_noise_model", "low_noise_model", "weights") and path.parent != self.target:
                continue
            self.source[path] = {key: value.copy() for key, value in load_file(path).items()}
            role = "low." if path.parent.name == "low_noise_model" else ""
            for name in self.source[path]:
                self.indices[role + name] = (path, name)

    def update(self, module, *targets, low=False, reverse=False, comfy=False):
        originals = []
        for target in targets:
            path, key = self.indices[("low." if low else "") + target + ".weight"]
            assert (path, key) not in self.used
            self.used.add((path, key))
            self.changed.add(path)
            originals.append(self.source[path][key])
        assert all(w.dtype == np.float32 and w.ndim == 2 for w in originals)
        width = originals[0].shape[1]
        height = sum(w.shape[0] for w in originals)
        rank = 3
        a = self.rng.integers(-4, 5, size=(rank, width)).astype(np.float32) / 64
        b = self.rng.integers(-4, 5, size=(height, rank)).astype(np.float32) / 32
        product = (b @ a) * (.75 * 4 / rank)
        if reverse:
            product = np.concatenate(np.split(product, 2)[::-1])
        for w in originals:
            w -= product[:len(w)]
            product = product[len(w):]
        assert not len(product)
        down, up = (".lora_down", ".lora_up") if comfy else (".lora_A", ".lora_B")
        self.data[module + down + ".weight"] = a
        self.data[module + up + ".weight"] = b

    def save(self):
        for path in self.changed:
            save_file(self.source[path], path)
        save_file(self.data, self.folder / "video.safetensors")


def native(root, sample):
    a = Adapter(sample / "ti2v", root / "native")
    for module in ["blocks.0.self_attn.q", "blocks.0.cross_attn.k", "blocks.0.ffn.0", "head.head", "text_embedding.0"]:
        name = "lora_unet_" + module.replace(".", "_") if module in {"blocks.0.self_attn.q", "head.head"} \
            else "diffusion_model." + module
        a.update(name, module, comfy=True)
    a.save()
    b = Adapter(sample / "dual", root / "dual")
    b.update("transformer.blocks.0.attn2.to_k", "blocks.0.cross_attn.k")
    b.update("transformer_2.blocks.0.attn1.to_v", "blocks.0.self_attn.v", low=True)
    b.update("transformer_2.blocks.0.ffn.net.2", "blocks.0.ffn.2", low=True)
    b.save()
    ambiguous = {key.split(".", 1)[1]: tensor for key, tensor in b.data.items()}
    save_file(ambiguous, b.folder / "ambiguous.safetensors")


def joint(root, sample):
    a = Adapter(sample, root / "joint", nested=True)
    for target in ["transformer_blocks.0.attn1.to_q", "transformer_blocks.0.ff.net.0.proj", "patch_embed.text_proj"]:
        a.update("lora_unet_" + target.replace(".", "_"), target, comfy=True)
    path, key = a.indices["transformer_blocks.0.attn1.to_q.weight"]
    # An unreferenced but physically valid matrix and two paths with the same
    # flattened spelling must not be selectable through an adapter.
    for name in ["inactive.to_q", "transformer_blocks.0.attn1_to_k"]:
        a.source[path][name + ".weight"] = a.source[path][key].copy()
    for name, target in [("inactive", "transformer.inactive.to_q"), ("collision", "lora_unet_transformer_blocks_0_attn1_to_k")]:
        factors = {target + key[key.index(".lora_"):]: value for key, value in a.data.items()
                   if key.startswith("lora_unet_transformer_blocks_0_attn1_to_q.")}
        save_file(factors, a.folder / (name + ".safetensors"))
    a.save()


def dual_stream(root, sample, glyph):
    a = Adapter(sample, root / ("glyph" if glyph else "dual-stream"))

    def part(module, *targets, **kwargs):
        a.update("model.diffusion_model." + module, *targets, **kwargs)

    def attention(prefix, added=False):
        return [prefix + ".attn." + (("add_" + k + "_proj") if added else ("to_" + k)) for k in "qkv"]

    part("double_blocks.0.img_attn_qkv", *attention("transformer_blocks.0"))
    part("double_blocks.0.txt_attn_qkv", *attention("transformer_blocks.0", added=True))
    part("txt_in.individual_token_refiner.blocks.0.self_attn_qkv",
         *attention("context_embedder.token_refiner.refiner_blocks.0"))
    part("double_blocks.0.txt_mlp.fc2", "transformer_blocks.0.ff_context.net.2")
    part("final_layer.adaLN_modulation.1", "norm_out.linear", reverse=True)
    if glyph:
        part("byt5_in.fc1", "context_embedder_2.linear_1")
        for name, layer in [("lookup", "cond_type_embed"), ("masked", "image_embedder.linear_1")]:
            path, key = a.indices[layer + ".weight"]
            rows, columns = a.source[path][key].shape
            save_file({"transformer." + layer + ".lora_A.weight": np.ones((3, columns), np.float32),
                       "transformer." + layer + ".lora_B.weight": np.ones((rows, 3), np.float32)},
                      a.folder / (name + ".safetensors"))
    else:
        part("single_blocks.0.linear1", *attention("single_transformer_blocks.0"), "single_transformer_blocks.0.proj_mlp")
        part("single_blocks.0.linear2", "single_transformer_blocks.0.proj_out")
    a.save()


def parallel(root, sample):
    a = Adapter(sample, root / "parallel", directory="model")
    for path in ["context_embedder.1", "context_refiner.0.attn.to_q", "transformer_blocks.0.attn.to_gate_compress",
                 "transformer_blocks.0.ff_context.net.0.proj", "proj_out"]:
        a.update("transformer." + path, path)
    a.save()
    codec = sample / "ti2v" / "source"
    if sum(f.stat().st_size for f in codec.rglob("*") if f.is_file()) > 32 << 20:
        raise ValueError("Use the generated miniature fixture only.")
    shutil.copytree(codec, root / "parallel" / "ti2v" / "source")


def native_glyph(root, sample):
    a = Adapter(sample, root / "native-glyph", directory="native")
    a.update("model.diffusion_model.double_blocks.0.img_attn_qkv", *["double_blocks.0.img_attn_" + x for x in "qkv"])
    for path in ["double_blocks.0.txt_mlp.fc2", "byt5_in.fc1"]:
        a.update("model.diffusion_model." + path, path)
    # A canonical Diffusers adapter targets a shift-first destination.
    a.update("transformer.norm_out.linear", "final_layer.adaLN_modulation.1", reverse=True)
    a.save()
    source = sample / "source"
    if sum(f.stat().st_size for f in source.rglob("*") if f.is_file()) > 32 << 20:
        raise ValueError("Use the generated miniature fixture only.")
    shutil.copytree(source, root / "native-glyph" / "source")


def audiovisual(root, sample):
    a = Adapter(sample, root / "audiovisual", directory="model")
    for path in ["video.blocks.0.attn.qkv", "video.blocks.1.cross_attn.kv_linear",
                 "video.text_conditioning_projection.projection", "audio.blocks.0.attn.q",
                 "audio.blocks.1.mlp.fc1", "audio.proj_out"]:
        a.update("diffusion_model." + path, path)
    a.save()
    for part in ["visual", "audio"]:
        source = sample / part
        if sum(f.stat().st_size for f in source.rglob("*") if f.is_file()) > 32 << 20:
            raise ValueError("Use the generated miniature fixture only.")
        shutil.copytree(source, root / "audiovisual" / part)


def streams(root, sample):
    root.mkdir(exist_ok=False)
    for variant in ["ti2v", "t2v"]:
        source = sample / variant / "source"
        if sum(f.stat().st_size for f in source.rglob("*") if f.is_file()) > 32 << 20:
            raise ValueError("Use the generated miniature fixture only.")
        shutil.copytree(source, root / variant / "source")
    for mode in ["paired", "causal"]:
        a = Adapter(sample / mode, root / mode, directory=".")
        prefix = "base." if mode == "paired" else ""
        for module in ["blocks.0.self_attn.q", "blocks.0.cross_attn.k", "blocks.1.ffn.2", "head.head"]:
            a.update("lora_unet_" + (prefix + module).replace(".", "_"), prefix + module, comfy=True)
        if mode == "paired":
            a.update("diffusion_model.flow_in", "flow_in")
            a.update("lora_unet_flow_head_head", "flow_head.head", comfy=True)
        a.save()
        if mode == "paired":
            config = a.target / "config.json"
            description = json.loads(config.read_bytes())
            weights = a.target / "weights" / "inference.safetensors"
            description["checkpoint_sha256"]["ema"] = hashlib.sha256(weights.read_bytes()).hexdigest()
            config.write_text(json.dumps(description), encoding="utf-8")


def experts(root, sample):
    root.mkdir(exist_ok=False)
    for name in ("high", "low", "mixed"):
        a = Adapter(sample / "dual", root / name)
        first = "transformer.blocks.0.attn2.to_k"
        if name != "low":
            a.update(first, "blocks.0.cross_attn.k")
        if name != "high":
            a.update("transformer_2.blocks.0.attn1.to_v", "blocks.0.self_attn.v", low=True)
        if name == "mixed":
            # The other expert alone needs the global alpha fallback.
            a.data[first + ".alpha"] = np.asarray(4, dtype=np.float32)
        a.save()


if __name__ == "__main__":
    if sys.argv[1] == "--experts":
        experts(Path(sys.argv[2]), Path(sys.argv[3]))
        sys.exit(0)
    if sys.argv[1] == "--streams":
        streams(Path(sys.argv[2]), Path(sys.argv[3]))
        sys.exit(0)
    output, wan, cog, dual, *extra = [Path(p) for p in sys.argv[1:]]
    output.mkdir(exist_ok=False)
    native(output, wan)
    joint(output, cog)
    dual_stream(output, dual, False)
    if extra:
        dual_stream(output, extra[0], True)
        native_glyph(output, extra[0])
    if len(extra) > 1:
        parallel(output, extra[1])
    if len(extra) > 2:
        audiovisual(output, extra[2])
