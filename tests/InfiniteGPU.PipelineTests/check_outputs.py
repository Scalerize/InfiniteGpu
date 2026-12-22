"""Offline adapter qualification. Run against reviewed public checkpoints using the bundled interpreter."""
import base64
import importlib.util
import io
import json
from pathlib import Path
import tempfile
import traceback
import sys

repo = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location('adapter', repo / 'desktop/InfiniteGPU.Pipelines/worker.py')
adapter = importlib.util.module_from_spec(spec)
spec.loader.exec_module(adapter)
models = repo / 'artifacts/hf/models'
examples = [
    ('sentence-transformers_all-MiniLM-L6-v2', 'sentence-similarity', dict(text='A car.', other='A car.')),
    ('distilbert_distilbert-base-uncased-finetuned-sst-2-english', 'text-classification', dict(text='I love this project.')),
    ('google_vit-base-patch16-224', 'image-classification', dict(image=True)),
    ('kakao-enterprise_vits-ljs', 'text-to-audio', dict(text='Hello, welcome to the test.')),
    ('openai_whisper-tiny', 'automatic-speech-recognition', dict(audio=True)),
    ('Qwen_Qwen2.5-0.5B-Instruct', 'text-generation', dict(prompt='The capital of France is')),
    ('HuggingFaceTB_SmolVLM-256M-Instruct', 'image-text-to-text', dict(image=True, prompt='What color is the image?')),
]
with tempfile.TemporaryDirectory() as directory:
    root = Path(directory)
    adapter.prepare(root, 4)
    import numpy as np
    from PIL import Image
    from scipy.io import wavfile
    Image.new("RGB", (192, 192), color="red").save(root / "input.image", "PNG")
    wavfile.write(root / "input.audio", 16000, np.zeros(16000, dtype=np.int16))
    failed = []
    for model, task, data in examples:
        if len(sys.argv) > 1 and task not in sys.argv[1:]:
            continue
        try:
            path = next((models / model).iterdir())
            result = adapter.run(root, path, dict(pipeline=task, inputs=data, maxNewTokens=16))
            assert result["ok"] and result["seconds"] > 0
            if 'binary' in result:
                wav = base64.b64decode(result['binary'])
                rate, audio = wavfile.read(io.BytesIO(wav))
                assert result["format"] == "wav" and len(audio) > 1000 and rate > 0
                assert np.abs(audio.astype(np.float32)).max() > (32 if audio.dtype == np.int16 else .001)
                (root / 'input.audio').write_bytes(wav)
                print(task, 'PASS', len(audio), rate, flush=True)
            else:
                print(task, json.dumps(result, default=adapter.serialize, allow_nan=False)[:220], flush=True)
                if task == 'sentence-similarity':
                    assert result['json']['score'] > .99
                elif task == 'text-classification':
                    assert result['json'][0]['label'] == 'POSITIVE'
                elif task in ('text-generation', 'image-text-to-text'):
                    assert result['text'] and result['inputUnits'] > 0 and result['outputUnits'] > 0
                elif task == 'automatic-speech-recognition' and not sys.argv[1:]:
                    assert 'hello' in result['text'].lower()
                elif task == 'image-classification':
                    assert result['json'][0]['score'] > 0
        except Exception:
            failed.append(task)
            traceback.print_exc()
    print('Failures', failed, flush=True)
    sys.exit(1 if failed else 0)
