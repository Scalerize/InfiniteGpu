"""Translate test cases to the same signatures, uploads and quotes used by the desktop."""
import hashlib
import io
import math
from pathlib import Path
import re
import struct
import wave
import zlib

from catalog import REPO, SHA, TAG
from gateway import LabError, decode, guid, require

OPTIONS = {"maxNewTokens", "contextTokens", "workerCount", "precision", "partitioning", "resources"}
FIELDS = ("model", "revision", "pipeline", "source", "inputs", "outputs")
SPEECH = Path(__file__).resolve().with_name("examples") / "hello.wav"
SPEECH_SHA256 = "1208ce4525daa415c22d95da09dbf3cdd11366a1ac083c7e3fa585cf3d198962"
TONE_LABELS = ["sine wave", "traffic", "shouting"]
DEFAULTS = {
    "text": "I love this project.", "other": "I love this project.",
    "prompt": "The capital of France is", "question": "What is the capital of France?",
    "context": "Paris is the capital of France.", "labels": ["technology", "music"],
    "word_boxes": [["Total", [25, 30, 150, 70]], ["$12", [160, 30, 210, 70]]],
    "image": {"$file": "image"}, "audio": {"$file": "audio"},
}


def _rgb_png(size, rows):
    def chunk(name, data):
        return struct.pack(">I", len(data)) + name + data + struct.pack(">I", zlib.crc32(name + data))

    header = struct.pack(">IIBBBBB", size, size, 8, 2, 0, 0, 0)
    pixels = b"".join(b"\0" + row for row in rows)
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header)
            + chunk(b"IDAT", zlib.compress(pixels)) + chunk(b"IEND", b""))


def red_png():
    return _rgb_png(192, [b"\xff\0\0" * 192] * 192)


def clock_png():
    """A wall clock at 10:10, centered in a 384 x 384 image."""
    ink = bytes((20, 25, 30))

    def pixel(x, y):
        radius = math.hypot(x, y)
        if radius > 164:
            return bytes((209, 217, 220))
        if radius >= 146 or radius < 10:
            return ink
        if 122 <= radius <= 140 and abs(math.remainder(math.atan2(y, x), math.pi / 6)) < .032:
            return ink
        if (-72 <= x <= 0 and abs(x - 2 * y) < 12) or (0 <= x <= 103 and abs(x + 2 * y) < 8):
            return ink
        if abs(x) < 2 and 0 <= y <= 115:
            return bytes((196, 25, 20))
        return bytes((250, 250, 247))

    axis = range(-192, 192)
    return _rgb_png(384, (b"".join(pixel(x, y) for x in axis) for y in axis))


def pcm16(samples):
    data = io.BytesIO()
    with wave.open(data, "wb") as stream:
        stream.setparams((1, 2, 16000, 0, "NONE", "not compressed"))
        stream.writeframes(samples)
    return data.getvalue()


def silent_wav():
    return pcm16(bytes(32000))


def tone_wav():
    step = 440 * 2 * math.pi / 16000
    return pcm16(struct.pack("<32000h", *(int(12000 * math.sin(n * step)) for n in range(32000))))


def fixture(alias, paths):
    # A manifest can only name a built-in fixture or an explicit command-line alias.
    if alias in paths:
        path = paths[alias]
        require(path.is_file(), "fixture_not_found")
        extension = path.suffix[1:].lower()
        require(re.fullmatch(r"[a-z0-9]{1,16}", extension), "invalid_extension")
        return extension, path
    if alias == "image":
        return "png", red_png()
    if alias == "clock":
        return "png", clock_png()
    if alias == "audio":
        return "wav", silent_wav()
    if alias == "tone":
        return "wav", tone_wav()
    if alias == "speech":
        require(SPEECH.is_file() and SPEECH.stat().st_size == 86060, "invalid_speech_fixture")
        data = SPEECH.read_bytes()
        require(hashlib.sha256(data).hexdigest() == SPEECH_SHA256, "invalid_speech_fixture")
        return "wav", data
    raise LabError("missing_fixture")


def validate(case):
    require(isinstance(case, dict) and sum(k in case for k in ("model", "onnx", "template")) == 1,
            "choose_one_source")
    require("inputs" not in case or "items" not in case, "choose_inputs_or_items")
    require(not case.get("options", {}).keys() - OPTIONS, "unknown_option")
    if "expect" in case:
        tests = case["expect"]
        require(isinstance(tests, list) and len(tests) == len(case.get("items", [None])),
                "one_reference_per_item")
        for test in tests:
            require(isinstance(test, dict) and isinstance(test.get("path"), list) and test["path"]
                    and len(test.keys() & {"equals", "above", "contains", "containsAll"}) == 1, "invalid_reference")
            if "containsAll" in test:
                terms = test["containsAll"]
                require(isinstance(terms, list) and terms and all(isinstance(s, str) and s.strip() for s in terms),
                        "invalid_reference")
    if "template" in case:
        require(not case.get("options"), "template_options_are_fixed")
        return {"source": "template", "template": guid(case["template"])}
    if "onnx" in case:
        require(case.get("signature", {}).get("inputs") and case["signature"].get("outputs"),
                "onnx_signature_required")
        return {"source": "onnx"}
    require(REPO.fullmatch(case["model"]), "invalid_repository")
    require("revision" not in case or SHA.fullmatch(case["revision"]), "invalid_revision")
    require("pipeline" not in case or TAG.fullmatch(case["pipeline"]), "invalid_tag")
    require(case.get("source") in (None, "pipeline"), "invalid_source")
    return {"source": "hub", **{k: case[k] for k in ("model", "revision", "pipeline") if k in case}}


def bind(case, fields, paths, files):
    if "inputs" in case or "items" in case:
        rows = case.get("items", [case.get("inputs")])
    else:
        require("model" in case, "explicit_inputs_required")
        values = {f["name"]: DEFAULTS[f["name"]] for f in fields if f["name"] in DEFAULTS}
        if "word_boxes" in values and "question" in values:
            values["question"] = "What is the total?"
        elif "audio" in values and "labels" in values:
            values.update(audio={"$file": "tone"}, labels=TONE_LABELS)
        elif "image" in values:
            for name in ("question", "prompt"):
                if name in values:
                    values[name] = "What color is the image?"
            if "labels" in values:
                values["labels"] = ["red", "blue"]
        rows = [values]
    require(isinstance(rows, list) and 1 <= len(rows) <= 1024, "invalid_batch")
    fields_by_name = {field["name"]: field for field in fields}
    fixed = {name for name, field in fields_by_name.items() if not field.get("optional")}
    for row in rows:
        require(isinstance(row, dict) and fixed <= row.keys() <= fields_by_name.keys(), "input_mismatch")
        for name, value in row.items():
            field = fields_by_name[name]
            if field["kind"] in ("binary", "image", "audio"):
                require(name != "$model" and isinstance(value, dict) and "$file" in value, "file_required")
                file = fixture(value["$file"], paths)
                require(name not in files or files[name] == file, "use_separate_cases_for_different_files")
                allowed = field.get("format")
                require(not allowed or file[0] in allowed.lower().split(","), "wrong_file_format")
                files[name] = file
            elif "model" in case:
                require(not isinstance(value, dict) or "$file" not in value, "input_mismatch")
    return [dict(row) for row in rows]


def describe(fields):
    """Keep the public schema. Never echo fixed values, examples or run data."""
    allowed = ("name", "kind", "optional", "format", "maxBytes", "dataType", "shape")
    return [{key: field[key] for key in allowed if field.get(key) is not None} for field in fields]


def prepare(api, case, paths, report, inspect_only=False):
    """Return endpoint prefix, quote body, run object (where the budget goes), and outputs."""
    template = "/templates/" + report["template"] if "template" in case else None
    require(template or not api.templates_only, "template_only_key")
    files = {}
    if template:
        signature = api.call(template)
        require(case.get("version", signature["version"]) == signature["version"], "version_changed")
        report["version"] = signature["version"]
    elif "onnx" in case:
        files["$model"] = fixture(case["onnx"], paths)
        require(files["$model"][0] == "onnx", "expected_onnx_file")
        signature = case["signature"]
    else:
        query = {key: case[key] for key in FIELDS[:4] if key in case}
        signature = api.call("/models/inspect", query)
        require(signature.get("model") == case["model"], "model_changed")
        if case.get("pipeline") in ("visual-question-answering", "document-question-answering",
                                    "zero-shot-audio-classification", "automatic-speech-recognition"):
            require(signature.get("pipeline") == case["pipeline"] and signature.get("source") == "pipeline",
                    "adapter_changed")
        require(SHA.fullmatch(signature["revision"]), "revision_missing")
        require(case.get("revision", signature["revision"]) == signature["revision"], "revision_changed")
        report["revision"] = signature["revision"]
        if TAG.fullmatch(signature["pipeline"]):
            report["resolvedTask"] = signature["pipeline"]

    if "onnx" not in case:
        report["inspected"] = True
    rows = [] if inspect_only else bind(case, signature["inputs"], paths, files)
    group, ids = api.upload(files, template, report.get("version"))
    if "onnx" in case:
        signature = api.call("/models/inspect", {"source": "onnx", "model": ids.pop("$model"),
                             "inputs": signature["inputs"], "outputs": signature["outputs"]})
    require(signature["source"] in ("onnx", "pipeline", "language"), "unexpected_source")
    report.update(inspected=True, engine=signature["source"])
    if inspect_only:
        report.update(inputs=describe(signature["inputs"]), outputs=describe(signature["outputs"]))
        for key in ("maxItems", "modelBytes", "distributed"):
            if isinstance(signature.get(key), (int, bool)):
                report[key] = signature[key]
        return
    for row in rows:
        for name in row.keys() & ids.keys():
            row[name] = {"uploadId": ids[name]}
    report["itemCount"] = len(rows)
    run = {"items": rows} if "items" in case else {"inputs": rows[0]}
    if template:
        run["version"] = report["version"]
        return template, run, run, signature["outputs"]
    definition = {key: signature[key] for key in FIELDS if key in signature}
    definition.update(maxItems=len(rows), maxNewTokens=16)
    definition.update(case.get("options", {}))
    body = {"name": "Synthetic inference test", "definition": definition, "run": run}
    if group:
        body["uploadGroup"] = group
    return "", body, run, signature["outputs"]


def check_output(api, items, outputs, case, report):
    require(len(items) == report.get("microbatchCount", report["itemCount"]), "wrong_output_count")
    for item in items:
        for field in outputs:
            name, kind = field["name"], field["kind"]
            value = item["outputs"].get(name)
            require(value is not None, "missing_output")
            if kind == "json" and isinstance(value, dict) and value.get("format") == "json" and "url" in value:
                # The desktop externalizes large JSON outputs to stay inside the SignalR message limit.
                value = decode(api.download(value["url"]))
                require(value is not None, "missing_output")
                item["outputs"][name] = value
            if kind == "text":
                require(isinstance(value, str), "not_text")
                if report.get("resolvedTask") != "automatic-speech-recognition":
                    require(value.strip(), "empty_text")
            if kind == "json" and report.get("resolvedTask") == "image-classification":
                require(isinstance(value, list) and value and value[0]["score"] > 0, "invalid_scores")
            if kind == "json" and report.get("resolvedTask") == "visual-question-answering":
                require(isinstance(value, dict) and isinstance(value.get("answer"), str) and value["answer"].strip(),
                        "invalid_answer")
                if "score" in value:
                    require(0 <= value["score"] <= 1, "invalid_scores")
            if kind == "json" and report.get("resolvedTask") == "zero-shot-audio-classification":
                require(isinstance(value, list) and value and all(0 <= row["score"] <= 1 for row in value)
                        and math.isclose(sum(row["score"] for row in value), 1, abs_tol=1e-5), "invalid_scores")
            if kind in ("image", "audio", "binary"):
                content = api.download(value["url"])
                require(content, "empty_output_file")
                if value["format"] == "wav":
                    with wave.open(io.BytesIO(content), "rb") as wav:
                        require(wav.getnframes() > 1000 and any(wav.readframes(wav.getnframes())),
                                "invalid_audio")
                elif value["format"] == "png":
                    require(content.startswith(b"\x89PNG\r\n\x1a\n"), "invalid_png")
    report["outputChecked"] = True
    if "expect" not in case:
        return
    assertions = case["expect"]
    report["referencePassed"] = False
    if "microbatchCount" in report:
        # A single partitioned input has one reference condition, checked on every terminal output.
        assertions = assertions * report["microbatchCount"]
    require(len(assertions) == len(items), "one_reference_per_item")
    for item, test in zip(items, assertions):
        actual = item["outputs"]
        try:
            for key in test["path"]:
                actual = actual[key]
        except (KeyError, IndexError, TypeError):
            # A detector may legitimately return no objects for a known scene.
            raise LabError("reference_failed") from None
        if "equals" in test:
            passed = actual == test["equals"]
        elif "above" in test:
            passed = actual > test["above"]
        elif "containsAll" in test:
            passed = isinstance(actual, str) and all(term.casefold() in actual.casefold() for term in test["containsAll"])
        else:
            passed = bool(test["contains"]) and test["contains"].casefold() in actual.casefold()
        require(passed, "reference_failed")
    report["referencePassed"] = True
