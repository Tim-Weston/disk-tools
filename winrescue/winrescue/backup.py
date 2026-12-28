"""Timestamped backup and restore of registry hive files.

Safety properties:

* backup directory names are unique (microsecond timestamp + counter) and are
  created with ``exist_ok=False`` so an existing backup is never reused.
* ``manifest.json`` stores file paths *relative to the install root* so a
  restore works even when WinPE drive letters shift.
* restore takes a pre-restore backup of the current hives, stages the copies
  before replacing, and verifies sizes/hashes afterwards.
"""

from __future__ import annotations

import hashlib
import json
import os
import shutil
import tempfile
from datetime import datetime
from typing import Iterable, List, Optional

from .install import CONFIG_FILES, Install

MANIFEST_NAME = "manifest.json"


def _now_ts() -> str:
    return datetime.now().strftime("%Y%m%d-%H%M%S-%f")


def _writable(path: str) -> bool:
    """Test writability by actually creating (and removing) a probe file."""
    probe = os.path.join(path, ".winrescue_write_probe")
    try:
        with open(probe, "w", encoding="utf-8") as fh:
            fh.write("")
        os.remove(probe)
        return True
    except OSError:
        return False


def _unique_dir(dest: str, prefix: str) -> str:
    """Create a unique directory under ``dest`` (never reuse an existing one)."""
    base = datetime.now().strftime("%Y%m%d-%H%M%S-%f")
    for i in range(10000):
        name = "%s-%s" % (prefix, base) + (("-%d" % i) if i else "")
        path = os.path.join(dest, name)
        try:
            os.makedirs(path, exist_ok=False)
            return path
        except FileExistsError:
            continue
    raise OSError("could not create a unique directory under %r" % dest)


def _sha256(path: str) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def default_backup_root(install: Install) -> str:
    """Backup location: ``<install root>\\WinRescueBackups``, or
    ``X:\\WinRescueBackups`` when the install root is not writable."""
    base = os.path.join(install.root, "WinRescueBackups")
    if _writable(install.root):
        return base
    return r"X:\WinRescueBackups"


def default_files(install: Install, ntuser_files: Optional[Iterable[str]] = None) -> List[str]:
    """The standard set: SAM/SECURITY/SOFTWARE/SYSTEM/DEFAULT plus NTUSER.DAT."""
    files: List[str] = []
    config = os.path.dirname(install.sam_path)
    for name in CONFIG_FILES:
        files.append(os.path.join(config, name))
    for f in ntuser_files or []:
        files.append(f)
    # Drop any that don't exist (e.g. a hives dir may lack SECURITY).
    return [f for f in files if os.path.isfile(f)]


def backup(install: Install, files: Iterable[str], dest: Optional[str] = None) -> str:
    """Copy the given hive files into ``<dest>\\WinRescueBackup-<timestamp>\\``
    and write a ``manifest.json`` (relative paths).  Returns the backup dir."""
    if dest is None:
        dest = default_backup_root(install)
    os.makedirs(dest, exist_ok=True)
    backup_dir = _unique_dir(dest, "WinRescueBackup")
    ts = _now_ts()

    manifest = {
        "timestamp": ts,
        "install_root": install.root,
        "files": [],
    }
    for src in files:
        name = os.path.basename(src)
        rel = os.path.relpath(src, install.root)
        shutil.copy2(src, os.path.join(backup_dir, name))
        manifest["files"].append({"name": name, "rel": rel})

    with open(os.path.join(backup_dir, MANIFEST_NAME), "w", encoding="utf-8") as fh:
        json.dump(manifest, fh, indent=2)

    return backup_dir


def _read_manifest(backup_dir: str) -> dict:
    manifest_path = os.path.join(backup_dir, MANIFEST_NAME)
    if not os.path.isfile(manifest_path):
        raise FileNotFoundError("no %s in %r" % (MANIFEST_NAME, backup_dir))
    with open(manifest_path, "r", encoding="utf-8") as fh:
        return json.load(fh)


def restore(backup_dir: str, install: Install) -> List[str]:
    """Restore hive files from a backup directory into the current install.

    Relative paths in the manifest are resolved against ``install.root`` (so a
    shifted drive letter still works).  Takes a pre-restore backup, stages the
    copies, replaces the targets, and verifies sizes/hashes.  Hives must be
    unloaded before calling.  Returns the restored target paths.
    """
    manifest = _read_manifest(backup_dir)

    targets: List[tuple] = []
    for entry in manifest.get("files", []):
        name = entry["name"]
        rel = entry.get("rel")
        if rel is not None:
            dst = os.path.join(install.root, rel)
        else:
            # Old-format manifest stored an absolute source path.
            dst = entry.get("source") or os.path.join(backup_dir, name)
        targets.append((name, dst))

    # 1. pre-restore backup of the current hives (best effort but important).
    pre_dir = None
    try:
        dest = default_backup_root(install)
        os.makedirs(dest, exist_ok=True)
        pre_dir = _unique_dir(dest, "WinRescuePreRestore")
    except OSError:
        pre_dir = None
    if pre_dir is not None:
        for name, dst in targets:
            if os.path.isfile(dst):
                shutil.copy2(dst, os.path.join(pre_dir, name))

    # 2. stage all copies, then replace.
    with tempfile.TemporaryDirectory(prefix="winrescue-restore-") as staging:
        staged = []
        for name, dst in targets:
            src = os.path.join(backup_dir, name)
            if not os.path.isfile(src):
                raise FileNotFoundError("backup file missing: %r" % src)
            tmp = os.path.join(staging, name)
            shutil.copy2(src, tmp)
            staged.append((tmp, dst))
        # All source files verified present -> now commit the replacement.
        for tmp, dst in staged:
            os.makedirs(os.path.dirname(dst), exist_ok=True)
            shutil.copy2(tmp, dst)

    # 3. verify sizes/hashes.
    for name, dst in targets:
        src = os.path.join(backup_dir, name)
        if os.path.getsize(src) != os.path.getsize(dst):
            raise IOError("restore size mismatch for %r" % name)
        if _sha256(src) != _sha256(dst):
            raise IOError("restore hash mismatch for %r" % name)

    return [dst for _, dst in targets]


def is_backup_dir(path: str) -> bool:
    """Return True if ``path`` looks like a WinRescue backup directory."""
    return os.path.isdir(path) and os.path.isfile(os.path.join(path, MANIFEST_NAME))


def list_backups(backup_root: str) -> List[str]:
    """Return backup directory paths (newest first)."""
    if not os.path.isdir(backup_root):
        return []
    out = []
    for name in os.listdir(backup_root):
        full = os.path.join(backup_root, name)
        if is_backup_dir(full):
            out.append(full)
    out.sort(reverse=True)
    return out
