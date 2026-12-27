"""Replay a reviewed tree, cache or forecast with the desktop's exact file set."""

from __future__ import annotations

import argparse
import hashlib
import json
import shutil
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from bridge import validate
from engine.contract import Limits, read_request
from isolated_bridge import launch


def replay(fixture: Path, cli=False, trust=None):
    original = json.loads((fixture / "out" / "manifest.json").read_bytes())
    request = read_request(fixture / "request.json", trust, True)
    with tempfile.TemporaryDirectory() as working:
        folder = Path(working).resolve()
        shutil.copyfile(fixture / "request.json", folder / "request.json")
        if request.source.kind == "module":
            assert trust and request.source.path == fixture / "model.py"
            assert request.source.weights == fixture / "state.safetensors"
            for path in (request.source.path, request.source.weights, *(item.file for item in request.inputs)):
                assert path and path.parent == fixture
                shutil.copyfile(path, folder / path.name)
            assert hashlib.sha256((folder / "model.py").read_bytes()).hexdigest() == trust
        else:
            assert request.source.kind == "transformers" and not trust
            shutil.copytree(fixture / "snapshot", folder / "snapshot")
        response = launch(folder, cli, trust)
        assert response["model"] == "model.onnx" and response["manifest"] == "manifest.json"
        current = validate(folder / "out", True, Limits())
        for key in ("source", "inputs", "outputs", "dimensions", "relations", "externalWeights",
                    "parameters", "requestSha256"):
            assert current.get(key) == original.get(key), key
        for key in ("guards", "decomposition", "timeSeries", "weightConversions"):
            assert current["capture"].get(key) == original["capture"].get(key), key
        return [v["name"] for v in current["outputs"]]


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("fixture", type=Path)
    parser.add_argument("--cli", action="store_true")
    parser.add_argument("--trust-code-sha256")
    args = parser.parse_args()
    print(replay(args.fixture.resolve(strict=True), args.cli, args.trust_code_sha256))
