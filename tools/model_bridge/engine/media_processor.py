"""Share native input and metadata validation between numeric media processors."""

from __future__ import annotations

import hashlib
from pathlib import Path

from .contract import (
    BridgeError, GeneratingMediaProcessor, MAX_METADATA, MIB, MediaProcessor, MultimodalProcessor, NAME,
    decode, fields, hashed, local, read_limited, require,
)
from .processing import check_options, metadata, tensor_inputs

FILES = {"preprocessor_config.json", "processor_config.json"}
MAX_INPUT = 16 * MIB
ALIASES = {"image": "image.bin", "audio": "audio.wav"}


def _check_dict(data: dict) -> None:
    check_options(data, {"image_processor_filename", "feature_extractor_filename"})
    for key in ("image_processor_type", "feature_extractor_type"):
        declared = data.get(key)
        if declared is not None:
            require(type(declared) is str and NAME.fullmatch(declared), "unsafe_source")


def _metadata(path: Path, kind: str, *, text=False) -> tuple[str, dict]:
    from .text_processor import FILES as TOKEN_FILES, tokenizer_configuration
    fingerprint, present = metadata(path, FILES | TOKEN_FILES if text else FILES)
    if text:
        tokenizer_configuration(path, present)
    config, nested = None, None
    for name in sorted(present & FILES):
        data = decode(read_limited(path / name, MAX_METADATA), "invalid_processor")
        _check_dict(data)
        if name == "processor_config.json":
            nested = (data.get("image_processor") if kind == "image"
                      else data.get("feature_extractor", data.get("audio_processor")))
            if nested is not None:
                _check_dict(nested)
        else:
            config = data
    # Match the two Transformers mixins' precedence. The processor file is
    # sufficient when it actually contains the selected nested configuration.
    resolved = nested if nested is not None else config
    require(resolved is not None, "invalid_processor")
    return fingerprint, resolved


def specification(root: Path, payload: dict) -> MediaProcessor:
    kind = "image" if "image" in payload else "audio"
    fields(payload, kind + (" text maxLength" if "text" in payload else " generation"), kind)
    require(payload[kind] == ALIASES[kind], "invalid_path")
    file = local(root, payload[kind])
    stat = file.stat()
    require(stat.st_nlink == 1, "invalid_path")
    require(0 < stat.st_size <= MAX_INPUT, "limit_exceeded")
    path = local(root, "processor", folder=True)
    if "generation" in payload:
        from .text_processor import generation_limit
        maximum = generation_limit(payload)
        digest, _ = _metadata(path, kind, text=True)
        return GeneratingMediaProcessor(path, digest, kind, file, hashed(file), maximum)
    if "text" in payload:
        from .text_processor import text_limit
        length = text_limit(payload)
        digest, _ = _metadata(path, kind, text=True)
        return MultimodalProcessor(path, digest, kind, file, hashed(file), payload["text"], length)
    return MediaProcessor(path, _metadata(path, kind)[0], kind, file, hashed(file))


def inputs(model, request, limits, external):
    spec = request.source.processor
    try:
        paired = isinstance(spec, (MultimodalProcessor, GeneratingMediaProcessor))
        fingerprint, config = _metadata(spec.path, spec.kind, text=paired)
        require(fingerprint == spec.sha256, "invalid_processor")
        body = read_limited(spec.file, MAX_INPUT)
        require(hashlib.sha256(body).hexdigest() == spec.file_sha256, "invalid_processor")
        if spec.kind == "image":
            from .image_processor import extract
        else:
            from .audio_processor import extract
        cls, features = extract(model, spec, config, body)
        prepared = tensor_inputs(model, request, limits, external, cls, features)
        if isinstance(spec, GeneratingMediaProcessor):
            from .generation import media_inputs
            return media_inputs(model, *prepared)
        return prepared
    except (BridgeError, MemoryError, PermissionError, ImportError):
        raise
    except Exception as error:
        raise BridgeError("invalid_processor") from error
