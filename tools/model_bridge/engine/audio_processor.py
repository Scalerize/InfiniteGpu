"""Read bounded PCM samples and defer feature extraction to the installed library."""

from __future__ import annotations

import io
import math
import wave

from .contract import BridgeError, MediaProcessor, MultimodalProcessor, NAME, require
from .processing import MAX_PREPARED


def _pcm(body: bytes):
    require(body[:4] == b"RIFF" and body[8:12] == b"WAVE"
            and int.from_bytes(body[4:8], "little") + 8 == len(body), "invalid_processor")
    try:
        with wave.open(io.BytesIO(body), "rb") as stream:
            count, rate = stream.getnframes(), stream.getframerate()
            width, channels = stream.getsampwidth(), stream.getnchannels()
            require(stream.getcomptype() == "NONE" and width in (1, 2, 3, 4)
                    and channels in (1, 2) and 8000 <= rate <= 96000, "unsupported_processor")
            require(1 <= count <= 30 * rate, "limit_exceeded")
            # Request one additional frame so a non-aligned data chunk
            # cannot silently discard a final partial sample.
            raw = stream.readframes(count + 1)
            require(len(raw) == count * width * channels, "invalid_processor")
            return raw, width, channels, rate, count
    except (EOFError, wave.Error, ValueError, OSError) as error:
        raise BridgeError("invalid_processor") from error


def _samples(raw, width, channels):
    import numpy as np

    if width == 1:
        pcm = np.frombuffer(raw, np.uint8).astype(np.int16) - 128
    elif width == 3:
        # Sign-extend packed little-endian 24-bit PCM.
        parts = np.frombuffer(raw, np.uint8).reshape(-1, 3).astype(np.int32)
        pcm = parts[:, 0] | (parts[:, 1] << 8) | (parts[:, 2] << 16)
        pcm = (pcm ^ 0x800000) - 0x800000
    else:
        pcm = np.frombuffer(raw, f"<i{width}")
    values = pcm.astype(np.float32) / np.float32(1 << (width * 8 - 1))
    return values if channels == 1 else values.reshape(-1, channels).mean(axis=1)


def _cost(options: dict, rate: int, count: int) -> None:
    """Bound padded input, filter bank, spectrogram and overlapping windows."""
    target = options.get("sampling_rate")
    require(target is None or type(target) is int and target == rate, "sampling_rate_mismatch")
    for key, limit in (("n_fft", 8192), ("fft_window_size", 8192), ("win_length", 8192),
                       ("feature_size", 4096), ("num_mel_bins", 4096), ("n_mels", 4096),
                       ("hop_length", 65536), ("n_samples", 60 * rate), ("max_length", 60 * rate)):
        value = options.get(key)
        require(value is None or type(value) is int and 0 < value <= limit, "limit_exceeded")
    samples = max(count, options.get("n_samples") or 0)
    for key in ("chunk_length", "chunk_length_s", "max_length_s", "max_audio_clip_s", "default_audio_length"):
        value = options.get(key)
        if value is not None:
            require(type(value) in (float, int) and 0 < value <= 60, "limit_exceeded")
            samples = max(samples, math.ceil(value * rate))
    for key in ("frame_length_ms", "hop_length_ms"):
        value = options.get(key)
        require(value is None or type(value) in (float, int) and 0 < value <= 1000, "limit_exceeded")
    window = max(options.get(key) or 0 for key in ("n_fft", "fft_window_size", "win_length"))
    window = max(window, math.ceil((options.get("frame_length_ms") or 0) * rate / 1000))
    require(window <= 8192, "limit_exceeded")
    bins = max(options.get(key) or 1 for key in ("feature_size", "num_mel_bins", "n_mels"))
    require((window // 2 + 1) * bins * 8 <= MAX_PREPARED, "limit_exceeded")
    hop = options.get("hop_length")
    if options.get("hop_length_ms"):
        hop = max(1, int(options["hop_length_ms"] * rate / 1000))
    if hop:
        frames = samples // hop + 1
        require(frames * max(window // 2 + 1, bins) * 4 <= MAX_PREPARED, "limit_exceeded")
    elif options.get("max_length"):
        require(options["max_length"] * bins * 4 <= MAX_PREPARED, "limit_exceeded")
    if options.get("chunk_length_s"):
        overlap = options.get("overlap") or 0
        require(type(overlap) in (float, int) and 0 <= overlap < 1, "invalid_processor")
        chunk = math.ceil(options["chunk_length_s"] * rate)
        stride = max(1, int(chunk * (1 - overlap)))
        chunks = math.ceil(count / stride)
        require(chunks <= 4096 and chunks * chunk * 4 <= MAX_PREPARED, "limit_exceeded")


def extract(model, spec: MediaProcessor, config: dict, body: bytes):
    from transformers import AutoFeatureExtractor
    from transformers.feature_extraction_sequence_utils import SequenceFeatureExtractor
    from transformers.models.auto.feature_extraction_auto import feature_extractor_class_from_name

    raw, width, channels, rate, count = _pcm(body)
    _cost(config, rate, count)
    declared = config.get("feature_extractor_type") or getattr(model.config, "feature_extractor_type", None)
    if declared is not None:
        require(type(declared) is str and NAME.fullmatch(declared), "unsafe_source")
        cls = feature_extractor_class_from_name(declared)
        require(isinstance(cls, type) and issubclass(cls, SequenceFeatureExtractor)
                and cls.__module__.startswith("transformers."), "unsupported_processor")
    processor = AutoFeatureExtractor.from_pretrained(
        str(spec.path), config=model.config, local_files_only=True, trust_remote_code=False,
    )
    require(type(processor).__module__.startswith("transformers.")
            and isinstance(processor, SequenceFeatureExtractor), "unsupported_processor")
    _cost(vars(processor), rate, count)
    require(getattr(processor, "sampling_rate", None) == rate, "sampling_rate_mismatch")
    samples = _samples(raw, width, channels)
    if isinstance(spec, MultimodalProcessor):
        from .multimodal_processor import combine
        return combine(model, spec, processor, audio=samples, sampling_rate=rate)
    features = processor(samples, sampling_rate=rate, return_tensors="np")
    return type(processor).__name__, features
