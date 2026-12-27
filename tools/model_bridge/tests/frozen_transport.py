"""Replay a generated frozen-* fixture without ever staging the full checkpoint."""

from __future__ import annotations

import argparse
import json
import shutil
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from bridge import validate
from engine.contract import Limits, read_request
from engine.frozen_contract import SELECTION, SELECTION_REPLY, TRAINABLE, validate_artifact, validate_selection
from frozen_source import approval
from isolated_bridge import launch


def replay(fixture: Path, cli: bool):
    original = json.loads((fixture / "out" / "manifest.json").read_bytes())
    with tempfile.TemporaryDirectory() as working:
        root = Path(working).resolve()
        out = root / "out"
        shutil.copyfile(fixture / "request.json", root / "request.json")
        digest = approval(fixture)
        if digest:
            for file in (fixture / "model.py", *fixture.glob("state-?????.safetensors")):
                shutil.copyfile(file, root / file.name)
        else:
            for folder in (fixture / "snapshot", *fixture.glob("adapter-?????")):
                shutil.copytree(folder, root / folder.name)
        request = read_request(root / "request.json", digest, True)
        reply = launch(root, cli, digest)
        assert reply == {"ok": True} | SELECTION_REPLY
        validate_selection(out, request, Limits())
        assert (out / SELECTION).read_bytes() == (fixture / SELECTION).read_bytes()
        (out / SELECTION).rename(root / SELECTION)
        out.rmdir()
        shutil.copyfile(fixture / TRAINABLE, root / TRAINABLE)
        request = read_request(root / "request.json", digest, True)
        reply = launch(root, cli, digest)
        assert reply["ok"] and reply["manifest"] == "manifest.json" and reply["model"] == "model.onnx"
        if not cli:
            assert reply == json.loads((fixture / "reply.json").read_bytes())
        proof = validate(out, True, Limits(), artifacts=True)
        validate_artifact(proof, request, Limits())
        for key in ("source", "inputs", "outputs", "externalWeights", "parameters", "requestSha256"):
            assert proof[key] == original[key], key
        for key in ("inputs", "parameters", "frozen"):
            assert proof["trainingArtifacts"][key] == original["trainingArtifacts"][key], key
        return len(proof["trainingArtifacts"]["frozen"]["ports"])


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("fixture", type=Path)
    parser.add_argument("--cli", action="store_true")
    args = parser.parse_args()
    print("verified two-pass export", replay(args.fixture.resolve(), args.cli))
