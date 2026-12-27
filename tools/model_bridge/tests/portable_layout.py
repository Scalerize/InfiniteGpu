"""Shared source of truth for the private multi-format fixture, without an ML import."""

import hashlib
from enum import Enum
from pathlib import Path


class Program(Enum):
    SPATIAL = "multiformat_model.py"
    PROJECTION = "gguf_model.py"

    def __init__(self, filename):
        self.code = Path(__file__).with_name(filename).read_bytes()
        self.approval = hashlib.sha256(self.code).hexdigest()


FORMATS = ("safetensors", "zip", "legacy", "shards", "flax", "flax-chunked", "keras", "gguf")
PROGRAM = Program.SPATIAL.code
APPROVAL = Program.SPATIAL.approval
