"""Offline CPU checks for the six small, pinned examples in the inference lab."""
import gc
import importlib.util
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

REPO = Path(__file__).resolve().parents[2]
LAB = REPO / "tools/inference-lab"
sys.path.insert(0, str(LAB))
from cases import check_output, fixture, validate

spec = importlib.util.spec_from_file_location("adapter", REPO / "desktop/InfiniteGPU.Pipelines/worker.py")
adapter = importlib.util.module_from_spec(spec)
spec.loader.exec_module(adapter)


class CandidateTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        for target in ("socket.socket.connect", "socket.getaddrinfo"):
            cls.enterClassContext(patch(target, side_effect=AssertionError("Offline test")))
        cls.root = Path(cls.enterClassContext(tempfile.TemporaryDirectory()))
        cls.cases = json.loads((LAB / "examples/candidates.json").read_text(encoding="utf-8"))["cases"]
        adapter.prepare(cls.root, 2)

    def tearDown(self):
        gc.collect()

    def evaluate(self, repository):
        import torch
        case, = [c for c in self.cases if c["model"] == repository]
        validate(case)
        task = case["pipeline"]
        folder = REPO / "artifacts/hf/models" / repository.replace("/", "_") / case["revision"]
        if not (folder / "model.safetensors").is_file():
            self.skipTest(f"Stage {repository}@{case['revision']} first")
        self.assertLessEqual(sum(f.stat().st_size for f in folder.iterdir() if f.is_file()), 2 << 30)
        values = case["inputs"].copy()
        for name in ("image", "audio"):
            if name in values:
                _, content = fixture(values[name]["$file"], {})
                (self.root / ("input." + name)).write_bytes(content)
                values[name] = True
        torch.manual_seed(0)
        request = dict(pipeline=task, inputs=values, maxNewTokens=16)
        response = adapter.run(self.root, folder, request)
        self.assertTrue(response["ok"])
        self.assertGreater(response["seconds"], 0)
        if task == "text2text-generation":
            self.assertGreater(response["inputUnits"], 0)
            self.assertTrue(0 < response["outputUnits"] <= request["maxNewTokens"])
            if repository == "google/flan-t5-small":
                from transformers import AutoTokenizer
                tokenizer = AutoTokenizer.from_pretrained(folder, local_files_only=True)
                # The generated EOS counts. The decoder's initial pad does not.
                self.assertEqual(len(tokenizer.encode("Merci.")), response["outputUnits"])
        value = {"text": response["text"]} if "text" in response else {"result": response["json"]}
        wire = json.dumps(value, default=adapter.serialize, allow_nan=False)
        print(repository, f"{response['seconds']:.3f}s", wire[:500], flush=True)
        result = json.loads(wire)
        fields = [{"name": "text", "kind": "text"}] if "text" in result else [{"name": "result", "kind": "json"}]
        report = {"itemCount": 1, "resolvedTask": task}
        check_output(None, [{"outputs": result}], fields, case, report)
        self.assertTrue(report["referencePassed"])
        return result

    def test_yolos(self):
        detections = self.evaluate("hustvl/yolos-tiny")["result"]
        self.assertTrue(detections)
        self.assertEqual("clock", detections[0]["label"])
        box = detections[0]["box"]
        self.assertTrue(0 <= box["xmin"] < 192 < box["xmax"] <= 384)
        self.assertTrue(0 <= box["ymin"] < 192 < box["ymax"] <= 384)

    def test_distilbert(self):
        result = self.evaluate("distilbert/distilbert-base-cased-distilled-squad")["result"]
        self.assertEqual("Paris", result["answer"])

    def test_flan(self):
        self.assertEqual("Merci.", self.evaluate("google/flan-t5-small")["text"])

    def test_ast(self):
        scores = self.evaluate("MIT/ast-finetuned-audioset-10-10-0.4593")["result"]
        self.assertIn("speech", scores[0]["label"].lower())

    def test_siglip(self):
        scores = self.evaluate("google/siglip-base-patch16-224")["result"]
        self.assertEqual(["red", "blue"], [score["label"] for score in scores])

    def test_bart(self):
        result = self.evaluate("facebook/bart-large-mnli")["result"]
        self.assertEqual(["music", "sports"], result["labels"])
        self.assertAlmostEqual(1, sum(result["scores"]), places=5)


if __name__ == "__main__":
    unittest.main(verbosity=2)
