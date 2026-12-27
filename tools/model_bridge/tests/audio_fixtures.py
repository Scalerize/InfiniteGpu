"""Short synthetic PCM inputs measured against the library's own CPU extractor."""

from __future__ import annotations

import hashlib
import json
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import numpy as np

from library_fixtures import attach_payload, checkpoint
from processor_fixtures import capture
from pcm_fixture import wave_bytes
from fixtures import expected, save
from interop import compare, session
import torch

CONFIG = {"feature_extractor_type": "Wav2Vec2FeatureExtractor", "sampling_rate": 16000,
          "feature_size": 1, "padding_value": 0.0, "return_attention_mask": False, "do_normalize": True}


def samples(root: Path, seed=98, width=2, channels=1, rate=16000, frames=67):
    scale = 1 << (width * 8 - 1)
    pcm = np.random.default_rng(seed).integers(-scale, scale, size=(frames, channels), dtype=np.int64)
    encoded = pcm + (128 if width == 1 else 0)
    (root / "audio.wav").write_bytes(wave_bytes(encoded.flatten(), width, channels, rate))
    return (pcm.astype(np.float32) / np.float32(scale)).mean(axis=1)


def reference(values, mask=False):
    from transformers.models.wav2vec2.feature_extraction_wav2vec2 import Wav2Vec2FeatureExtractor

    extractor = Wav2Vec2FeatureExtractor(sampling_rate=16000, return_attention_mask=mask, do_normalize=True)
    return extractor(values, sampling_rate=16000, return_tensors="pt")


def make(root: Path, key="feature_extractor", mask=False, *, spectrogram=False):
    model = checkpoint(root, "spectrogram" if spectrogram else "audio")
    folder = root / "processor"
    folder.mkdir()
    if spectrogram:
        from transformers.models.audio_spectrogram_transformer.feature_extraction_audio_spectrogram_transformer import (
            ASTFeatureExtractor,
        )

        config = {"feature_extractor_type": "ASTFeatureExtractor", "sampling_rate": 16000,
                  "max_length": 8, "num_mel_bins": 16}
        extractor = ASTFeatureExtractor(sampling_rate=16000, max_length=8, num_mel_bins=16)
        values = extractor(samples(root, frames=1632), sampling_rate=16000, return_tensors="pt")
    else:
        config = CONFIG | {"return_attention_mask": mask}
        values = reference(samples(root), mask)
    if key:
        save(folder / "processor_config.json", {key: config})
    else:
        save(folder / "preprocessor_config.json", config)
    request = json.loads((root / "request.json").read_bytes())
    request["source"]["processor"] = {"audio": "audio.wav"}
    save(root / "request.json", request)
    for name, value in values.items():
        np.save(root / f"{name}.npy", value.numpy(), allow_pickle=False)
    with torch.no_grad():
        expected(root, {"logits": model(**values).logits})
    return model, values


def generate(root: Path, key="feature_extractor", mask=False, *, spectrogram=False):
    model, values = make(root, key, mask, spectrogram=spectrogram)
    manifest, reply = capture(root)
    entries = reply["processor"]["tensors"]
    assert set(entries) == set(values)
    for name, tensor in values.items():
        entry = entries[name]
        assert entry["shape"] == list(tensor.shape) and entry["bytes"] == tensor.numel() * tensor.element_size()
        body = (root / "out" / entry["file"]).read_bytes()
        assert entry["sha256"] == hashlib.sha256(body).hexdigest()
        assert body == tensor.numpy().tobytes()
    save(root / "reply.json", reply)
    attach_payload(root)
    engine, _ = session(root / "out")
    errors = []
    for copies in (1, 3):
        batch = {name: torch.cat([tensor] * copies) for name, tensor in values.items()}
        with torch.no_grad():
            logits = model(**batch).logits.numpy()
        errors.append(compare(engine, {k: v.numpy() for k, v in batch.items()}, {"logits": logits}))
    save(root / "parity.json", errors)
    return manifest, reply


if __name__ == "__main__":
    fixtures = Path(sys.argv[1]).resolve()
    generate(fixtures / "processor-audio")
    generate(fixtures / "processor-audio-features", key=None, spectrogram=True)
