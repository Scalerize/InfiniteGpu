"""Reproduce the lab's short WAV with the extracted desktop runtime and local VITS weights."""
import argparse
import base64
import hashlib
import importlib.util
import io
from pathlib import Path
import tempfile
from unittest.mock import patch
import wave

ROOT = Path(__file__).resolve().parents[2]
VOICE = ROOT / "artifacts/hf/models/kakao-enterprise_vits-ljs/3bcb8321394f671bd948ebf0d086d694dda95464"
PHRASE = "Hello, welcome to the test."


def synthesize():
    if not (VOICE / "model.safetensors").is_file() or importlib.util.find_spec("infinitegpu_voice") is None:
        raise SystemExit("Use the extracted release runtime and stage the pinned VITS model first.")
    spec = importlib.util.spec_from_file_location("adapter", ROOT / "desktop/InfiniteGPU.Pipelines/worker.py")
    adapter = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(adapter)
    blocked = AssertionError("This fixture must be generated offline.")
    with patch("socket.socket.connect", side_effect=blocked), patch("socket.getaddrinfo", side_effect=blocked), \
            tempfile.TemporaryDirectory() as work:
        adapter.prepare(Path(work), 2)
        result = adapter.run(Path(work), VOICE, {"pipeline": "text-to-audio", "inputs": {"text": PHRASE}})
        content = base64.b64decode(result["binary"], validate=True)
    with wave.open(io.BytesIO(content), "rb") as wav:
        if wav.getnchannels() != 1 or wav.getsampwidth() != 2 or not any(wav.readframes(wav.getnframes())):
            raise SystemExit("Invalid VITS waveform.")
    return content


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("output", type=Path, help="New .wav file, never overwritten")
    target = cli.parse_args().output
    if target.suffix.lower() != ".wav" or target.exists():
        cli.error("Choose a new .wav file.")
    data = synthesize()
    with target.open("xb") as file:
        file.write(data)
    print(len(data), "bytes", hashlib.sha256(data).hexdigest())
