"""Bound untrusted source geometry and intermediate image allocations."""

from __future__ import annotations

import math

from .contract import require
from .processing import MAX_PREPARED

MAX_PIXELS = 16 * 1024**2
MAX_EDGE = 8192
MAX_TRANSFORM_PIXELS = 8 * 1024**2


def bounds(height, width, max_pixels=MAX_TRANSFORM_PIXELS):
    require(type(height) is int and type(width) is int and min(height, width) > 0, "invalid_processor")
    require(max(height, width) <= MAX_EDGE and height * width <= max_pixels, "limit_exceeded")
    return height, width


def _target(size, source):
    if type(size) is int:
        return bounds(size, size)
    if type(size) in (tuple, list):
        require(len(size) == 2, "invalid_processor")
        return bounds(*size)
    require(isinstance(size, dict), "unsupported_processor")
    size = {key: value for key, value in size.items() if value is not None}
    require(size, "invalid_processor")
    for value in size.values():
        require(type(value) is int and value > 0, "invalid_processor")
        require(value <= MAX_EDGE, "limit_exceeded")
    if "shortest_edge" in size:
        # Bound the intermediate long edge *before* resizing a panoramic
        # input. A later center crop does not bound this allocation.
        short = size["shortest_edge"]
        long = math.ceil(short * max(source) / min(source))
        if "longest_edge" in size:
            long = min(long, size["longest_edge"])
            short = min(short, long)
        return bounds(short, long)
    if "longest_edge" in size:
        return bounds(size["longest_edge"], size["longest_edge"])
    if "max_height" in size and "max_width" in size:
        return bounds(size["max_height"], size["max_width"])
    require("height" in size and "width" in size, "unsupported_processor")
    return bounds(size["height"], size["width"])


def check_cost(options: dict, shape, *, final: bool) -> None:
    current = shape
    for operation, size in (("do_resize", "size"), ("do_center_crop", "crop_size"), ("do_pad", "pad_size")):
        target = options.get(size)
        if target is not None and options.get(operation, True):
            current = _target(target, current)
    if final:
        require(math.prod(current) * 3 * 4 <= MAX_PREPARED, "limit_exceeded")


def check_webp(body: bytes) -> None:
    """Pillow creates a native WebP animation canvas during open(), even for stills."""
    if body[:4] != b"RIFF" or body[8:12] != b"WEBP":
        return
    require(int.from_bytes(body[4:8], "little") + 8 == len(body), "invalid_processor")
    offset, count, canvas, image = 12, 0, None, None
    while offset < len(body):
        count += 1
        require(count <= 128, "limit_exceeded")
        kind = body[offset:offset + 4]
        size = int.from_bytes(body[offset + 4:offset + 8], "little")
        begin = offset + 8
        offset = begin + size + size % 2
        require(offset <= len(body), "invalid_processor")
        data = body[begin:begin + min(size, 10)]
        require(kind not in (b"ANIM", b"ANMF"), "unsupported_processor")
        if kind == b"VP8X":
            require(count == 1 and size == 10, "invalid_processor")
            require(not (data[0] & 2), "unsupported_processor")
            canvas = bounds(1 + int.from_bytes(data[7:10], "little"),
                            1 + int.from_bytes(data[4:7], "little"), MAX_PIXELS)
        elif kind == b"VP8 ":
            require(image is None and size >= 10 and data[3:6] == b"\x9d\x01\x2a", "invalid_processor")
            image = bounds(int.from_bytes(data[8:10], "little") & 0x3fff,
                           int.from_bytes(data[6:8], "little") & 0x3fff, MAX_PIXELS)
        elif kind == b"VP8L":
            require(image is None and size >= 5 and data[0] == 0x2f, "invalid_processor")
            layout = int.from_bytes(data[1:5], "little")
            image = bounds(1 + ((layout >> 14) & 0x3fff), 1 + (layout & 0x3fff), MAX_PIXELS)
    require(image is not None and canvas in (None, image), "invalid_processor")
