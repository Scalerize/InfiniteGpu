import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest.mock import patch

import package_backend


class BackendArchiveTests(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.archive = Path(work.name) / "backend.zip"

    def test_build_sets_unix_permissions_even_on_windows(self):
        def publish(command, **kwargs):
            destination = Path(command[command.index("-o") + 1])
            destination.mkdir()
            for name in package_backend.REQUIRED | {"createdump", "libexample.so", "appsettings.json"}:
                (destination / name).write_bytes(b"fixture")

        with patch.object(package_backend.subprocess, "run", side_effect=publish):
            package_backend.build(self.archive)
        with zipfile.ZipFile(self.archive) as archive:
            for entry in archive.infolist():
                with self.subTest(file=entry.filename):
                    self.assertEqual(entry.create_system, 3)
                    expected = 0o100644 if entry.filename.endswith((".dll", ".json")) else 0o100755
                    self.assertEqual(entry.external_attr >> 16, expected)

    def test_rejects_non_executable_launcher(self):
        with zipfile.ZipFile(self.archive, "w") as archive:
            for name in package_backend.REQUIRED:
                entry = zipfile.ZipInfo(name)
                entry.external_attr = (0o100755 if name.endswith(".so") else 0o100644) << 16
                archive.writestr(entry, b"fixture")
        with self.assertRaisesRegex(ValueError, "permissions for InfiniteGPU[.]Backend,"):
            package_backend.verify(self.archive)

    def test_rejects_nested_publish_directory(self):
        with zipfile.ZipFile(self.archive, "w") as archive:
            for name in package_backend.REQUIRED:
                archive.writestr("publish/" + name, b"fixture")
        with self.assertRaisesRegex(ValueError, "ZIP root"):
            package_backend.verify(self.archive)


if __name__ == "__main__":
    unittest.main()
