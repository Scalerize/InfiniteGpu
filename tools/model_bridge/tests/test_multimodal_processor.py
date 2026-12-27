"""End-to-end external ONNX and installed processor checks without public data."""

import json
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

from engine.diagnostics import Diagnostic
from fixtures import save
from multimodal_fixtures import CASES, TEXT, batch4, check, make
from processor_fixtures import capture


def check_negative(root: Path):
    original = json.loads((root / "request.json").read_bytes())
    options = original["source"]["processor"]
    source = original["source"]
    for folder, changed, code, phase in (
        ("too-short", {"processor": options | {"maxLength": 1}}, "context_exceeded", "processor"),
        ("wrong-ports", {}, "invalid_signature", "signature"),
    ):
        request = original | {"source": source | changed}
        if phase == "signature":
            request["source"] = {k: v for k, v in source.items() if k != "processor"}
            request["inputs"] = [{"name": "unknown_private_key", "dtype": "int64", "shape": [1, 4]}]
        save(root / "request.json", request)
        try:
            capture(root, folder)
        except Diagnostic as error:
            report = error.report()
            assert error.code == code and error.data["stage"] == phase, report
            if phase == "signature":
                assert "input_ids" in error.data["required"] + error.data["optional"]
            assert "unknown_private_key" not in json.dumps(report) and TEXT not in json.dumps(report)
        else:
            raise AssertionError(f"Unexpected success in {folder}")
        finally:
            save(root / "request.json", original)
    config = root / "processor" / "processor_config.json"
    initial = config.read_bytes() if config.exists() else None
    data = json.loads(initial) if initial else {}
    save(config, data | {"processor_class": "NotInstalled"})
    try:
        capture(root, "bad-composition")
    except Diagnostic as error:
        assert error.code == "unsupported_processor" and error.data["stage"] == "processor"
        assert "NotInstalled" not in json.dumps(error.report())
    else:
        raise AssertionError("A mismatched processor must be refused")
    finally:
        if initial:
            config.write_bytes(initial)
        else:
            config.unlink()


class MultimodalProcessorTests(unittest.TestCase):
    def test_text_paired_with_each_medium(self):
        for case in CASES:
            with self.subTest(case=case), tempfile.TemporaryDirectory() as working:
                root = Path(working).resolve() / case
                program = make(root, case)
                check_negative(root)
                self.assertLess(check(root, program), 2e-5)
                self.assertLess(batch4(root), 2e-5)


if __name__ == "__main__":
    unittest.main()
