"""Build the offline, single-process Windows capture image from pinned distributions.

No user environment, site-packages, PATH lookup or executable downloaded by the
model is used at run time. The entire image is covered by the signed MSI manifest.
"""
from __future__ import annotations

import argparse
import hashlib
import pathlib
import re
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.request
import zipfile


Path = pathlib.Path
BRIDGE = Path(__file__).resolve().parent / "model_bridge"
LOCK = BRIDGE / "requirements-win-py312.lock"
TRAINING = BRIDGE / "requirements-training-win-py312.lock"
PYTHON = "python-3.12.10-embed-amd64.zip"
SOURCE = "https://www.python.org/ftp/python/3.12.10/" + PYTHON
SHA256 = "4acbed6dd1c744b0376e3b1cf57ce906f9dc9e95e68824584c8099a63025a3c3"
MAX_FILES = 80_000
MAX_IMAGE = 2 << 30


def digest(file: Path) -> str:
    with file.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def interpreter(cache: Path, image: Path) -> None:
    installer = cache / PYTHON
    if not installer.exists():
        with urllib.request.urlopen(SOURCE, timeout=90) as response, tempfile.NamedTemporaryFile(
            dir=cache, delete=False
        ) as file:
            shutil.copyfileobj(response, file, 1 << 20)
        temporary = Path(file.name)
        if digest(temporary) != SHA256:
            temporary.unlink()
            raise ValueError("Invalid CPython distribution")
        temporary.replace(installer)
    if digest(installer) != SHA256:
        raise ValueError("CPython archive does not match the reviewed release")
    with zipfile.ZipFile(installer) as archive:
        archive.extractall(image)
    (image / "python312._pth").write_text("python312.zip\n.\npackages\n", encoding="ascii")


def dependencies(cache: Path, image: Path, offline: bool) -> list[tuple[str, Path]]:
    wheels = cache / "wheels"
    wheels.mkdir(exist_ok=True)
    pip = [sys.executable, "-I", "-m", "pip", "--disable-pip-version-check", "--no-input"]
    locked = ["--only-binary=:all:", "--no-deps", "--require-hashes", "-r", str(LOCK), "-r", str(TRAINING)]
    if not offline:
        subprocess.run(pip + ["download", "--dest", str(wheels)] + locked, check=True)
    # Read each reviewed wheel directly into the image. No scripts, pip-generated
    # launchers, unpinned host modules or C/C++ SDKs are needed by the embedded interpreter.
    by_hash = {digest(path): path for path in wheels.glob("*.whl")}
    selected = []
    for spec, prefix in ((LOCK, "packages"), (TRAINING, "training-cpu")):
        shutil.copyfile(spec, image / spec.name)
        for line in spec.read_text(encoding="utf-8").splitlines():
            if not line.strip() or line.startswith("#"):
                continue
            match = re.fullmatch(r"[a-zA-Z0-9._-]+==[^ ]+ --hash=sha256:([a-f0-9]{64})", line)
            if match is None or match[1] not in by_hash:
                raise ValueError(f"Missing reviewed wheel for {line.split('==')[0]}")
            selected.append((prefix, by_hash[match[1]]))
    for name in ("desktop.py", "bridge.py", "worker.py", "RUNTIME-NOTICES.txt"):
        shutil.copyfile(BRIDGE / name, image / name)
    (image / "engine").mkdir()
    for module in (BRIDGE / "engine").glob("*.py"):
        shutil.copyfile(module, image / "engine" / module.name)
    return selected


def runtime_part(name: str) -> bool:
    # No trust store is used by the offline interpreter. Keep package metadata
    # and licenses, but never deliver certificate bundles as desktop payloads.
    if name == "certifi/cacert.pem":
        return False
    if name.startswith(("torch/include/", "torch/share/", "onnx/backend/test/", "onnx/test/")) and not name.endswith("/__init__.py"):
        return False
    if name.endswith((".pyi", ".lib", ".h", ".hpp", ".cpp", ".cc", ".cuh", ".cu", ".f90")):
        return False
    return "tests" not in name.split("/") and "__pycache__" not in name.split("/")


def pack(image: Path, output: Path, wheels: list[tuple[str, Path]]) -> None:
    files = sorted(file for file in image.rglob("*") if file.is_file())
    if not files or len(files) > MAX_FILES or sum(file.stat().st_size for file in files) > MAX_IMAGE:
        raise ValueError("Capture image exceeds the desktop extraction budget")
    if len({file.relative_to(image).as_posix().lower() for file in files}) != len(files):
        raise ValueError("Ambiguous runtime paths")
    with zipfile.ZipFile(output, mode="x", compression=zipfile.ZIP_DEFLATED) as archive:
        names = set()
        total = 0

        def append(name, source, size):
            nonlocal total
            total += size
            if len(names) >= MAX_FILES or total > MAX_IMAGE or name.lower() in names:
                raise ValueError("Invalid image budget or duplicate path")
            if "\\" in name or ":" in name or any(part in ("", ".", "..") for part in name.split("/")):
                raise ValueError("Invalid runtime path")
            if name.lower().endswith((".key", ".pfx", ".p12", ".snk", ".pubxml", ".user", ".pem")):
                raise ValueError("Unexpected private file")
            names.add(name.lower())
            info = zipfile.ZipInfo(name, (2026, 1, 1, 0, 0, 0))
            info.compress_type = zipfile.ZIP_DEFLATED
            with archive.open(info, "w") as destination:
                shutil.copyfileobj(source, destination, 1024 * 1024)

        for file in files:
            if file.is_symlink() or file.suffix.lower() in {".pfx", ".p12", ".key", ".snk", ".pubxml", ".user"}:
                raise ValueError("Unexpected file in capture runtime")
            with file.open("rb") as source:
                append(file.relative_to(image).as_posix(), source, file.stat().st_size)
        for prefix, wheel in wheels:
            with zipfile.ZipFile(wheel) as package:
                for member in package.infolist():
                    name = member.filename
                    if member.is_dir() or not runtime_part(name):
                        continue
                    if name.split("/")[0].endswith(".data"):
                        _, role, name = name.split("/", 2)
                        if role not in ("purelib", "platlib"):
                            continue
                    with package.open(member) as source:
                        append(prefix + "/" + name, source, member.file_size)


def installed_image(archive: Path, folder: Path) -> str:
    """Make each MSI file independently repairable and hash the exact uncompressed bytes."""
    folder.mkdir()
    runtime = folder / "Runtime"
    runtime.mkdir()
    hashes = []
    with zipfile.ZipFile(archive) as source:
        for item in source.infolist():
            path = runtime / item.filename
            if (not path.resolve().is_relative_to(runtime.resolve()) or
                    any(ord(c) < 32 or c in ":\\" for c in item.filename) or
                    any(p in ("", ".", "..") or p.endswith((" ", ".")) for p in item.filename.split("/"))):
                raise ValueError("Invalid runtime entry")
            path.parent.mkdir(exist_ok=True, parents=True)
            sha = hashlib.sha256()
            with source.open(item) as contents, path.open("xb") as target:
                while data := contents.read(1024 * 1024):
                    target.write(data)
                    sha.update(data)
            hashes.append(f"{sha.hexdigest()} {item.file_size} {item.filename}\n")
    proof = folder / "runtime.index"
    proof.write_bytes("".join(sorted(hashes)).encode("utf-8"))
    identity = digest(proof)
    (folder / "runtime.sha256").write_text(identity, encoding="ascii")
    return identity


def publish_image(staged: Path, destination: Path) -> None:
    """Keep the Windows directory rename atomic even when a new file is briefly open."""
    for delay in (0.1, 0.2, 0.4, 0.8, 1.6, 2.0):
        try:
            staged.rename(destination)
            return
        except PermissionError as error:
            # Windows may report ACCESS_DENIED instead of SHARING_VIOLATION for
            # a directory with an open descendant. Never replace a competing image.
            if getattr(error, "winerror", None) not in (5, 32, 33) or destination.exists():
                raise
            time.sleep(delay)
    staged.rename(destination)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--cache", type=Path, default=BRIDGE.parents[1] / "artifacts" / "capture-deps")
    parser.add_argument("--offline", action="store_true")
    parser.add_argument("--installed", action="store_true",
                        help="Output a new signed-installer source directory instead of a portable archive")
    args = parser.parse_args()
    if sys.version_info[:2] != (3, 12) or sys.platform != "win32" or sys.maxsize < 2**32:
        parser.error("Use Windows x64 CPython 3.12")
    cache, output = args.cache.resolve(), args.output.resolve()
    if args.installed and output.exists():
        parser.error("Use a new installer staging folder")
    cache.mkdir(parents=True, exist_ok=True)
    output.parent.mkdir(parents=True, exist_ok=True)
    if args.offline and not (cache / PYTHON).exists():
        parser.error("Offline mode requires the pinned CPython archive in the cache")
    with tempfile.TemporaryDirectory(prefix="ig-capture-") as directory:
        image = Path(directory) / "runtime"
        interpreter(cache, image)
        wheels = dependencies(cache, image, args.offline)
        with tempfile.TemporaryDirectory(dir=output.parent) as stage:
            archive = Path(stage) / "runtime.zip"
            pack(image, archive, wheels)
            if args.installed:
                folder = Path(stage) / "Capture"
                checked = installed_image(archive, folder)
                publish_image(folder, output)
                print(f"Capture runtime index SHA-256 {checked}")
                return
            checked = digest(archive)
            archive.replace(output)
            output.with_suffix(".sha256").write_text(checked, encoding="ascii")
    print(f"Capture runtime {output.stat().st_size} bytes, SHA-256 {checked}")


if __name__ == "__main__":
    main()
