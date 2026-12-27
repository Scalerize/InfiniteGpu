"""Compose one bounded, decoded medium and text using the installed Transformers registry."""

from __future__ import annotations

import inspect

from .contract import (
    BridgeError, MAX_METADATA, MultimodalProcessor, NAME, decode, local, read_limited, require,
)
from .text_processor import PORTS, embedding_size, tokenizer_from_config


def _factory(model, spec):
    from transformers.models.auto.processing_auto import PROCESSOR_MAPPING, processor_class_from_name
    from transformers.processing_utils import ProcessorMixin

    # Resolve classes as AutoProcessor does, without giving a loader control
    # over the source paths, tokenizer, medium, templates or custom code.
    declared = set()
    settings = {}
    for key in ("processor_config.json", "preprocessor_config.json", "tokenizer_config.json"):
        if (spec.path / key).is_file():
            data = decode(read_limited(local(spec.path, key), MAX_METADATA), "invalid_processor")
            value = data.get("processor_class")
            if value is not None:
                require(type(value) is str and NAME.fullmatch(value), "unsafe_source")
                declared.add(value)
            if key == "processor_config.json":
                settings = data
    value = getattr(model.config, "processor_class", None)
    if value is not None:
        require(type(value) is str and NAME.fullmatch(value), "unsafe_source")
        declared.add(value)
    require(len(declared) <= 1, "unsupported_processor")
    registered = PROCESSOR_MAPPING.get(type(model.config), None)
    cls = processor_class_from_name(next(iter(declared))) if declared else registered
    require(isinstance(cls, type) and (registered is None or cls is registered)
            and cls.__module__.startswith("transformers.") and issubclass(cls, ProcessorMixin),
            "unsupported_processor")
    component = "image_processor" if spec.kind == "image" else "feature_extractor"
    require(set(cls.get_attributes()) == {component, "tokenizer"}, "unsupported_processor")
    # Reject processors requiring extra non-default preparation settings.
    # An untrusted configuration cannot supply constructor kwargs or a template.
    for key, parameter in inspect.signature(cls.__init__).parameters.items():
        if key in ("self", component, "tokenizer", "chat_template"):
            continue
        if key in settings:
            require(settings[key] == parameter.default, "unsupported_processor")
    return cls, component


def _validate(model, spec, tokenizer, medium, features):
    import numpy as np
    from .signatures import _sequence_limit

    signature = inspect.signature(model.forward).parameters
    ports = set(features) & signature.keys()
    media = set(getattr(medium, "model_input_names", ())) - PORTS
    require("input_ids" in ports and media & ports, "unsupported_processor")
    ids = features["input_ids"]
    require(isinstance(ids, np.ndarray) and ids.dtype.name in ("int32", "int64")
            and ids.ndim == 2 and ids.shape[0] == 1 and ids.shape[1] > 0, "unsupported_processor")
    maximum = spec.max_length
    for limit in (_sequence_limit(model.config), getattr(tokenizer, "model_max_length", None)):
        if type(limit) is int and limit > 0:
            maximum = min(maximum, limit)
    require(ids.shape[1] <= maximum, "context_exceeded")
    text_config = model.config.get_text_config() if hasattr(model.config, "get_text_config") else model.config
    vocab = getattr(text_config, "vocab_size", None) or embedding_size(model)
    require(type(vocab) is int and 0 <= int(ids.min()) and int(ids.max()) < vocab, "invalid_processor")
    for key in ports & {"attention_mask", "token_type_ids", "position_ids"}:
        value = features[key]
        require(isinstance(value, np.ndarray) and value.shape == ids.shape, "unsupported_processor")
        if key == "token_type_ids":
            limit = getattr(text_config, "type_vocab_size", None)
            require(type(limit) is not int or (0 <= int(value.min()) and int(value.max()) < limit),
                    "invalid_processor")


def combine(model, spec: MultimodalProcessor, medium, **inputs):
    # The caller already checked dimensions, work and memory before decoding.
    # These kwargs contain an in-memory PIL image or PCM array, never a path.
    try:
        cls, component = _factory(model, spec)
        tokenizer = tokenizer_from_config(model.config, spec)
        tokenizer.chat_template = None
        processor = cls(tokenizer=tokenizer, **{component: medium})
        features = processor(text=[spec.text], **inputs, return_tensors="np",
                             text_kwargs={"truncation": False, "padding": False})
        # ProcessorMixin gives nested text options precedence over flat ones.
        # Normalize the entire BatchFeature, including any remaining ID lists.
        features.convert_to_tensors(tensor_type="np")
        _validate(model, spec, tokenizer, medium, features)
        return cls.__name__, features
    except (BridgeError, MemoryError, PermissionError):
        raise
    except Exception as error:
        raise BridgeError("unsupported_processor") from error
