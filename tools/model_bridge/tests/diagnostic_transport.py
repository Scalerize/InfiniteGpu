"""Replay a single library request in an isolated host, with no full checkpoint staged."""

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
from engine.diagnostics import Diagnostic, installed
from engine.processing import verified_reply
from isolated_bridge import launch


def _failure(report, count):
    assert set(report) == {"ok", "code", "message", "diagnostic"} and report["ok"] is False
    checked = Diagnostic(report["code"], report["diagnostic"], count)
    assert report == checked.report()
    assert "private_unknown" not in json.dumps(report)
    return checked


def replay(fixture: Path, key: str, *, cli: bool):
    data = json.loads((fixture / "request.json").read_bytes())
    source = data["source"]
    assert installed(source["kind"]) and source["path"] == "snapshot"
    with tempfile.TemporaryDirectory() as working:
        folder = Path(working).resolve()
        shutil.copytree(fixture / "snapshot", folder / "snapshot")
        if key == "signature":
            assert "training" not in data
            source.pop("processor", None)
            data["inputs"] = [{"name": "private_unknown", "shape": [2, 4], "dtype": "int64"}]
        elif key == "parameters":
            assert data["training"]["frozen"]["selection"] == "explicit"
            data["training"]["parameters"] = ["private_unknown.left", data["training"]["parameters"][0],
                                                "private_unknown.right"]
        else:
            assert key in ("paired", "context")
            if key == "context":
                source["processor"]["maxLength"] = 1
            shutil.copytree(fixture / "processor", folder / "processor")
            for name in ("image.bin", "audio.wav"):
                if (fixture / name).is_file():
                    shutil.copyfile(fixture / name, folder / name)
        file = folder / "request.json"
        if key == "paired":
            shutil.copyfile(fixture / "request.json", file)
        else:
            file.write_text(json.dumps(data))
        request = read_request(file, None, True)
        reply = launch(folder, cli, allow_failure=key != "paired")
        if key == "paired":
            original = json.loads((fixture / "reply.json").read_bytes())
            assert reply == original
            proof = validate(folder / "out", True, Limits(), processor=reply["processor"])
            verified_reply(request, proof, reply["processor"])
            assert source["processor"]["text"] not in json.dumps(proof)
            return sorted(reply["processor"]["tensors"])
        count = len(request.training.parameters) if request.training else 0
        error = _failure(reply, count)
        if key == "signature":
            assert error.code == "invalid_signature" and error.data["stage"] == "signature"
            assert "input_ids" in error.data["required"] + error.data["optional"]
        elif key == "parameters":
            assert error.code == "invalid_training" and error.data["invalidParameters"] == [0, 2]
        else:
            assert error.code == "context_exceeded" and error.data["stage"] == "processor"
        return error.data


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("fixture", type=Path)
    parser.add_argument("case", choices=("paired", "context", "signature", "parameters"))
    parser.add_argument("--cli", action="store_true")
    args = parser.parse_args()
    print(args.case, replay(args.fixture.resolve(), args.case, cli=args.cli))
