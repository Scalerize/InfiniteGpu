"""All HTTP traffic goes to an ephemeral loopback server. No real credentials or tasks."""
import io
import json
import os
import tempfile
import threading
import unittest
from contextlib import ExitStack, redirect_stderr, redirect_stdout
from decimal import Decimal
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from unittest.mock import patch
from uuid import uuid4

import catalog
import lab
from cases import check_output, fixture, red_png, silent_wav, tone_wav
from gateway import LabError
from runner import Batch, Budget, cancel, monitor

TASK, TEMPLATE, GROUP = (str(uuid4()) for _ in range(3))
SECRET = "dummy-synthetic-key-never-log"
PROMPT = "private input not for report"
SHA = "a" * 40
HUB = {"model": "owner/model", "pipeline": "text-generation", "inputs": {"prompt": PROMPT},
       "expect": [{"path": ["text"], "contains": "Paris"}]}
TEXT = [{"name": "text", "kind": "text"}]


def slot(base, row):
    file = str(uuid4())
    return dict(row, uploadId=file, uploadUrl=base + "/storage/" + file + "?sig=signed_secret",
                method="PUT", maxBytes=1 << 20, headers={"x-ms-blob-type": "BlockBlob"})


class LocalHandler(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def send(self, value, status=200):
        self.send_response(status)
        self.end_headers()
        if isinstance(value, bytes):
            self.wfile.write(value)
        else:
            self.wfile.write(json.dumps(value).encode())

    def handle_request(self):
        state = self.server
        raw = self.rfile.read(int(self.headers.get("Content-Length", 0)))
        if self.path.startswith("/storage"):
            state.blobs.append((self.headers.get("Authorization"), self.headers.get("x-ms-blob-type"), raw))
            return self.send(state.audio if self.command == "GET" else b"")
        if self.headers.get("Authorization") != "Bearer " + SECRET:
            return self.send({"error": SECRET}, 401)
        body = json.loads(raw) if raw else None
        path = self.path.removeprefix("/v1")
        state.requests.append((path, body, self.headers.get("Idempotency-Key")))
        if path == "/key":
            return self.send({"synthetic": state.synthetic, "templatesOnly": state.templates})
        if path == "/redirect":
            self.send_response(302)
            self.send_header("Location", state.origin + "/storage/leak")
            self.end_headers()
            return
        if path == "/busy":
            if state.retry:
                state.retry = False
                self.send_response(429)
                self.send_header("Retry-After", "3")
                self.end_headers()
                return
            return self.send({"ready": True})
        if path == "/uploads":
            return self.send({"uploadGroup": GROUP, "files": [slot(state.origin, f) for f in body["files"]]})
        if path == "/models/inspect":
            if body.get("source") == "onnx":
                return self.send(body)
            if body.get("pipeline") in state.adapters:
                inputs, outputs = state.adapters[body["pipeline"]]
                return self.send(dict(body, source="pipeline", inputs=inputs, outputs=outputs))
            return self.send(dict(body, revision=SHA, source="language", outputs=TEXT,
                                  inputs=[{"name": "prompt", "kind": "text", "example": PROMPT}]))
        if path == "/templates/" + TEMPLATE:
            return self.send({"id": TEMPLATE, "source": "pipeline", "version": 4,
                              "inputs": [{"name": "image", "kind": "image", "format": "png"}],
                              "outputs": TEXT})
        if path.endswith("/inputs"):
            return self.send(slot(state.origin, body))
        if path.endswith("/quotes"):
            return self.send({"quoteId": "private_quote", "maximumUsd": "0.025", "currency": "USD",
                              "profile": "decoder", "unit": "token", "units": 40, "outputUnits": 16,
                              "transfersBilled": False})
        if path.endswith("/runs"):
            if state.retry:
                state.retry = False
                return self.send({"error": SECRET}, 503)
            if state.adapters:
                state.output = state.answers[body["definition"]["model"]]
            return self.send({"taskId": state.admitted_id, "maximumUsd": "0.025", "synthetic": True}, 202)
        if path.endswith("/cancel"):
            state.status = "Failed"
            return self.send({"taskId": TASK, "status": state.status, "terminal": True})
        if path.endswith("/topology"):
            if state.adapters:
                return self.send({"taskId": TASK, "synthetic": True, "nodes": [{"pc": "PC 01", "status": "Completed"}]})
            return self.send({"taskId": TASK, "synthetic": True, "nodes": [
                {"pc": "PC 01", "status": "Completed"}, {"pc": "PC 02", "status": "Completed"},
                {"pc": "PC 03", "status": "Completed", "replacedBy": "next"}]})
        if path.startswith("/runs/" + TASK):
            completed = state.status == "Completed"
            terminal = state.status in ("Completed", "Failed")
            offset = 1 if "?offset=1" in path else 0
            return self.send({"taskId": TASK, "status": state.status, "terminal": terminal,
                              "synthetic": state.synthetic_task, "chargedUsd": "0.01" if terminal else None,
                              "items": [{"index": offset, "outputs": state.output}] if completed else [],
                              "next": 1 if state.paged and not offset else None})
        self.send({"error": SECRET + PROMPT}, 422)

    do_GET = do_POST = do_PUT = handle_request


class LabTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.server = ThreadingHTTPServer(("127.0.0.1", 0), LocalHandler)
        cls.server.origin = f"http://127.0.0.1:{cls.server.server_port}"
        thread = threading.Thread(target=cls.server.serve_forever, daemon=True)
        thread.start()

    @classmethod
    def tearDownClass(cls):
        cls.server.shutdown()
        cls.server.server_close()

    def setUp(self):
        stack = ExitStack()
        self.addCleanup(stack.close)
        self.temp = Path(stack.enter_context(tempfile.TemporaryDirectory()))
        stack.enter_context(patch.dict(os.environ, {"INFINITEGPU_SYNTHETIC_KEY": SECRET}))
        stack.enter_context(patch("gateway.API", self.server.origin + "/v1"))
        stack.enter_context(patch("gateway.BLOB", self.server.origin))
        self.server.requests, self.server.blobs = [], []
        self.server.adapters, self.server.answers = {}, {}
        self.server.audio = b""
        self.server.synthetic = self.server.synthetic_task = True
        self.server.templates = self.server.retry = self.server.paged = False
        self.server.status = "Completed"
        self.server.admitted_id = TASK
        self.server.output = {"text": "Paris"}
        self.report = self.temp / "report.jsonl"

    def run_lab(self, *args, cases=None, code=0):
        manifest = self.temp / "cases.json"
        manifest.write_text(json.dumps({"cases": cases or [HUB]}), encoding="utf-8")
        output = io.StringIO()
        with redirect_stdout(output), redirect_stderr(output):
            result = lab.main(["run", str(manifest), "--report", str(self.report), *args])
        self.assertEqual(code, result, output.getvalue())
        for secret in (SECRET, PROMPT, "private_quote", "signed_secret", "Paris"):
            self.assertNotIn(secret, output.getvalue())
        return [json.loads(line) for line in self.report.read_text().splitlines()] if self.report.exists() else []

    def test_default_plan_does_not_touch_api_or_credentials(self):
        with patch("lab.client", side_effect=AssertionError):
            plan = self.run_lab()
            self.assertEqual("plan", plan[0]["mode"])
            self.assertFalse(self.server.requests)

    def test_execute_needs_explicit_budget_before_network(self):
        self.run_lab("--execute", code=2)
        self.assertFalse(self.server.requests)

    def test_six_small_candidates_through_mock_api(self):
        image = {"name": "image", "kind": "image", "format": "png,jpg"}
        labels = {"name": "labels", "kind": "json"}
        result = [{"name": "result", "kind": "json"}]
        self.server.adapters = {
            "zero-shot-classification": ([*TEXT, labels], result),
            "question-answering": ([{"name": name, "kind": "text"} for name in ("question", "context")], result),
            "zero-shot-image-classification": ([image, labels], result),
            "object-detection": ([image], result),
            "text2text-generation": (TEXT, TEXT),
            "audio-classification": ([{"name": "audio", "kind": "audio", "format": "wav"}], result),
        }
        self.server.answers = {
            "facebook/bart-large-mnli": {"result": {"labels": ["music", "sports"], "scores": [.99, .01]}},
            "distilbert/distilbert-base-cased-distilled-squad": {"result": {"answer": "Paris"}},
            "google/siglip-base-patch16-224": {"result": [{"label": "red", "score": .92}]},
            "hustvl/yolos-tiny": {"result": [{"label": "clock", "score": .98}]},
            "google/flan-t5-small": {"text": "Merci."},
            "MIT/ast-finetuned-audioset-10-10-0.4593": {"result": [{"label": "Speech", "score": .85}]},
        }
        manifest = json.loads((lab.ROOT / "examples/candidates.json").read_text(encoding="utf-8"))
        cases = [case for case in manifest["cases"] if case["model"] != "Qwen/Qwen4-35B-A3B"]
        rows = self.run_lab("--execute", "--workers", "1", "--budget-usd", "0.15", cases=cases)
        self.assertEqual(6, rows[-1]["referencesPassedOnPc"])
        runs = [body for path, body, _ in self.server.requests if path == "/runs"]
        self.assertEqual(6, len(runs))
        for case, body in zip(cases, runs):
            for key in ("model", "revision", "pipeline"):
                self.assertEqual(case[key], body["definition"][key])
            self.assertEqual(case["inputs"].get("labels"), body["run"]["inputs"].get("labels"))
            self.assertEqual(16, body["definition"]["maxNewTokens"])
        expected = [fixture(alias, {})[1] for alias in ("image", "clock", "speech")]
        self.assertEqual([(None, "BlockBlob", data) for data in expected], self.server.blobs)

    def test_adapter_manifest_full_synthetic_round_trip(self):
        image = {"name": "image", "kind": "image", "format": "png,jpg"}
        audio = {"name": "audio", "kind": "audio", "format": "wav"}
        question = {"name": "question", "kind": "text"}
        result = [{"name": "result", "kind": "json"}]
        self.server.adapters = {
            "visual-question-answering": ([image, question], result),
            "document-question-answering": ([dict(image, optional=True), question,
                                               {"name": "word_boxes", "kind": "json"}], result),
            "zero-shot-audio-classification": ([audio, {"name": "labels", "kind": "json"}], result),
            "automatic-speech-recognition": ([audio], TEXT),
        }
        self.server.answers = {
            "Salesforce/blip-vqa-base": {"result": {"answer": "red"}},
            "SergioAnaut/vilt-finetuned-fashion-vqa-1000": {"result": {"answer": "Red", "score": .87}},
            "impira/layoutlm-document-qa": {"result": {"answer": "12345", "start": 2, "end": 2}},
            "laion/clap-htsat-fused": {"result": [{"label": "sine wave", "score": .85},
                                                 {"label": "traffic", "score": .1},
                                                 {"label": "shouting", "score": .05}]},
            "FastFlowLM/Parakeet-TDT-0.6B-v2-NPU2": {"text": "Hello, welcome to the test."},
        }
        cases = json.loads((lab.ROOT / "examples/adapters.json").read_text())["cases"]
        rows = self.run_lab("--execute", "--workers", "1", "--budget-usd", "0.125",
                            "--per-run-usd", "0.025", cases=cases)
        summary = rows[-1]
        for field in ("quoted", "completed", "singlePc", "referencesPassedOnPc"):
            self.assertEqual(5, summary[field])
        self.assertEqual("0.125", summary["reservedUsd"])
        self.assertEqual("0.05", summary["chargedUsd"])
        runs = [body for path, body, _ in self.server.requests if path == "/runs"]
        self.assertEqual(5, len(runs))
        for case, body in zip(cases, runs):
            self.assertEqual(case["revision"], body["definition"]["revision"])
            self.assertEqual(case["pipeline"], body["definition"]["pipeline"])
            self.assertEqual(.025, body["run"]["max_cost_usd"])
        self.assertEqual("What color? " * 60, runs[1]["run"]["inputs"]["question"])
        self.assertNotIn("uploadGroup", runs[2])
        self.assertNotIn("image", runs[2]["run"]["inputs"])
        self.assertEqual(["12345", [240, 30, 320, 105]], runs[2]["run"]["inputs"]["word_boxes"][2])
        self.assertEqual(["sine wave", "traffic", "shouting"], runs[3]["run"]["inputs"]["labels"])
        expected = [red_png(), red_png(), tone_wav(), fixture("speech", {})[1]]
        self.assertEqual([(None, "BlockBlob", data) for data in expected], self.server.blobs)
        for private in ("12345", "Hello, welcome", "What color?", "sine wave"):
            self.assertNotIn(private, self.report.read_text())

    def test_legacy_signatures_do_not_upload_or_charge(self):
        image = {"name": "image", "kind": "image", "format": "png"}
        self.server.adapters = {
            "document-question-answering": ([image, {"name": "question", "kind": "text"}], TEXT),
            "zero-shot-audio-classification": (TEXT, TEXT),
        }
        cases = json.loads((lab.ROOT / "examples/adapters.json").read_text())["cases"]
        selected = [case for case in cases if case["pipeline"] in self.server.adapters]
        rows = self.run_lab("--execute", "--budget-usd", "0.1", cases=selected, code=1)
        self.assertEqual(2, rows[-1]["errors"]["input_mismatch"])
        self.assertEqual(["/key", "/models/inspect", "/models/inspect"], [p for p, *_ in self.server.requests])
        self.assertFalse(self.server.blobs)

    def test_inspection_prints_only_public_fields(self):
        rows = self.run_lab("--inspect")
        self.assertEqual([{"name": "prompt", "kind": "text"}], rows[1]["inputs"])
        self.assertEqual(TEXT, rows[1]["outputs"])
        self.assertEqual(["/key", "/models/inspect"], [r[0] for r in self.server.requests])

    def test_only_boolean_synthetic_true_accepted(self):
        for synthetic in (False, None, "true", 1):
            self.server.synthetic = synthetic
            self.run_lab("--execute", "--budget-usd", "1", code=2)
        self.assertEqual(["/key"] * 4, [r[0] for r in self.server.requests])

    def test_quote_only_and_no_untrusted_redirects(self):
        rows = self.run_lab("--quote")
        self.assertEqual("0.025", rows[-1]["totalQuotedUsd"])
        self.assertEqual("decoder", rows[-2]["priceProfile"])
        self.assertEqual(16, rows[-2]["outputUnits"])
        self.assertEqual(["/key", "/models/inspect", "/quotes"], [r[0] for r in self.server.requests])
        api = lab.client()
        with self.assertRaisesRegex(LabError, "http_302"):
            api.call("/redirect")
        with self.assertRaisesRegex(LabError, "unexpected_storage_origin"):
            api.download("https://example.invalid/signed")
        self.assertFalse(self.server.blobs)

    def test_hub_retry_same_body_idempotency_key_and_paginated_results(self):
        self.server.paged = self.server.retry = True
        case = dict(HUB, items=[HUB["inputs"]] * 2, expect=HUB["expect"] * 2)
        del case["inputs"]
        with patch("gateway.time.sleep"):
            rows = self.run_lab("--execute", "--budget-usd", "0.025", cases=[case])
        runs = [r for r in self.server.requests if r[0] == "/runs"]
        self.assertEqual(2, len(runs))
        self.assertEqual(runs[0], runs[1])
        self.assertTrue(runs[0][2])
        body = runs[0][1]
        self.assertEqual(SHA, body["definition"]["revision"])
        self.assertEqual("language", body["definition"]["source"])
        self.assertEqual(2, body["definition"]["maxItems"])
        self.assertEqual("private_quote", body["run"]["quoteId"])
        self.assertEqual(0.025, body["run"]["max_cost_usd"])
        self.assertEqual(2, rows[-2]["completedPcs"])
        self.assertEqual(1, rows[-1]["referencesPassedOnPc"])

    def test_api_respects_retry_after(self):
        self.server.retry = True
        with patch("gateway.time.sleep") as sleep:
            self.assertTrue(lab.client().call("/busy")["ready"])
        sleep.assert_called_once_with(3)

    def test_atomic_cumulative_ceiling_and_per_run_ceiling(self):
        rows = self.run_lab("--execute", "--workers", "4", "--budget-usd", "0.075", cases=[HUB] * 11, code=1)
        self.assertEqual({"budget_exceeded": 8}, rows[-1]["errors"])
        self.assertEqual(3, len([r for r in self.server.requests if r[0] == "/runs"]))
        self.assertEqual("0.075", rows[-1]["reservedUsd"])
        self.assertEqual("0.03", rows[-1]["chargedUsd"])
        with self.assertRaisesRegex(LabError, "budget_exceeded"):
            Budget("1", "0.024").reserve(Decimal("0.025"))

    def test_onnx_files_same_group_and_no_bearer_on_storage(self):
        model, input_file = self.temp / "model.onnx", self.temp / "tensor.bin"
        model.write_bytes(b"synthetic ONNX fixture")
        input_file.write_bytes(b"\x01\x02")
        case = {"onnx": "identity", "inputs": {"x": {"$file": "tensor"}}, "signature": {
            "inputs": [{"name": "x", "kind": "binary", "format": "bin"}], "outputs": TEXT}}
        self.run_lab("--execute", "--budget-usd", "1", "--file", "identity=" + str(model),
                     "--file", "tensor=" + str(input_file), cases=[case])
        self.assertEqual([(None, "BlockBlob", model.read_bytes()), (None, "BlockBlob", b"\x01\x02")],
                         self.server.blobs)
        uploads = self.server.requests[1][1]["files"]
        self.assertTrue(uploads[0]["model"])
        self.assertEqual("x", uploads[1]["field"])
        inspect = self.server.requests[2][1]
        run = self.server.requests[4][1]
        self.assertEqual(GROUP, run["uploadGroup"])
        self.assertEqual(inspect["model"], run["definition"]["model"])
        self.assertNotEqual(run["run"]["inputs"]["x"]["uploadId"], inspect["model"])

    def test_template_uses_published_version_and_upload_endpoint(self):
        self.server.templates = True
        case = {"template": TEMPLATE, "version": 4, "inputs": {"image": {"$file": "image"}}}
        rows = self.run_lab("--execute", "--budget-usd", "1", cases=[case])
        self.assertEqual(0, rows[-1]["referencesPassedOnPc"])
        self.assertEqual([(None, "BlockBlob", red_png())], self.server.blobs)
        prefix = "/templates/" + TEMPLATE
        for index, suffix in enumerate(("/inputs", "/quotes", "/runs"), 2):
            route, body, _ = self.server.requests[index]
            self.assertEqual(prefix + suffix, route)
            self.assertEqual(4, body["version"])
        self.assertIn("quoteId", body)
        self.assertIn("uploadId", body["inputs"]["image"])

    def test_template_key_rejects_direct_access(self):
        self.server.templates = True
        self.run_lab("--execute", "--budget-usd", "1", code=2)
        self.assertEqual(1, len(self.server.requests))

    def test_template_change_aborts_before_upload(self):
        case = {"template": TEMPLATE, "version": 1, "inputs": {"image": {"$file": "image"}}}
        rows = self.run_lab("--execute", "--budget-usd", "1", cases=[case], code=1)
        self.assertEqual("version_changed", rows[-2]["error"])
        self.assertFalse(self.server.blobs)

    def test_partitioned_tensor_validates_each_terminal_and_retains_one_billable_input(self):
        class Service:
            terminals = [{"stage": 2, "status": "Completed", "itemCount": 2, "itemIndex": i} for i in (0, 1)]
            def call(self, path):
                base = {"taskId": TASK, "synthetic": True, "status": "Completed", "terminal": True}
                if path.endswith("/topology"):
                    return dict(base, nodes=self.terminals + [
                        {"status": "Completed", "stage": 1}, {"status": "Failed", "stage": 2, "replacedBy": "next"}])
                i = int("?offset=1" in path)
                return dict(base, items=[{"index": i, "outputs": {"text": "valid"}}], next=1 if not i else None)

        api = Service()
        report = {"engine": "onnx", "itemCount": 1, "taskId": TASK}
        rows = monitor(api, report, threading.Event(), 10, lambda *_: None)
        self.assertEqual((1, 2), (report["itemCount"], report["microbatchCount"]))
        case = {"expect": [{"path": ["text"], "equals": "valid"}]}
        check_output(api, rows, TEXT, case, report)
        self.assertTrue(report["referencePassed"])
        rows[1]["outputs"]["text"] = "bad"
        with self.assertRaisesRegex(LabError, "reference_failed"):
            check_output(api, rows, TEXT, case, report)
        with self.assertRaisesRegex(LabError, "wrong_output_count"):
            check_output(api, rows[:1], TEXT, case, report)
        api.terminals[1]["itemIndex"] = 0
        with self.assertRaisesRegex(LabError, "invalid_microbatches"):
            monitor(api, report, threading.Event(), 10, lambda *_: None)

    def test_external_json_is_checked_without_sending_the_key_to_storage(self):
        outputs = [{"name": "vector", "kind": "json"}]
        report = {"itemCount": 1}
        case = {"expect": [{"path": ["vector", 1], "above": 0.1}]}
        url = self.server.origin + "/storage/wav"
        self.server.audio = b'[0.2,0.6]'
        check_output(lab.client(), [{"outputs": {"vector": {"url": url, "format": "json"}}}], outputs, case, report)
        self.assertTrue(report["referencePassed"])
        self.assertFalse(any(row[0] for row in self.server.blobs))

    def test_binary_output_checked_without_leaking_bearer(self):
        items = [{"outputs": {"audio": {"url": self.server.origin + "/storage/wav", "format": "wav"}}}]
        outputs = [{"name": "audio", "kind": "audio"}]
        self.server.audio = silent_wav()
        report = {"itemCount": 1}
        with self.assertRaisesRegex(LabError, "invalid_audio"):
            check_output(lab.client(), items, outputs, {}, report)
        self.server.audio = self.server.audio[:-2] + b"\x7f\x7f"
        check_output(lab.client(), items, outputs, {}, report)
        self.assertTrue(report["outputChecked"])
        self.assertFalse(any(row[0] for row in self.server.blobs))

    def test_direct_onnx_missing_file_not_read_from_manifest(self):
        case = {"onnx": str(Path(__file__)), "signature": {"inputs": TEXT, "outputs": TEXT}}
        rows = self.run_lab("--inspect", cases=[case], code=1)
        self.assertEqual("missing_fixture", rows[-2]["error"])
        self.assertFalse(self.server.blobs)

    def test_timeout_triggers_cancel_and_keeps_budget_reservation(self):
        self.server.status = "Pending"
        batch = Batch("execute", lab.client(), {}, lambda *_: None, Budget("0.025"), timeout=0)
        row = batch.process((1, HUB))
        self.assertEqual("timeout", row["error"])
        self.assertTrue(row["cancelChecked"])
        self.assertEqual("Failed", row["status"])
        self.assertEqual("budget_exceeded", batch.process((2, HUB))["error"])

    def test_bad_admission_response_stops_next_submissions(self):
        self.server.admitted_id = "unreadable"
        rows = self.run_lab("--execute", "--budget-usd", "1", cases=[HUB, HUB], code=1)
        self.assertEqual(1, rows[-1]["unknownCharges"])
        self.assertEqual("0.025", rows[-1]["reservedUsd"])
        self.assertEqual(1, sum(p == "/runs" for p, *_ in self.server.requests))

    def test_no_cancellation_of_nonsynthetic_task(self):
        self.server.status = "Pending"
        self.server.synthetic_task = False
        with self.assertRaisesRegex(LabError, "not_synthetic"):
            cancel(lab.client(), TASK)
        self.assertFalse(any(path.endswith("/cancel") for path, *_ in self.server.requests))

    def test_completed_but_wrong_reference_stays_in_denominator(self):
        self.server.output = {"text": "London"}
        rows = self.run_lab("--execute", "--budget-usd", "1", code=1)
        self.assertEqual(1, rows[-1]["completed"])
        self.assertNotIn("wilson95Lower", rows[-1])
        self.assertEqual(0, lab.summary([rows[-2]], sampled=True)["wilson95Lower"])
        self.assertEqual(0, rows[-1]["referencesPassedOnPc"])

    def test_wilson_uses_full_selected_cohort_only_when_sampled(self):
        rows = [{"model": f"owner/{i}"} for i in range(1000)]
        for row in rows[:550]:
            row.update(status="Completed", completedPcs=1, outputChecked=True, referencePassed=True)
        stats = lab.summary(rows, sampled=True)
        self.assertEqual(550, stats["singlePc"])
        self.assertAlmostEqual(0.519, stats["wilson95Lower"], places=3)
        self.assertNotIn("wilson95Lower", lab.summary(rows))

    def test_discovery_keeps_hard_architectures_and_exclusions(self):
        repos = [dict(id="owner/" + str(i), sha=SHA, pipeline_tag="text-generation", private=False,
                      gated=False, architecture="unrecognized") for i in range(20)]
        repos.extend([dict(repos[0], gated=True), repos[1], dict(repos[0], private=True)])
        with patch("catalog.pages", return_value=repos):
            first = catalog.discover([], 100, 8, "sample", 43)
            second = catalog.discover([], 100, 8, "sample", 43)
            top = catalog.discover([], 100, 1, "top", 43)
        self.assertEqual(first["cases"], second["cases"])
        self.assertEqual(20, first["cohorts"]["all"]["eligible"])
        self.assertEqual(2, first["cohorts"]["all"]["restrictedOrUnknown"])
        self.assertEqual("owner/0", top["cases"][0]["model"])


if __name__ == "__main__":
    unittest.main()
