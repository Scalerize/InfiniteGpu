"""Offline PIL preprocessing using the installed Transformers auto registry."""

from __future__ import annotations

import io

from .contract import BridgeError, MediaProcessor, MultimodalProcessor, NAME, require
from .image_limits import MAX_PIXELS, bounds, check_cost, check_webp


def _processor(model, spec: MediaProcessor, config, shape):
    from transformers.image_processing_backends import PilBackend
    from transformers.image_utils import SizeDict
    # Transformers 5.8 exposes a torchvision-only placeholder at package
    # level. The official auto module also resolves PIL-only installations.
    from transformers.models.auto.image_processing_auto import AutoImageProcessor, _load_backend_class

    check_cost(config, shape, final=False)
    declared = config.get("image_processor_type")
    if declared is None and config.get("feature_extractor_type"):
        declared = config["feature_extractor_type"].replace("FeatureExtractor", "ImageProcessor")
    if declared is None:
        declared = getattr(model.config, "image_processor_type", None)
    if declared is not None:
        require(type(declared) is str and NAME.fullmatch(declared), "unsafe_source")
        cls = _load_backend_class(declared.removesuffix("Fast"), "pil", declared.endswith("Fast"))
        require(isinstance(cls, type) and issubclass(cls, PilBackend)
                and cls.__module__.startswith("transformers."), "unsupported_processor")
    processor = AutoImageProcessor.from_pretrained(
        str(spec.path), config=model.config, backend="pil", local_files_only=True, trust_remote_code=False,
    )
    require(type(processor).__module__.startswith("transformers.")
            and isinstance(processor, PilBackend), "unsupported_processor")
    settings = {}
    for key in ("size", "crop_size", "pad_size", "do_resize", "do_center_crop", "do_pad"):
        value = getattr(processor, key, None)
        settings[key] = dict(value) if isinstance(value, SizeDict) else value
    check_cost(settings, shape, final=True)
    return processor


def extract(model, spec: MediaProcessor, config: dict, body: bytes):
    from PIL import Image
    from transformers.image_utils import load_image

    check_webp(body)
    try:
        original = Image.open(io.BytesIO(body), formats=("PNG", "JPEG", "WEBP", "BMP"))
    except Image.DecompressionBombError as error:
        raise BridgeError("limit_exceeded") from error
    with original:
        shape = bounds(original.height, original.width, MAX_PIXELS)
        require(getattr(original, "n_frames", 1) == 1, "unsupported_processor")
        processor = _processor(model, spec, config, shape)
        # load_image receives a bounded in-memory image, never a URL or path.
        # Transformers applies EXIF orientation and RGB conversion itself.
        image = load_image(original)
        try:
            if isinstance(spec, MultimodalProcessor):
                from .multimodal_processor import combine
                return combine(model, spec, processor, images=image)
            values = processor(images=image, return_tensors="np")
        finally:
            image.close()
    return type(processor).__name__, values
