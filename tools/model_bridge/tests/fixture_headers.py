"""Reproduce the native range reader's logical F32 archive for tiny test models."""

from __future__ import annotations

import json
import math
import re
from collections.abc import Iterable, Sequence


def compact_header(shapes: Iterable[tuple[str, Sequence[int]]]) -> tuple[bytes, int]:
    # HubClient.CompactHeader preserves caller order and aligns the JSON
    # directory to eight bytes with spaces. The byte offsets exclude it.
    entries = {}
    offset = 0
    for key, shape in shapes:
        if not re.fullmatch(r"[a-zA-Z0-9._-]+", key) or key in entries or key == "__metadata__":
            raise ValueError("Invalid fixture key")
        dims = [int(axis) for axis in shape]
        if any(size < 1 for size in dims):
            raise ValueError("Expected a dense shape")
        end = offset + 4 * math.prod(dims)
        entries[key] = {"dtype": "F32", "shape": dims, "data_offsets": [offset, end]}
        offset = end
    if not offset:
        raise ValueError("Empty fixture")
    raw = json.dumps(entries, separators=(",", ":"), ensure_ascii=True).encode("ascii")
    raw += b" " * (-len(raw) % 8)
    directory = len(raw).to_bytes(8, "little") + raw
    return directory, len(directory) + offset
