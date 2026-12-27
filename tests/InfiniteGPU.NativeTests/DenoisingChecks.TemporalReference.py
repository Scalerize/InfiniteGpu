"""Build the two reference clips offline with PyTorch and Diffusers 0.32.0.

Run with python -I -B DenoisingChecks.TemporalReference.py DIRECTORY [SITE_PACKAGES].
The first model runs the original UNet3DConditionModel. The second injects two
cross-attention blocks before each temporal transformer, following the interface
in https://github.com/motexture/caT-text-to-video-2.3b/blob/main/models/caT_modules.py.
No Hub modules or trained checkpoints are imported.
"""
import json
import os
from pathlib import Path
import sys
import torch

os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["TRANSFORMERS_OFFLINE"] = "1"
if len(sys.argv) > 2:
    sys.path.insert(0, str(Path(sys.argv[2]).resolve(strict=True)))

from diffusers import UNet3DConditionModel, DDIMScheduler, AutoencoderKL
from diffusers.models.attention import BasicTransformerBlock
from tokenizers import Tokenizer, models, pre_tokenizers, processors
from transformers import CLIPTextConfig, CLIPTextModel
from torch import nn


class History(nn.Module):
    """Independent tiny PyTorch oracle. Project the previous clip at each spatial site."""

    def __init__(self, channels, heads):
        super().__init__()
        width = 48
        self.encoder_conv_in = nn.Conv3d(4, width, 1)
        self.hidden_ln = nn.LayerNorm(channels)
        self.hidden_proj_in = nn.Linear(channels, width)
        self.transformer_blocks = nn.ModuleList([
            BasicTransformerBlock(width, heads, 8, cross_attention_dim=width, only_cross_attention=True)
            for _ in range(2)
        ])
        self.hidden_proj_out = nn.Linear(width, channels)

    def forward(self, image, clip, frames):
        if clip is None or image.shape[-2] <= 1:
            return image
        total, channels, h, w = image.shape
        batch, past = total // frames, clip.shape[2]
        clip = nn.functional.interpolate(clip, (past, h, w), mode="trilinear", align_corners=False)
        context = self.encoder_conv_in(clip.expand(batch, -1, -1, -1, -1))
        context = context.permute(0, 3, 4, 2, 1).flatten(0, 2)
        query = image.view(batch, frames, channels, h, w).permute(0, 3, 4, 1, 2).flatten(0, 2)
        query = self.hidden_proj_in(self.hidden_ln(query))
        center = (past + frames - 1) / 2
        pos = torch.cos(torch.pi * ((torch.arange(past + frames) - center) / center))[None, :, None]
        query, context = query + pos[:, past:], context + pos[:, :past]
        for block in self.transformer_blocks:
            query = block(query, encoder_hidden_states=context)
        update = self.hidden_proj_out(query).view(batch, h, w, frames, channels)
        return image + update.permute(0, 3, 4, 1, 2).reshape_as(image)


def augment(unet, memory):
    def register(temporal, history):
        def condition(_module, args, kwargs):
            return (history(args[0], memory[0], kwargs["num_frames"]),), kwargs
        temporal.register_forward_pre_hook(condition, with_kwargs=True)

    unet.conditioning_in = History(32, 8)
    register(unet.transformer_in, unet.conditioning_in)
    for block in [*unet.down_blocks, unet.mid_block, *unet.up_blocks]:
        if not hasattr(block, "temp_attentions"):
            continue
        block.cond_attentions = nn.ModuleList()
        for temporal in block.temp_attentions:
            channels = temporal.proj_in.in_features
            history = History(channels, channels // 8)
            register(temporal, history)
            block.cond_attentions.append(history)


@torch.no_grad()
def generate(root, conditioned):
    torch.manual_seed(29)
    torch.set_num_threads(1)
    target = root / "source"
    tokens = target / "tokenizer"
    tokens.mkdir(parents=True)
    vocab = {"<unk>": 0, "</s>": 1, "<s>": 2, **{f"v{i}": i + 3 for i in range(125)}}
    tokenizer = Tokenizer(models.WordLevel(vocab, unk_token="<unk>"))
    tokenizer.pre_tokenizer = pre_tokenizers.Whitespace()
    tokenizer.post_processor = processors.TemplateProcessing(
        single="<s> $A </s>", special_tokens=[("<s>", 2), ("</s>", 1)])
    tokenizer.save(str(tokens / "tokenizer.json"))
    clip = CLIPTextModel(CLIPTextConfig(vocab_size=128, hidden_size=16, num_attention_heads=2,
                         num_hidden_layers=2, intermediate_size=32, max_position_embeddings=12,
                         eos_token_id=1, hidden_act="gelu")).eval()
    unet = UNet3DConditionModel(block_out_channels=(32, 64), layers_per_block=1, in_channels=4, out_channels=4,
        down_block_types=("CrossAttnDownBlock3D", "DownBlock3D"),
        up_block_types=("UpBlock3D", "CrossAttnUpBlock3D"), attention_head_dim=8,
        cross_attention_dim=16, norm_num_groups=32)
    for name, value in unet.named_parameters():
        if ".temp_convs." in name and ".conv4.3." in name:
            nn.init.normal_(value, std=0.005)
    vae = AutoencoderKL(block_out_channels=(32,) * 4, layers_per_block=1, norm_num_groups=8, latent_channels=4,
        down_block_types=("DownEncoderBlock2D",) * 4, up_block_types=("UpDecoderBlock2D",) * 4).eval()
    scheduler = DDIMScheduler(num_train_timesteps=50, beta_start=0.00085, beta_end=0.012, beta_schedule="scaled_linear",
        clip_sample=False, set_alpha_to_one=False, steps_offset=1)
    memory = [None]
    if conditioned:
        augment(unet, memory)
    unet.eval()
    clip.save_pretrained(target / "text_encoder")
    scheduler.save_pretrained(target / "scheduler")
    unet.save_pretrained(target / "unet")
    vae.save_pretrained(target / "vae")
    if conditioned:
        path = target / "unet" / "config.json"
        config = json.loads(path.read_text())
        config.update(_class_name="caT", conditioning_layers=2)
        path.write_text(json.dumps(config))
    manifest = {
        "_class_name": "caTPipeline" if conditioned else "TextToVideoSDPipeline",
        "unet": ["models.caT", "caT"] if conditioned else ["diffusers", "UNet3DConditionModel"],
        "scheduler": ["diffusers", "DDIMScheduler"], "vae": ["diffusers", "AutoencoderKL"],
        "text_encoder": ["transformers", "CLIPTextModel"], "tokenizer": ["transformers", "CLIPTokenizer"],
    }
    (target / "model_index.json").write_text(json.dumps(manifest))
    prompt = clip(torch.tensor([[2] + [1]*11, [2, 4, 7, 11] + [1]*8])).last_hidden_state
    scheduler.set_timesteps(5)
    gen = torch.Generator().manual_seed(42)
    clips = []
    for frames in ([8, 4] if conditioned else [12]):
        shape = (1, 4, frames, 4, 8)
        if conditioned:
            torch.randn(shape, generator=gen)
        latents = torch.randn(shape, generator=gen)
        for t in scheduler.timesteps:
            base, prediction = unet(latents.repeat(2, 1, 1, 1, 1), t, encoder_hidden_states=prompt).sample.chunk(2)
            latents = scheduler.step(base + 5 * (prediction - base), t, latents).prev_sample
        memory[0] = latents
        clips.append(latents)
    merged = torch.cat(clips, 2)[0].transpose(0, 1).contiguous()
    pixels = vae.decode(merged / vae.config.scaling_factor).sample.transpose(0, 1).unsqueeze(0)
    for name, value in (("text", prompt), ("text.latents", merged), ("text.frames", pixels)):
        assert torch.isfinite(value).all()
        value.contiguous().numpy().tofile(root / (name + ".f32"))
        print(root.name, name, tuple(value.shape))


if __name__ == "__main__":
    for variant in ["temporal", "conditioned"]:
        generate(Path(sys.argv[1]) / variant, variant == "conditioned")
