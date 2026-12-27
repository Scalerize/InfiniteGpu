"""Export the staged independent GGUF fixtures under the desktop's approval contract."""

import argparse
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from portable_layout import Program
from portable_storage import environment, export


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("workspace", type=Path)
    parser.add_argument("--include-spatial", action="store_true")
    args = parser.parse_args()
    root = args.workspace.resolve()
    env = environment(root)
    if args.include_spatial:
        export(root / "multiformat" / "exports" / "gguf", env, "9" * 40)
    for kind in ("gguf", "safetensors"):
        export(root / "gguf-q4-0" / "exports" / kind, env, "c" * 40, program=Program.PROJECTION)
