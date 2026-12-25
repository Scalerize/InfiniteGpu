"""Build or verify the self-contained Linux App Service ZIP on any host."""

import argparse
import os
from pathlib import Path
import stat
import subprocess
import tempfile
import zipfile


ROOT = Path(__file__).resolve().parents[1]
APP = "InfiniteGPU.Backend"
REQUIRED = {APP, APP + ".dll", APP + ".runtimeconfig.json", "libhostfxr.so", "libcoreclr.so"}


def mode(name):
    executable = name in {APP, "createdump"} or name.endswith(".so")
    return stat.S_IFREG | (0o755 if executable else 0o644)


def verify(path):
    with zipfile.ZipFile(path) as archive:
        missing = REQUIRED.difference(archive.namelist())
        if missing:
            raise ValueError(f"Missing files at the ZIP root: {sorted(missing)}")
        for entry in archive.infolist():
            name = entry.filename
            if entry.external_attr >> 16 != mode(name):
                raise ValueError(f"Invalid Linux permissions for {name}, expected {mode(name):o}")
            if Path(name).name.startswith(".env") or name == "appsettings.Development.json":
                raise ValueError(f"Local settings in ZIP: {name}")
        corrupt = archive.testzip()
        if corrupt:
            raise ValueError(f"Corrupt ZIP entry: {corrupt}")
        print(f"Verified {len(archive.infolist())} files and Linux permissions in {path}")


def build(path):
    with tempfile.TemporaryDirectory() as work:
        publish = Path(work) / "publish"
        subprocess.run(
            ["dotnet", "publish", str(ROOT / "backend" / APP), "-c", "Release",
             "-r", "linux-x64", "--self-contained", "true", "-o", str(publish)],
            env={**os.environ, "DOTNET_ENVIRONMENT": "Production", "ASPNETCORE_ENVIRONMENT": "Production"},
            check=True,
        )
        path.parent.mkdir(parents=True, exist_ok=True)
        with zipfile.ZipFile(path, "x", compression=zipfile.ZIP_DEFLATED) as archive:
            for file in sorted(publish.rglob("*")):
                if file.is_file():
                    name = file.relative_to(publish).as_posix()
                    archive.write(file, name)
                    entry = archive.getinfo(name)
                    entry.create_system = 3  # Unix, including when built on Windows.
                    entry.external_attr = mode(name) << 16
    verify(path)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("archive", type=Path)
    parser.add_argument("--verify", action="store_true", help="Check an existing ZIP without rebuilding.")
    args = parser.parse_args()
    (verify if args.verify else build)(args.archive)
