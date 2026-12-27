"""Replay a reviewed export envelope through a separate isolated Python interpreter."""

from __future__ import annotations

import json
import subprocess
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]


def launch(root: Path, cli: bool, trust: str | None = None, *, allow_failure=False):
    command = [sys.executable, "-I", "-B", str(HERE / ("bridge.py" if cli else "desktop.py"))]
    if cli:
        command.extend(["export", "request.json", "out"])
    elif trust:
        command.append("export")
    if trust:
        command.extend(["--trust-code-sha256", trust])
    result = subprocess.run(command, cwd=root, timeout=300, capture_output=True)
    assert not result.stderr and len(result.stdout.splitlines()) == 1
    reply = json.loads(result.stdout)
    assert result.returncode == (0 if reply["ok"] else 1)
    assert allow_failure or reply["ok"], reply
    return reply
