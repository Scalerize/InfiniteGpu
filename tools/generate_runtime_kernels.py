"""Generate typed, versioned provider hints from ONNX Runtime. No model or binary is loaded."""

import argparse
import gzip
import hashlib
import io
import json
from pathlib import Path
import re
import urllib.request

# The extension ships the CPU binary only. DirectML stays on its own released version.
EXTENSION = "1.32.0"
SOURCES = {
    "1.24.4": "581ec65e5dec9dfe7b28cee3e5b850c56eea3876213ccb6a880a8731c6152024",
    "1.23.2": "bd9cad20eb68de87c847945b340ace8b35fd4ff09979b3e8331a67cdfd5ce26e",
    EXTENSION: "8dfde99ece75bbada165a731ad60ddb13eef36405da555ee369149169282b629",
}
OUTPUT = Path(__file__).resolve().parents[1] / "compute/InfiniteGPU.Compute/Operators/runtime-kernels-v1.json.gz"
PROVIDERS = {"CPUExecutionProvider": "cpu", "DmlExecutionProvider": "dml"}


def read(version, local):
    filename = "OperatorKernels-v" + version + ".md"
    if local is not None:
        data = (local / filename).read_bytes()
    else:
        url = f"https://raw.githubusercontent.com/microsoft/onnxruntime/v{version}/docs/OperatorKernels.md"
        with urllib.request.urlopen(url, timeout=30) as response:
            data = response.read(1024 * 1024)
    if hashlib.sha256(data).hexdigest() != SOURCES[version]:
        raise ValueError(f"{filename} does not match the pinned ONNX Runtime source")
    return data.decode("utf-8").splitlines()


def interval(value):
    # KernelRegistry::VerifyVersion uses the resolved schema version. N+ means
    # a registration without an explicit upper bound and matches just N.
    if match := re.fullmatch(r"(\d+)\+?", value):
        return [int(match[1])] * 2
    if match := re.fullmatch(r"\[(\d+), (\d+)]", value):
        return [int(match[1]), int(match[2])]
    raise ValueError(f"Unknown registration range {value}")


def registrations(version, local):
    provider = domain = name = None
    for line in read(version, local):
        if line.startswith("## Operators implemented by "):
            provider = PROVIDERS.get(line.split()[-1])
            if version == EXTENSION and provider != "cpu":
                provider = None
            domain = name = None
        if not provider or not line.startswith("|"):
            continue
        if match := re.fullmatch(r"\|\*\*Operator Domain:\*\* \*([\w.]+)\*\|\|\|\|", line):
            domain = "" if match[1] == "ai.onnx" else match[1]
            name = None
            continue
        if domain is None or line == "| |":
            continue
        operation, _, version_range, constraints = line[1:-1].split("|")
        name = operation or name
        if not name or not re.fullmatch(r"\w+", name):
            raise ValueError("Missing or invalid name")
        masks = {}
        for constraint in constraints.split("<br/> "):
            key, types = constraint.split(" = ")
            if not re.fullmatch(r"\*\*\w+\*\*", key):
                raise ValueError(key)
            dense = [match[1] for kind in types.split(", ") if (match := re.fullmatch(r"tensor\((\w+)\)", kind))]
            if dense:
                masks[key[2:-2]] = dense
        if masks:
            yield [provider, domain, name, *interval(version_range), masks]


def generate(local):
    providers = {version: list(registrations(version, local)) for version in SOURCES}
    print(", ".join(f"{key} ({len(entries)} dense registrations)" for key, entries in providers.items()))
    content = json.dumps({"version": 1, "sources": SOURCES, "runtimes": providers},
                         separators=(",", ":"), sort_keys=True).encode("ascii")
    # Use the same fixed gzip header on Windows and Linux.
    stream = io.BytesIO()
    with gzip.GzipFile(fileobj=stream, mode="wb", compresslevel=9, mtime=0) as archive:
        archive.write(content)
    return stream.getvalue()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source-dir", type=Path, help="Local OperatorKernels-v<VERSION>.md files")
    parser.add_argument("--check", action="store_true")
    args = parser.parse_args()
    data = generate(args.source_dir)
    if args.check:
        if gzip.decompress(OUTPUT.read_bytes()) != gzip.decompress(data):
            raise SystemExit("Regenerate the runtime catalog using the pinned sources")
    else:
        OUTPUT.write_bytes(data)


if __name__ == "__main__":
    main()
