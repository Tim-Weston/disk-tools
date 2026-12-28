"""Windows installation discovery."""

from __future__ import annotations

import os
from dataclasses import dataclass
from typing import List, Optional

from .registry import load_hive

CONFIG_FILES = ["SAM", "SECURITY", "SOFTWARE", "SYSTEM", "DEFAULT"]

EDITION_PATH = r"Microsoft\Windows NT\CurrentVersion"


def _normalize_root(root: str) -> str:
    """Normalise a drive root: ``D:`` -> ``D:\\``."""
    root = root.strip()
    if len(root) == 2 and root[1] == ":":
        return root + "\\"
    return root


def _pe_roots() -> set:
    """Drive letters belonging to the running PE image, which must be skipped."""
    excluded = set()
    sysroot = os.environ.get("SystemRoot", "")
    if len(sysroot) >= 2 and sysroot[1] == ":":
        excluded.add(sysroot[:2].lower() + "\\")
    return excluded


@dataclass
class Install:
    """A detected Windows installation."""

    root: str                 # e.g. "D:\\" or "/path/to/hives"
    edition: str              # ProductName, e.g. "Windows 11 Pro"
    build: str                # DisplayVersion / CurrentBuild
    unreadable: bool          # SAM could not be opened (not necessarily BitLocker)
    warning: str              # human-readable warning (empty when healthy)
    sam_path: str
    software_path: str

    @classmethod
    def from_root(cls, root: str) -> "Install":
        """Build an Install from a Windows install root (contains
        ``Windows\\System32\\config``)."""
        root = _normalize_root(root)
        config = os.path.join(root, "Windows", "System32", "config")
        sam_path = os.path.join(config, "SAM")
        software_path = os.path.join(config, "SOFTWARE")
        edition, build, unreadable = _read_info(sam_path, software_path)
        return cls(
            root=root,
            edition=edition,
            build=build,
            unreadable=unreadable,
            warning=_warning_for(unreadable),
            sam_path=sam_path,
            software_path=software_path,
        )

    @classmethod
    def from_hives_dir(cls, root: str) -> "Install":
        """Build an Install from a directory that directly contains hive files
        (SAM, SOFTWARE, ...) — used for tests on Linux."""
        root = _normalize_root(root)
        sam_path = os.path.join(root, "SAM")
        software_path = os.path.join(root, "SOFTWARE")
        edition, build, unreadable = _read_info(sam_path, software_path)
        return cls(
            root=root,
            edition=edition,
            build=build,
            unreadable=unreadable,
            warning=_warning_for(unreadable),
            sam_path=sam_path,
            software_path=software_path,
        )


def _warning_for(unreadable: bool) -> str:
    if unreadable:
        return "volume unreadable (BitLocker-locked or access denied)"
    return ""


def _read_info(sam_path: str, software_path: str):
    """Return ``(edition, build, unreadable)`` for an install."""
    unreadable = False
    if not os.path.isfile(sam_path):
        unreadable = True
    else:
        try:
            with open(sam_path, "rb") as fh:
                fh.read(1)
        except OSError:
            unreadable = True

    edition = ""
    build = ""
    if os.path.isfile(software_path) and not unreadable:
        try:
            edition, build = _read_edition(software_path)
        except Exception:
            edition, build = "", ""

    return edition, build, unreadable


def _read_edition(software_path: str):
    """Read ProductName / DisplayVersion / CurrentBuild from SOFTWARE."""
    edition = ""
    build = ""
    # Cheap sanity check: a registry hive always starts with the "regf" magic.
    try:
        with open(software_path, "rb") as fh:
            magic = fh.read(4)
    except OSError:
        return edition, build
    if magic != b"regf":
        return edition, build
    backend = load_hive(software_path, writable=False)
    try:
        vals = {n: d for n, _t, d in backend.list_values(EDITION_PATH)}
        edition = _sz(vals.get("ProductName"))
        build = _sz(vals.get("DisplayVersion")) or _sz(vals.get("CurrentBuild")) or _sz(vals.get("CurrentBuildNumber"))
    finally:
        backend.close()
    return edition, build


def _sz(data: Optional[bytes]) -> str:
    if not data:
        return ""
    return data.decode("utf-16-le", "replace").rstrip("\x00")


def find_installs(roots: Optional[List[str]] = None) -> List[Install]:
    """Scan drive letters (or the given roots) for Windows installs, skipping
    the running PE image's own volume.

    A root qualifies when ``<root>\\Windows\\System32\\config\\SAM`` exists.
    On non-Windows hosts (tests) drive letters won't exist; pass ``roots``
    explicitly to scan directories containing hive files directly.

    Vanilla WinPE has automount off (no drive letters on disk volumes), so when
    the A:-Z: scan finds nothing on Windows we fall back to enumerating volumes
    via ``mountvol`` and probing each ``\\?\\Volume{guid}\\`` directly.
    """
    default_scan = roots is None
    if roots is None:
        roots = ["%s:\\" % c for c in "ABCDEFGHIJKLMNOPQRSTUVWXYZ"]
    excluded = _pe_roots()
    installs: List[Install] = []
    for raw in roots:
        root = _normalize_root(raw)
        if not root:
            continue
        if root.lower() in excluded:
            continue
        config = os.path.join(root, "Windows", "System32", "config")
        sam_path = os.path.join(config, "SAM")
        if os.path.isfile(sam_path):
            installs.append(Install.from_root(root))
            continue
        # A directory containing hive files directly (tests / manual use).
        if os.path.isfile(os.path.join(root, "SAM")):
            installs.append(Install.from_hives_dir(root))

    if not installs and default_scan and os.name == "nt":
        installs = _scan_volumes()
    return installs


def _mountvol_volumes():
    """Parse ``mountvol`` output into ``[(guid_path, [mount_points]), ...]``."""
    import subprocess
    try:
        out = subprocess.run(["mountvol"], capture_output=True).stdout.decode(
            "utf-8", "replace"
        )
    except Exception:
        return []
    volumes = []
    cur = None
    cur_mounts = []
    for line in out.splitlines():
        line = line.strip()
        if not line:
            continue
        if line.lower().startswith(r"\\?\volume{"):
            if cur is not None:
                volumes.append((cur, cur_mounts))
            cur = line.rstrip("\\")
            cur_mounts = []
        elif cur is not None and line != "*** NO MOUNT POINTS ***":
            cur_mounts.append(line)
    if cur is not None:
        volumes.append((cur, cur_mounts))
    return volumes


def _pe_volume_guid():
    """Return the running PE volume's GUID path via ``mountvol X: /L``."""
    import subprocess
    try:
        out = subprocess.run(["mountvol", "X:", "/L"], capture_output=True).stdout.decode(
            "utf-8", "replace"
        ).strip()
    except Exception:
        return None
    for token in out.split():
        if token.lower().startswith(r"\\?\volume{"):
            return token.rstrip("\\")
    return out.rstrip("\\") if out else None


def _scan_volumes() -> List[Install]:
    """Enumerate volumes via mountvol and probe each for a Windows install,
    skipping the running PE volume (matched by its volume GUID)."""
    pe_guid = _pe_volume_guid()
    installs: List[Install] = []
    for guid_path, _mounts in _mountvol_volumes():
        if pe_guid and guid_path.lower() == pe_guid.lower():
            continue
        sam = os.path.join(guid_path, "Windows", "System32", "config", "SAM")
        if os.path.isfile(sam):
            installs.append(Install.from_root(guid_path))
    return installs
