"""Build a deterministic Windows Python runtime without running package installers or model code."""
import argparse
import hashlib
import json
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile
import zipfile
import zlib
from email.parser import BytesParser
from pathlib import Path, PurePosixPath
from urllib.request import urlopen

ROOT = Path(__file__).resolve().parent
LICENSES = ROOT / "licensing"
PYTHON = "python-3.12.10-embed-amd64.zip"
PYTHON_SHA = "4acbed6dd1c744b0376e3b1cf57ce906f9dc9e95e68824584c8099a63025a3c3"
SITE = "Lib/site-packages/"
INDEX = "Licenses/manifest.json"
RIGHTS = re.compile(r"(licen[cs]e|copying|notice|copyright)", re.I)


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def verified(path, expected):
    if digest(path) != expected:
        raise ValueError(f"Unexpected SHA-256 for {path.name}")
    return path


def requirements():
    result = {}
    for line in (ROOT / "requirements.lock").read_text().splitlines():
        match = re.fullmatch(r"([a-z0-9_]+)==([a-z0-9.]+) --hash=sha256:([a-f0-9]{64})", line)
        if not match or match[1] in result:
            raise ValueError("Expected one hashed wheel per distribution")
        result[match[1]] = {"version": match[2], "sha256": match[3]}
    return result


def wheels(cache, locked, offline):
    cache.mkdir(parents=True, exist_ok=True)
    missing = any(not list(cache.glob(f"{name}-{info['version']}-*.whl")) for name, info in locked.items())
    if missing and not offline:
        subprocess.run([sys.executable, "-m", "pip", "download", "--only-binary=:all:",
                        "--platform", "win_amd64", "--python-version", "3.12", "--abi", "cp312",
                        "--implementation", "cp", "--disable-pip-version-check", "--require-hashes",
                        "--no-deps", "--dest", str(cache), "-r", str(ROOT / "requirements.lock")], check=True)
    for name, info in sorted(locked.items()):
        paths = sorted(cache.glob(f"{name}-{info['version']}-*.whl"))
        wheel = next((p for p in paths if digest(p) == info["sha256"]), None)
        if not wheel:
            raise ValueError(f"Missing or unrecognized wheel for {name} {info['version']}")
        yield wheel


def resource(entry, cache, offline):
    path = cache / entry["sha256"]
    if not path.exists():
        if offline:
            raise ValueError(f"Missing offline resource {entry['url']}")
        cache.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(dir=cache) as folder:
            download = Path(folder) / "download"
            with urlopen(entry["url"], timeout=45) as source, download.open("wb") as target:
                shutil.copyfileobj(source, target, 1024 * 1024)
            verified(download, entry["sha256"]).replace(path)
    else:
        verified(path, entry["sha256"])
    if "member" not in entry:
        return path.read_bytes()
    # Read a single notice in memory. Never unpack or install a license provider's binaries.
    if entry["url"].endswith(".whl"):
        with zipfile.ZipFile(path) as archive:
            return archive.read(entry["member"])
    with tarfile.open(path, "r:gz") as archive:
        return archive.extractfile(entry["member"]).read()


def runtime_file(name):
    parts = PurePosixPath(name).parts
    if not parts or ".." in parts or "\\" in name or ":" in name or name.startswith("/"):
        raise ValueError("Invalid runtime path")
    suffix = PurePosixPath(name).suffix.lower()
    if name.endswith("/") or "__pycache__" in parts or suffix in (".pyc", ".pdb"):
        return False
    if RIGHTS.search(parts[-1]):
        return True
    return (not name.startswith(("bin/", "torch/include/")) and "tests" not in parts
            and suffix not in (".h", ".hpp", ".lib", ".pyi") and name != "torchvision/python312.dll")


def notices(wheel, files):
    for meta in sorted(n for n in files if n.endswith(".dist-info/METADATA")):
        pkg = BytesParser().parsebytes(wheel.read(meta), headersonly=True)
        prefix = meta.rsplit("/", 1)[0] + "/"
        paths = sorted(SITE + n for n in files if n.startswith(prefix) and RIGHTS.search(n[len(prefix):]))
        name = pkg["Name"]
        if not paths and name in ("kernels", "tokenizers", "sentencepiece"):
            paths = [f"Licenses/{name}.txt"]
        if not paths:
            raise ValueError(f"No notice for {name}")
        yield f"{name} {pkg['Version']}\n" + "\n".join("    " + p for p in paths)


def copy_archive(output, source, index, is_python=False):
    with zipfile.ZipFile(source) as archive:
        files = sorted(path for path in archive.namelist() if runtime_file(path))
        if not is_python:
            index.extend(notices(archive, files))
        for path in files:
            if is_python:
                if path == "python312._pth":
                    continue
                target = path
            elif ".data/" in path.split("/", 1)[0] + "/":
                # Pure Python and native wheel layouts. The current lock only includes a SymPy manpage.
                _, kind, name = path.split("/", 2)
                if kind not in ("purelib", "platlib", "data"):
                    raise ValueError(f"Review wheel layout for {source.name}")
                target = (SITE if kind != "data" else "") + name
            else:
                target = SITE + path
            if target in output.NameToInfo:
                raise ValueError(f"Duplicate packaged path {target}")
            # ZipFile.open(name, 'w') fixes timestamps to 1980 and streams the largest native libraries.
            with archive.open(path) as reader, output.open(target, "w") as writer:
                shutil.copyfileobj(reader, writer, 1024 * 1024)


def check_sources(archive, name, version, prefix):
    path = f"Sources/{name}-{version}.tar.gz"
    with archive.open(path) as stream, tarfile.open(fileobj=stream, mode="r:gz") as source:
        originals = {p.split("/" + name + "/", 1)[1]: p for p in source.getnames()
                     if "/" + name + "/" in p and p.endswith(".py")}
        shipped = [p for p in archive.namelist() if p.startswith(prefix) and p.endswith(".py")]
        if not shipped:
            raise ValueError(f"No installed source for {name}")
        for path in shipped:
            original = originals[path.removeprefix(prefix)]
            before = source.extractfile(original).read().replace(b"\r\n", b"\n")
            if before != archive.read(path).replace(b"\r\n", b"\n"):
                raise ValueError(f"Source mismatch for {path}")


def build(cache, output, offline):
    output.mkdir(parents=True, exist_ok=True)
    target = output / "InfiniteGPU.Pipelines.zip"
    checksum = target.with_suffix(".zip.sha256")
    locked = requirements()
    assets = json.loads((LICENSES / "resources.json").read_text(encoding="utf-8"))
    local = {"infinitegpu_voice.py": ROOT / "infinitegpu_voice.py",
             "THIRD-PARTY-NOTICES.txt": LICENSES / "NOTICE.txt"}
    sources = {key: path.read_text(encoding="utf-8").encode() for key, path in local.items()}
    manifest = json.dumps({
        "python": {"file": PYTHON, "sha256": PYTHON_SHA}, "wheels": locked, "resources": assets,
        "inputs": {name: hashlib.sha256(data).hexdigest() for name, data in
                   {**sources, "package.py": Path(__file__).read_text(encoding="utf-8").encode()}.items()},
        "zlib": zlib.ZLIB_RUNTIME_VERSION,
    }, indent=2, sort_keys=True).encode()
    if target.exists() and checksum.exists() and checksum.read_text().strip() == digest(target):
        with zipfile.ZipFile(target) as old:
            if INDEX in old.namelist() and old.read(INDEX) == manifest:
                print("Verified cached offline runtime", target)
                return
    embedded = verified(cache / PYTHON, PYTHON_SHA)
    packages = list(wheels(cache / "wheels", locked, offline))
    index = []
    with tempfile.TemporaryDirectory(dir=output) as temp:
        path = Path(temp) / target.name
        with zipfile.ZipFile(path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=3) as archive:
            def write(name, data):
                with archive.open(name, "w") as entry:
                    entry.write(data)

            for name, entry in sorted(assets.items()):
                write(name, resource(entry, cache / "resources", offline))
            copy_archive(archive, embedded, index, is_python=True)
            write("python312._pth", b"python312.zip\r\n.\r\nLib/site-packages\r\nimport site\r\n")
            for wheel in packages:
                copy_archive(archive, wheel, index)
            write(INDEX, manifest)
            write("infinitegpu_voice.py", sources["infinitegpu_voice.py"])
            notices_file = sources["THIRD-PARTY-NOTICES.txt"] + ("\n" + "\n\n".join(sorted(index)) + "\n").encode()
            write("THIRD-PARTY-NOTICES.txt", notices_file)
        with zipfile.ZipFile(path) as archive:
            for expected in ["python.exe", "python312.dll", "python312._pth", "cmudict.dict", "infinitegpu_voice.py",
                             SITE + "transformers/__init__.py", SITE + "torch/__init__.py", "THIRD-PARTY-NOTICES.txt"]:
                archive.getinfo(expected)
            check_sources(archive, "autocommand", "2.2.2", SITE + "setuptools/_vendor/autocommand/")
            check_sources(archive, "tqdm", locked["tqdm"]["version"], SITE + "tqdm/")
        sha = digest(path)
        path.replace(target)
        checksum.write_text(sha + "\n", encoding="ascii")
    print("Embedded runtime", len(packages), "wheels", target.stat().st_size, "bytes", sha)


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("--cache", type=Path, required=True)
    cli.add_argument("--output", type=Path, required=True)
    cli.add_argument("--offline", action="store_true")
    args = cli.parse_args()
    build(args.cache, args.output, args.offline)
