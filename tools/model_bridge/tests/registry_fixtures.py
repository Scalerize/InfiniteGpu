"""Registry discovery against real, tiny synthetic checkpoints and header-only snapshots."""

from __future__ import annotations

import json
import shutil
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import torch

from engine.contract import TaskSelectionRequired
from fixtures import header_snapshot, save
from interop import compare, session
from library_fixtures import create, examples
from test_interop import capture

MISSING = "UninstalledVisionReadout"


def declaration(root, names=None, **extra):
    config = json.loads((root / "reference" / "config.json").read_bytes())
    config.pop("architectures", None)
    if names is not None:
        config["architectures"] = names
    for folder in ("reference", "snapshot"):
        save(root / folder / "config.json", config | extra)


def _vision(root, missing):
    model = create(root, "vision")
    declaration(root, [MISSING] if missing else None)
    file = root / "request.json"
    payload = json.loads(file.read_bytes())
    payload["source"].update(task="auto", revision=("5" if missing else "4") * 40)
    save(file, payload)
    return model


def _text(root, tied):
    from transformers import BertConfig, BertForMaskedLM, BertForSequenceClassification

    root.mkdir()
    torch.manual_seed(235)
    config = BertConfig(vocab_size=31, hidden_size=8, num_hidden_layers=1,
                        num_attention_heads=2, intermediate_size=12, num_labels=1)
    model = (BertForMaskedLM if tied else BertForSequenceClassification)(config)
    model.save_pretrained(root / "reference")
    headers = header_snapshot(root / "reference", root / "snapshot")
    declaration(root)
    source = {"kind": "transformers", "path": "snapshot", "task": "auto",
              "revision": ("7" if tied else "6") * 40, "externalWeights": headers}
    save(root / "request.json", {"version": 1, "source": source})


def _check(root, proof, model):
    assert proof["source"]["className"] == type(model).__name__
    if "resolution" in proof["source"]:
        resolution = proof["source"]["resolution"]
        assert resolution["method"] == "registry-weights" and resolution["version"] == resolution["matched"] == 1
        assert 1 <= resolution["tested"] <= 16
    with tempfile.TemporaryDirectory() as working:
        folder = Path(working) / "out"
        shutil.copytree(root / "out", folder)
        shutil.copyfile(root / "reference" / "model.safetensors", folder / "state-00000.safetensors")
        engine, _ = session(folder)
        errors = []
        for batch in (1, 2, 5):
            data = examples("vision", batch)
            with torch.no_grad():
                target = model(**data).logits.numpy()
            errors.append(compare(engine, {k: v.numpy() for k, v in data.items()}, {"logits": target}))
        del engine
    save(root / "parity.json", errors)
    return max(entry["logits"] for entry in errors)


def generate(root: Path, case: str):
    if case == "vision":
        model = _vision(root, False)
        proof = capture(root, "out")
        assert "resolution" in proof["source"]
        return proof["source"]["resolution"], _check(root, proof, model)
    if case not in ("unknown", "ambiguous", "tied"):
        raise ValueError(case)
    if case == "unknown":
        _vision(root, True)
        required = {"ViTForImageClassification"}
    else:
        _text(root, case == "tied")
        required = ({"BertForMaskedLM", "BertLMHeadModel"} if case == "tied" else
                    {"BertForSequenceClassification", "BertForMultipleChoice"})
    try:
        capture(root, "out")
    except TaskSelectionRequired as error:
        (root / "out").rmdir()
        reply = error.report()
        assert {item["className"] for item in reply["choices"]} == required, reply
        assert MISSING not in json.dumps(reply)
        save(root / "reply.json", reply)
        return reply["choices"]
    raise AssertionError("A matching directory alone must not replace the declared forward")


if __name__ == "__main__":
    target = Path(sys.argv[1]).resolve(strict=True)
    for profile in sys.argv[2:] or ("vision", "unknown", "ambiguous", "tied"):
        result = generate(target / ("registry-" + profile), profile)
        print(profile, result, flush=True)
