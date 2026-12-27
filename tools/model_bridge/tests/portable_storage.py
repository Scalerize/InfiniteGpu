"""Offline test of eight native checkpoint layouts, desktop export and two-stage .NET execution."""

from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

HERE = Path(__file__).resolve().parent
BRIDGE = HERE.parent
REPO = BRIDGE.parents[1]
PROJECT = REPO / "tests" / "InfiniteGPU.PartitionTests" / "InfiniteGPU.PartitionTests.csproj"
sys.path[:0] = [str(BRIDGE), str(HERE)]

from bridge import validate
from engine.contract import Limits, is_link, read_request
from engine.weights import inspect_source
from portable_layout import APPROVAL, FORMATS, Program


def environment(root: Path) -> dict:
    env = os.environ | {
        "HF_HUB_OFFLINE": "1", "HF_HUB_DISABLE_TELEMETRY": "1", "DIFFUSERS_OFFLINE": "1",
        "TRANSFORMERS_OFFLINE": "1", "OMP_NUM_THREADS": "1", "MKL_NUM_THREADS": "1",
        "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE": "true",
        "INFINITEGPU_BRIDGE_FIXTURES": str(root),
    }
    env.pop("INFINITEGPU_STAGE_STORAGE", None)
    return env


def verify_results(path: Path):
    # A test runner may report success when the filter found no tests.
    results = ET.parse(path).findall(".//{*}UnitTestResult")
    if len(results) != len(FORMATS) or any(t.get("outcome") != "Passed" for t in results):
        raise RuntimeError(f"Expected {len(FORMATS)} passing storage tests in {path}")


def dotnet(root: Path, env: dict, config: str, *, stage: bool, build: bool):
    result = root / "multiformat" / "results" / ("stage.trx" if stage else "execute.trx")
    result.parent.mkdir(exist_ok=True)
    command = [
        "dotnet", "test", str(PROJECT), "--configuration", config, "--no-restore", "-m:1",
        "--filter", "FullyQualifiedName~PortableStorageTests.PartitionFromRealDirectory",
        "--results-directory", str(result.parent),
        "--logger", f"trx;LogFileName={result.name}",
    ]
    if not build:
        command.append("--no-build")
    test_env = env | {"INFINITEGPU_STAGE_STORAGE": "1"} if stage else env
    subprocess.run(command, cwd=REPO, env=test_env, check=True, timeout=900)
    verify_results(result)


def staged_snapshot(folder: Path, revision: str, *, program: Program = Program.SPATIAL):
    count = 2 if folder.name == "shards" else 1
    names = {f"state-{i:05d}.safetensors" for i in range(count)}
    entries = list(folder.iterdir())
    if (is_link(folder) or {e.name for e in entries} != names | {"request.json", "model.py"}
            or any(not e.is_file() or is_link(e) or e.stat().st_nlink != 1 for e in entries)):
        raise ValueError(f"{folder.name} has an unexpected staging layout")
    # Only the reviewed source shipped alongside this script is approved.
    # Neither a staged digest nor an arbitrary local module can grant trust.
    if not isinstance(program, Program) or (folder / "model.py").read_bytes() != program.code:
        raise ValueError("The staged program differs from the reviewed test source")
    request = read_request(folder / "request.json", program.approval, True)
    source = request.source
    if (source.kind != "module" or source.path != folder / "model.py" or source.revision != revision
            or {h.file for h in source.external} != names or request.training or source.adapters or source.weights):
        raise ValueError(f"{folder.name} is not the expected pinned inference request")
    snapshot = inspect_source(source, Limits())
    if sum((folder / name).stat().st_size for name in names) != snapshot.header_bytes:
        raise ValueError(f"{folder.name} has unexpected payload bytes")
    return snapshot


def export(folder: Path, env: dict, revision: str, *, program: Program = Program.SPATIAL):
    snapshot = staged_snapshot(folder, revision, program=program)
    command = [sys.executable, "-I", "-B", str(BRIDGE / "desktop.py"), "export",
               "--trust-code-sha256", program.approval]
    result = subprocess.run(command, cwd=folder, env=env, timeout=300, capture_output=True)
    if result.returncode or not json.loads(result.stdout).get("ok"):
        raise RuntimeError(f"Desktop export failed for {folder.name} ({result.returncode}): {result.stdout[:512]!r}")
    proof = validate(folder / "out", True, Limits())
    expected = {key: value.value() for key, value in snapshot.external.items()}
    actual = proof["externalWeights"]
    if (proof["source"]["sha256"] != snapshot.fingerprint or len(actual) != len(expected)
            or {w["name"]: w for w in actual} != expected):
        raise ValueError(f"{folder.name} changed a physical tensor binding")
    print(folder.name, proof["graph"]["sha256"], flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("workspace", type=Path, help="Local workspace without a multiformat subdirectory")
    parser.add_argument("--configuration", choices=("Release", "Debug"), default="Release")
    parser.add_argument("--no-build", action="store_true", help="Use already built .NET tests")
    args = parser.parse_args()
    root = args.workspace.resolve()
    root.mkdir(exist_ok=True, parents=True)
    folder = root / "multiformat"
    if folder.exists() or is_link(folder):
        parser.error("Choose a workspace without an existing multiformat subdirectory")
    env = environment(root)
    # Keep one ML process alive at a time, independently of the test host.
    subprocess.run([sys.executable, "-I", "-B", str(HERE / "multiformat_fixtures.py"), str(folder)],
                   cwd=REPO, env=env, check=True, timeout=180)
    identity = json.loads((folder / "identity.json").read_text(encoding="utf-8"))
    if identity["trust"] != APPROVAL:
        raise ValueError("Fixture approval mismatch")
    dotnet(root, env, args.configuration, stage=True, build=not args.no_build)
    for name in FORMATS:
        export(folder / "exports" / name, env, identity["revision"])
    dotnet(root, env, args.configuration, stage=False, build=False)


if __name__ == "__main__":
    main()
