"""Independent, tiny text+image and text+audio references from installed Transformers."""

from __future__ import annotations

import hashlib
import inspect
import json
import shutil
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import numpy as np
from PIL import Image
import torch

from audio_fixtures import samples
from fixtures import expected, header_snapshot, save
from image_fixtures import picture
from interop import compare, session
from processor_fixtures import WORDS, capture

CASES = ("clip", "clap")
TEXT = "Bonjour le monde !"


def _clip(root: Path, text: dict, tokenizer):
    from transformers import CLIPConfig, CLIPModel
    from transformers.models.clip.image_processing_pil_clip import CLIPImageProcessorPil
    from transformers.models.clip.processing_clip import CLIPProcessor

    vision = dict(image_size=8, patch_size=4, hidden_size=12, intermediate_size=24,
                  num_attention_heads=3, num_hidden_layers=1)
    config = CLIPConfig(projection_dim=8, text_config=text, vision_config=vision)
    config._attn_implementation = "eager"
    model = CLIPModel(config).eval()
    settings = {"size": {"shortest_edge": 10}, "crop_size": {"height": 8, "width": 8}}
    image = CLIPImageProcessorPil(**settings)
    save(root / "processor" / "processor_config.json", {
        "processor_class": "CLIPProcessor",
        "image_processor": {"image_processor_type": "CLIPImageProcessor", **settings},
    })
    processor = CLIPProcessor(image_processor=image, tokenizer=tokenizer)
    picture(root)
    with Image.open(root / "image.bin") as original:
        rgb = original.convert("RGB")
    changed = rgb.transpose(Image.Transpose.FLIP_LEFT_RIGHT)
    return model, processor, {"image": "image.bin"}, [{"images": rgb}, {"images": changed}]


def _clap(root: Path, text: dict, tokenizer):
    from transformers import ClapConfig, ClapModel
    from transformers.models.clap.feature_extraction_clap import ClapFeatureExtractor
    from transformers.models.clap.processing_clap import ClapProcessor

    audio = dict(num_mel_bins=8, spec_size=32, window_size=4, depths=[1], num_attention_heads=[2],
                 num_hidden_layers=1, hidden_size=8, patch_embeds_hidden_size=8, patch_size=4,
                 patch_stride=[4, 4], hidden_dropout_prob=0, attention_probs_dropout_prob=0)
    config = ClapConfig(projection_dim=8, text_config=text, audio_config=audio)
    config._attn_implementation = "eager"
    model = ClapModel(config).eval()
    settings = dict(feature_size=8, sampling_rate=16000, max_length_s=1, fft_window_size=256,
                    hop_length=128, frequency_min=0, frequency_max=7800, truncation="rand_trunc")
    save(root / "processor" / "preprocessor_config.json", {
        "processor_class": "ClapProcessor", "feature_extractor_type": "ClapFeatureExtractor", **settings,
    })
    processor = ClapProcessor(feature_extractor=ClapFeatureExtractor(**settings), tokenizer=tokenizer)
    wave = samples(root, frames=8192)
    return model, processor, {"audio": "audio.wav"}, [
        {"audio": values, "sampling_rate": 16000} for values in (wave, np.roll(wave, 217))
    ]


def _reference(model, processor, text, medium):
    values = processor(text=[text], **medium, return_tensors="pt")
    signature = inspect.signature(model.forward).parameters
    inputs = {k: v for k, v in values.items() if k in signature}
    with torch.no_grad():
        output = model(**inputs)
    return inputs, {k: v for k, v in output.items() if isinstance(v, torch.Tensor)}


def make(root: Path, case: str):
    from transformers import BertTokenizer

    torch.set_num_threads(1)
    torch.manual_seed(738)
    root.mkdir()
    tokenizer = BertTokenizer(vocab={word: i for i, word in enumerate(WORDS)}, model_max_length=32,
                              model_input_names=["input_ids", "attention_mask"])
    tokenizer.save_pretrained(root / "processor")
    text_config = dict(vocab_size=len(WORDS), hidden_size=12, intermediate_size=24, num_hidden_layers=1,
                       num_attention_heads=3, max_position_embeddings=32, bos_token_id=2, eos_token_id=3,
                       pad_token_id=0)
    factory, revision = {"clip": (_clip, "1" * 40), "clap": (_clap, "2" * 40)}[case]
    model, processor, options, media = factory(root, text_config, tokenizer)
    model.save_pretrained(root / "reference", safe_serialization=True)
    headers = header_snapshot(root / "reference", root / "snapshot")
    save(root / "request.json", {
        "version": 1,
        "source": {"kind": "transformers", "task": "auto", "path": "snapshot", "revision": revision,
                   "externalWeights": headers, "processor": options | {"text": TEXT, "maxLength": 16}},
    })
    pairs = [_reference(model, processor, text, values) for text, values in
             ((TEXT, media[0]), ("Bonjour", media[0]), (TEXT, media[1]))]
    for values in media:
        if "images" in values:
            values["images"].close()
    original, outputs = pairs[0]
    assert original["input_ids"].shape[1] > pairs[1][0]["input_ids"].shape[1]
    for _, changed in pairs[1:]:
        assert any(not torch.allclose(outputs[k], changed[k]) for k in outputs)
    for name, value in original.items():
        np.save(root / f"{name}.npy", value.numpy(), allow_pickle=False)
    expected(root, outputs)
    return type(processor).__name__, pairs


def check(root: Path, program):
    cls, references = program
    manifest, reply = capture(root)
    metadata = reply["processor"]
    assert metadata["className"] == cls
    assert manifest["capture"]["processor"] == {"className": cls, "sha256": metadata["sha256"]}
    assert TEXT not in json.dumps(manifest) and TEXT not in json.dumps(reply)
    assert metadata["tensors"].keys() == references[0][0].keys()
    assert [i["name"] for i in manifest["inputs"]] == list(metadata["tensors"])
    assert manifest["dimensions"]["sequence"]["max"] >= references[0][0]["input_ids"].shape[1]
    for key, tensor in references[0][0].items():
        entry = metadata["tensors"][key]
        raw = (root / "out" / entry["file"]).read_bytes()
        assert raw == tensor.numpy().tobytes() and entry["sha256"] == hashlib.sha256(raw).hexdigest()
    save(root / "reply.json", reply)
    errors = _compare(root, references)
    save(root / "parity.json", errors)
    return max(max(case.values()) for case in errors)


def _compare(root, references):
    errors = []
    with tempfile.TemporaryDirectory() as working:
        folder = Path(working)
        for file in ("model.onnx", "manifest.json"):
            shutil.copyfile(root / "out" / file, folder / file)
        for index, file in enumerate(sorted((root / "reference").glob("*.safetensors"))):
            shutil.copyfile(file, folder / f"state-{index:05d}.safetensors")
        engine, _ = session(folder)
        for values, outputs in references:
            feed = {name: tensor.numpy() for name, tensor in values.items()}
            truth = {key: value.numpy() for key, value in outputs.items()}
            errors.append(compare(engine, feed, truth, atol=1e-5))
        del engine
    return errors


def batch4(root: Path):
    """Four distinct pairs share a full similarity matrix across examples."""
    from transformers import AutoModel

    model = AutoModel.from_pretrained(str(root / "reference"), trust_remote_code=False, local_files_only=True,
                                      use_safetensors=True, attn_implementation="eager").eval()
    proof = json.loads((root / "out" / "manifest.json").read_bytes())
    inputs = {}
    for port in proof["inputs"]:
        name = port["name"]
        row = torch.from_numpy(np.load(root / (name + ".npy"), allow_pickle=False))
        value = row.repeat((4,) + (1,) * (row.dim() - 1))
        if name == "input_ids":
            value[1:, 1:4] = torch.tensor([[6, 7, 5], [7, 5, 6], [8, 9, 10]])
        elif value.is_floating_point():
            value = torch.cat([row.roll(i, dims=-2) for i in range(4)])
        inputs[name] = value.contiguous()
    with torch.no_grad():
        result = model(**inputs)
    outputs = {key: value.contiguous() for key, value in result.items() if isinstance(value, torch.Tensor)}
    matrices = [value for value in outputs.values() if value.shape == (4, 4)]
    assert len(matrices) == 2
    torch.testing.assert_close(matrices[0], matrices[1].T)
    assert torch.count_nonzero(matrices[0].triu(1)) > 0
    errors, = _compare(root, [(inputs, outputs)])
    target = root / "cases" / "batch4"
    target.mkdir(parents=True)
    for name, value in inputs.items():
        np.save(target / f"{name}.npy", value.numpy(), allow_pickle=False)
    expected(target, outputs)
    save(target / "parity.json", errors)
    return max(errors.values())


def generate(root: Path, case: str):
    single = check(root, make(root, case))
    return max(single, batch4(root))


if __name__ == "__main__":
    workspace = Path(sys.argv[1]).resolve()
    workspace.mkdir(parents=True, exist_ok=True)
    for profile in sys.argv[2:] or CASES:
        if profile not in CASES:
            raise ValueError(profile)
        print(profile, generate(workspace / ("processor-" + profile), profile), flush=True)
