"""Backup / restore round-trip tests."""

import json
import os
import shutil
import tempfile
import unittest

from winrescue.backup import MANIFEST_NAME, backup, is_backup_dir, restore
from winrescue.install import Install


class TestBackup(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp(prefix="winrescue-backup-")
        self.addCleanup(shutil.rmtree, self.tmp, ignore_errors=True)

        # Build a fake "install" root with hive files.
        self.root = os.path.join(self.tmp, "install")
        config = os.path.join(self.root, "Windows", "System32", "config")
        os.makedirs(config)
        self.sam = os.path.join(config, "SAM")
        self.software = os.path.join(config, "SOFTWARE")
        self.sam_content = b"SAM-CONTENT-" * 10
        self.sw_content = b"SOFTWARE-CONTENT-" * 10
        with open(self.sam, "wb") as fh:
            fh.write(self.sam_content)
        with open(self.software, "wb") as fh:
            fh.write(self.sw_content)

        self.install = Install.from_root(self.root)
        self.dest = os.path.join(self.tmp, "backups")

    def test_backup_restore_roundtrip(self):
        files = [self.sam, self.software]
        backup_dir = backup(self.install, files, dest=self.dest)

        self.assertTrue(is_backup_dir(backup_dir))
        manifest_path = os.path.join(backup_dir, MANIFEST_NAME)
        self.assertTrue(os.path.isfile(manifest_path))
        with open(manifest_path) as fh:
            manifest = json.load(fh)
        self.assertEqual(len(manifest["files"]), 2)
        # Paths are stored relative to the install root.
        self.assertEqual(manifest["files"][0]["rel"], "Windows/System32/config/SAM")

        # Corrupt the "live" files, then restore.
        with open(self.sam, "wb") as fh:
            fh.write(b"CORRUPTED")
        with open(self.software, "wb") as fh:
            fh.write(b"CORRUPTED")

        restored = restore(backup_dir, self.install)
        self.assertEqual(len(restored), 2)

        with open(self.sam, "rb") as fh:
            self.assertEqual(fh.read(), self.sam_content)
        with open(self.software, "rb") as fh:
            self.assertEqual(fh.read(), self.sw_content)

    def test_backup_same_second_collision(self):
        """Two backups taken back-to-back must not reuse a directory."""
        d1 = backup(self.install, [self.sam], dest=self.dest)
        d2 = backup(self.install, [self.sam], dest=self.dest)
        self.assertNotEqual(d1, d2)
        self.assertTrue(os.path.isdir(d1) and os.path.isdir(d2))

    def test_restore_with_shifted_root(self):
        """Relative paths let a restore work when the install root changes."""
        backup_dir = backup(self.install, [self.sam, self.software], dest=self.dest)

        # Simulate a shifted drive letter: a new install root with the same layout.
        new_root = os.path.join(self.tmp, "shifted")
        config = os.path.join(new_root, "Windows", "System32", "config")
        os.makedirs(config)
        new_install = Install.from_root(new_root + os.sep)

        restored = restore(backup_dir, new_install)
        self.assertEqual(len(restored), 2)
        with open(os.path.join(config, "SAM"), "rb") as fh:
            self.assertEqual(fh.read(), self.sam_content)
        with open(os.path.join(config, "SOFTWARE"), "rb") as fh:
            self.assertEqual(fh.read(), self.sw_content)

    def test_restore_takes_pre_restore_backup(self):
        backup_dir = backup(self.install, [self.sam], dest=self.dest)
        # Corrupt the live SAM, then restore; a pre-restore backup should exist
        # under the default backup root (<install root>\WinRescueBackups).
        with open(self.sam, "wb") as fh:
            fh.write(b"CORRUPTED")
        restore(backup_dir, self.install)
        pre_root = os.path.join(self.root, "WinRescueBackups")
        names = os.listdir(pre_root)
        self.assertTrue(any(n.startswith("WinRescuePreRestore-") for n in names))


if __name__ == "__main__":
    unittest.main()
