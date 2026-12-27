import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

import package_capture


def denied(code):
    error = PermissionError("locked")
    error.winerror = code
    return error


class CapturePublicationTests(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.folder = Path(work.name)
        self.target = self.folder / "Capture"

    @unittest.skipUnless(sys.platform == "win32", "Windows directory sharing semantics")
    def test_open_child_file_delays_the_atomic_directory_rename(self):
        image = self.folder / "staging"
        image.mkdir()
        proof = image / "runtime.index"
        proof.write_bytes(b"index")
        with proof.open("rb") as reader:
            with self.assertRaises(PermissionError):
                image.rename(self.target)
            with patch.object(package_capture.time, "sleep", side_effect=lambda _: reader.close()) as pause:
                package_capture.publish_image(image, self.target)
                pause.assert_called_once()
        self.assertFalse(image.exists())
        self.assertEqual((self.target / "runtime.index").read_bytes(), b"index")

    @patch.object(package_capture.time, "sleep")
    def test_retry_temporary_windows_locks(self, pause):
        for code in (5, 32, 33):
            with self.subTest(code=code):
                pause.reset_mock()
                staged = Mock()
                staged.rename.side_effect = [denied(code), None]
                package_capture.publish_image(staged, self.target)
                self.assertEqual(staged.rename.call_count, 2)
                pause.assert_called_once()

    @patch.object(package_capture.time, "sleep")
    def test_stop_if_another_image_was_published(self, pause):
        staged = Mock()
        staged.rename.side_effect = denied(5)
        self.target.mkdir()
        with self.assertRaises(PermissionError):
            package_capture.publish_image(staged, self.target)
        staged.rename.assert_called_once_with(self.target)
        pause.assert_not_called()

    @patch.object(package_capture.time, "sleep")
    def test_unrelated_errors_are_propagated_without_delay(self, pause):
        for error in (denied(1314), FileNotFoundError(), FileExistsError(), OSError()):
            staged = Mock()
            staged.rename.side_effect = error
            with self.assertRaises(type(error)):
                package_capture.publish_image(staged, self.target)
            staged.rename.assert_called_once_with(self.target)
        pause.assert_not_called()

    @patch.object(package_capture.time, "sleep")
    def test_permanent_denial_is_propagated_after_a_bounded_wait(self, pause):
        staged = Mock()
        staged.rename.side_effect = denied(5)
        with self.assertRaises(PermissionError):
            package_capture.publish_image(staged, self.target)
        self.assertGreater(pause.call_count, 0)
        self.assertLess(sum(c.args[0] for c in pause.call_args_list), 6)
        self.assertEqual(staged.rename.call_count, pause.call_count + 1)


if __name__ == "__main__":
    unittest.main()
