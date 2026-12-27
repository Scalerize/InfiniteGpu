"""Generate test-only PCM frames without a decoder or external input."""

import io
import wave


def wave_bytes(samples, width=2, channels=1, rate=16000):
    buffer = io.BytesIO()
    with wave.open(buffer, "wb") as stream:
        stream.setparams((channels, width, rate, 0, "NONE", "not compressed"))
        body = b"".join(int(value).to_bytes(width, "little", signed=width != 1) for value in samples)
        stream.writeframes(body)
    return buffer.getvalue()
