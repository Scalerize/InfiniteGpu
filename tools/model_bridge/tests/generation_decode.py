"""Exercise the isolated tokenizer-only launch with no model or parameter files."""

from __future__ import annotations

import hashlib
import json
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]


def read(path: Path):
    return json.loads(path.read_text(encoding="utf-8"))


def stage(job: Path, fixture: Path) -> dict:
    capture = read(fixture / "out" / "manifest.json")["capture"]
    media = "encoderInput" in capture["generation"]
    public = read(fixture / "decoder.json") if media else capture["processor"]
    if media:
        assert public["className"] == capture["generation"]["tokenizerClass"]
    result = read(fixture / "expected.json")
    actual = result["generated_length"]["values"][0]
    ids = result["generated_ids"]["values"][0][:actual]
    (job / "snapshot").mkdir()
    shutil.copytree(fixture / "processor", job / "processor",
                    ignore=shutil.ignore_patterns("preprocessor_config.json", "processor_config.json"))
    config = job / "snapshot" / "config.json"
    shutil.copyfile(fixture / "snapshot" / "config.json", config)
    request = {"version": 1, "decode": public | {
        "configSha256": hashlib.sha256(config.read_bytes()).hexdigest(), "tokenIds": ids,
    }}
    (job / "request.json").write_bytes(json.dumps(request).encode())
    return request


def launch(job: Path, host: str):
    command = [sys.executable, "-I", "-B", str(HERE / f"{host}.py"), "decode"]
    if host == "bridge":
        command.append("request.json")
    child = subprocess.run(command, cwd=job, capture_output=True, timeout=120)
    assert 0 < len(child.stdout) <= 131072, (child.returncode, child.stderr[:160])
    reply = json.loads(child.stdout)
    assert (child.returncode == 0) == reply["ok"]
    assert not (job / "out").exists()
    return reply


def check(fixture: Path, host: str):
    with tempfile.TemporaryDirectory() as work:
        job = Path(work).resolve()
        stage(job, fixture)
        expected = {"ok": True} | read(fixture / "expected-text.json")
        reply = launch(job, host)
        assert reply == expected, (reply, expected)
        # Replacing a pinned parameter-free config or tokenizer must fail
        # before any Transformers import or native tokenizer initialization.
        for file in (job / "snapshot" / "config.json", job / "processor" / "tokenizer.json"):
            body = file.read_bytes()
            file.write_bytes(body + b"\n")
            assert launch(job, host)["ok"] is False
            file.write_bytes(body)
        (job / "snapshot" / "state-00000.safetensors").write_bytes(b"forbidden")
        assert launch(job, host)["ok"] is False


if __name__ == "__main__":
    import argparse
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("fixtures", type=Path, nargs="+")
    parser.add_argument("--host", choices=("desktop", "bridge", "both"), default="both")
    args = parser.parse_args()
    for directory in args.fixtures:
        for host in (("desktop", "bridge") if args.host == "both" else (args.host,)):
            check(directory.resolve(), host)
            print(directory.name, host, "isolated decoder passed", flush=True)
