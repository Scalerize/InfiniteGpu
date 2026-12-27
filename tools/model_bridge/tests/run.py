"""Run CPU regressions serially. Never load two ONNX Runtime ABIs together."""

from __future__ import annotations

import os
import subprocess
import sys
from pathlib import Path


def main() -> int:
    here = Path(__file__).resolve().parent
    jobs = [(file, "-v") for file in sorted(here.glob("test_*.py"))]
    jobs.append((here.parent / "generate_schemas.py", "--check"))
    # The test suite also validates the external inference runtime against
    # artifacts from the isolated CPU training runtime. Both provide the same
    # package and native entry points. Start a fresh interpreter for each file.
    env = os.environ | {
        "HF_HUB_OFFLINE": "1", "HF_HUB_DISABLE_TELEMETRY": "1", "HF_HUB_DISABLE_PROGRESS_BARS": "1",
        "DIFFUSERS_OFFLINE": "1", "TRANSFORMERS_OFFLINE": "1", "OMP_NUM_THREADS": "1",
        "MKL_NUM_THREADS": "1", "OPENBLAS_NUM_THREADS": "1",
    }
    failed = []
    for script, option in jobs:
        print(f"\n[{script.name}]", flush=True)
        result = subprocess.run([sys.executable, "-I", "-B", str(script), option], env=env)
        if result.returncode:
            failed.append(script.name)
    if failed:
        print("Failed checks", *failed, file=sys.stderr)
        return 1
    print(f"\nAll {len(jobs)} isolated checks passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
