"""Local random adapters for DenoisingChecks.PackedReference.py.
The independent oracle updates a private PyTorch weight by the entire B @ A
matrix before inference. No underlying model data, Hub calls or remote code.
"""
from copy import deepcopy
import torch
from safetensors.torch import save_file


def generate(root, model, vae, prompt, render):
    folder = root / "adapters"
    folder.mkdir()
    with torch.random.fork_rng(devices=[]):
        torch.manual_seed(2026)
        for style in ("baked", "global", "layer", "direct"):
            target = deepcopy(model)
            source = factors(target, style)
            save_file(source, folder / (style + ".safetensors"))
            (root / style).mkdir()
            render(root / style, None, vae, prompt, target)
            if style == "baked":
                malformed(folder, source)
            if style == "layer":
                alpha = next(name for name in source if name.endswith(".alpha"))
                save_file({**source, alpha: torch.tensor(float("nan"))}, folder / "nan.safetensors")


def checkpoint(root, model, vae, prompt, render):
    # Each synthetic export has already been decoded by its own independent
    # reference. Keep the module instance, including hooks on sampled clocks.
    initial = {k: v.clone() for k, v in model.state_dict().items()}
    output = root / "adapted"
    output.mkdir()
    folder = root / "adapters"
    folder.mkdir()
    with torch.random.fork_rng(devices=[]):
        torch.manual_seed(2026)
        style = "direct" if root.name in {"gguf", "sampled", "nvfp4", "trellis", "lossless"} else "baked"
        try:
            save_file(factors(model, style), folder / (style + ".safetensors"))
            render(output, None, vae, prompt, model)
        finally:
            model.load_state_dict(initial)


def factors(target, style):
    values = {}
    prefix = "diffusion_model." if style in ("baked", "layer") else ""
    dtype = dict(baked=torch.float16, direct=torch.bfloat16, layer=torch.float32, **{"global": torch.bfloat16})[style]
    scale = -.625 if style == "direct" else .875

    def apply(name, paths):
        modules = [target.get_submodule(path) for path in paths]
        rank = 2 + len(values) % 7
        a = (torch.randn(rank, modules[0].in_features) * .045).to(dtype)
        b = (torch.randn(sum(layer.out_features for layer in modules), rank) * .045).to(dtype)
        if style == "direct" and ".attn." in name:
            suffix = (".lora.down.weight", ".lora.up.weight")
        elif style == "global":
            suffix = (".lora_down.weight", ".lora_up.weight")
        else:
            suffix = (".lora_A.weight", ".lora_B.weight")
        values[prefix + name + suffix[0]], values[prefix + name + suffix[1]] = a, b
        alpha = rank if style == "baked" else 4.5
        if style == "layer":
            alpha = 1.25 + .5 * rank
            values[prefix + name + ".alpha"] = torch.tensor([alpha] if rank % 2 else alpha)
        update = (b.float() @ a.float()) * (scale * alpha / rank)
        if name.endswith(".mlp.fc1"):
            update = torch.cat(update.chunk(2)[::-1])
        for layer, delta in zip(modules, update.chunk(len(modules))):
            layer.weight.add_(delta)

    for path, key in [("transformer_blocks.0", "blocks.0"), ("transformer_blocks.1", "blocks.1"),
                      ("token_refiner.refiner_blocks.0", "token_refiner.blocks.0")]:
        sources = [path + ".attn.to_" + q for q in "qkv"]
        if style == "direct":
            for item in sources:
                apply(item, [item])
        else:
            apply(key + ".attn.qkv_proj", sources)
        for before, after in ((".attn.out_proj", ".attn.to_out.0"), (".mlp.fc1", ".ff.net.0.proj"),
                              (".mlp.fc2", ".ff.net.2")):
            apply(path + after if style == "direct" else key + before, [path + after])
        if key.startswith("blocks.") and style == "global":
            apply(key + ".adaln_proj.linear", [path + ".adaln_proj.linear"])
    if style == "global":
        apply("final_layer.adaln_proj.linear", ["norm_out.linear"])
    if style == "layer":
        apply("condition_proj", ["context_embedder"])
    return values


def malformed(folder, source):
    path = "diffusion_model.blocks.0.attn.qkv_proj"
    key = path + ".lora_B.weight"
    save_file({**source, key: source[key][:-1]}, folder / "rows.safetensors")
    save_file({**source, key: source[key][:-3]}, folder / "width.safetensors")
    save_file({**source, key: source[key][:, :-1].contiguous()}, folder / "rank.safetensors")
    save_file({**source, "ignored": torch.zeros(1)}, folder / "other.safetensors")
    alias = "diffusion_model.transformer_blocks.0.attn.to_q"
    save_file({**source, alias + ".lora_A.weight": source[path + ".lora_A.weight"].clone(),
               alias + ".lora_B.weight": source[key].chunk(3)[0].clone()}, folder / "alias.safetensors")
