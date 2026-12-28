"""Registry backend abstraction.

Two interchangeable backends expose the same tiny interface so the whole
engine can be unit-tested on Linux against copies of real hives while the
same code runs on Windows PE against live offline hives.

Path convention: paths are backslash-separated and relative to the hive root.
For the SAM hive the root has a ``SAM`` child, so a user key is
``SAM\\Domains\\Account\\Users\\000003E9``.  For the SOFTWARE hive the root
maps directly to ``HKLM\\SOFTWARE``, so ``Microsoft\\Windows NT\\CurrentVersion``.

Registry type constants mirror both ``hivex.hive_types`` and ``winreg``.

Lifecycle contract (important for safety):

* ``commit()`` persists pending writes.  For the hivex backend this writes the
  in-memory hive to disk; for the winreg backend it is a no-op (edits are
  write-through to the loaded hive and flushed by ``reg.exe unload``).
* ``close()`` releases resources *without* committing.  Callers that intend to
  keep their changes must call ``commit()`` explicitly first; if an exception
  is in flight, ``close()`` discards the hivex edits and the caller restores
  the pre-action backup file(s) for the winreg backend.
"""

from __future__ import annotations

import contextlib
import os
import random
import string
from typing import Any, Optional, Tuple

# Registry value type constants (identical values in hivex and winreg).
REG_NONE = 0
REG_SZ = 1
REG_EXPAND_SZ = 2
REG_BINARY = 3
REG_DWORD = 4
REG_DWORD_BIG_ENDIAN = 5
REG_LINK = 6
REG_MULTI_SZ = 7
REG_QWORD = 11


class RegistryError(RuntimeError):
    """Raised when a registry operation fails."""


class RegistryBackend:
    """Abstract base class. Subclasses implement the actual I/O."""

    writable: bool = True

    # -- navigation ---------------------------------------------------------
    def get_key(self, path: str) -> bool:
        """Return True if the key exists."""
        raise NotImplementedError

    def create_key(self, path: str) -> None:
        """Create the key (and any missing parents)."""
        raise NotImplementedError

    def delete_key(self, path: str) -> None:
        """Delete a key (and its subkeys where supported)."""
        raise NotImplementedError

    def list_subkeys(self, path: str) -> list:
        """Return child key names."""
        raise NotImplementedError

    def list_values(self, path: str) -> list:
        """Return ``(name, type, data)`` tuples (data is always bytes)."""
        raise NotImplementedError

    # -- values -------------------------------------------------------------
    def get_value(self, path: str, name: str) -> Optional[bytes]:
        """Return raw value data (bytes), or None if the key/value is absent."""
        raise NotImplementedError

    def get_value_typed(self, path: str, name: str) -> Optional[Tuple[int, bytes]]:
        """Return ``(type, data)``, or None if absent. Exposes the type field,
        which the SAM hive abuses to store a user RID (see sam.py)."""
        raise NotImplementedError

    def set_value(self, path: str, name: str, data: bytes, type: int = REG_BINARY) -> None:
        """Create or replace a value."""
        raise NotImplementedError

    def delete_value(self, path: str, name: str) -> None:
        """Delete a value. Where the backend cannot truly delete a value it
        empties it (hivex has no value-delete API)."""
        raise NotImplementedError

    # -- lifecycle ----------------------------------------------------------
    def commit(self) -> None:
        """Persist pending writes to disk."""
        raise NotImplementedError

    def close(self) -> None:
        """Release resources *without* committing (see module docstring)."""
        raise NotImplementedError

    def __enter__(self) -> "RegistryBackend":
        return self

    def __exit__(self, exc_type, exc, tb) -> bool:
        self.close()
        return False


# ---------------------------------------------------------------------------
# hivex backend (Linux / dev / tests only)
# ---------------------------------------------------------------------------
class HivexBackend(RegistryBackend):
    """Backend using the ``hivex`` library (Linux only)."""

    def __init__(self, path: str, writable: bool = True):
        try:
            import hivex
        except ImportError as exc:  # pragma: no cover - only on misconfigured hosts
            raise RegistryError("hivex library not available: %s" % exc) from exc
        self.path = path
        self.writable = writable
        self._hivex = hivex
        self.h = hivex.Hivex(path, write=writable)
        self._dirty = False

    # -- helpers ------------------------------------------------------------
    def _root(self):
        return self.h.root()

    def _resolve(self, path: str):
        node = self._root()
        if not path:
            return node
        for seg in path.split("\\"):
            if not seg:
                continue
            node = self.h.node_get_child(node, seg)
            if node is None:
                return None
        return node

    def _ensure(self, path: str):
        node = self._root()
        for seg in path.split("\\"):
            if not seg:
                continue
            child = self.h.node_get_child(node, seg)
            if child is None:
                child = self.h.node_add_child(node, seg)
                self._dirty = True
            node = child
        return node

    # -- navigation ---------------------------------------------------------
    def get_key(self, path: str) -> bool:
        return self._resolve(path) is not None

    def create_key(self, path: str) -> None:
        self._ensure(path)

    def delete_key(self, path: str) -> None:
        parent_path, _, child_name = path.rpartition("\\")
        parent = self._resolve(parent_path) if parent_path else self._root()
        if parent is None:
            return
        child = self.h.node_get_child(parent, child_name)
        if child is not None:
            self.h.node_delete_child(child)
            self._dirty = True

    def list_subkeys(self, path: str) -> list:
        node = self._resolve(path)
        if node is None:
            return []
        return [self.h.node_name(k) for k in self.h.node_children(node)]

    def list_values(self, path: str) -> list:
        node = self._resolve(path)
        if node is None:
            return []
        out = []
        for v in self.h.node_values(node):
            key = self.h.value_key(v)
            typ, data = self.h.value_value(v)
            out.append((key, typ, data))
        return out

    # -- values -------------------------------------------------------------
    def get_value(self, path: str, name: str) -> Optional[bytes]:
        node = self._resolve(path)
        if node is None:
            return None
        v = self.h.node_get_value(node, name)
        if v is None:
            return None
        return self.h.value_value(v)[1]

    def get_value_typed(self, path: str, name: str) -> Optional[Tuple[int, bytes]]:
        node = self._resolve(path)
        if node is None:
            return None
        v = self.h.node_get_value(node, name)
        if v is None:
            return None
        return self.h.value_value(v)

    def set_value(self, path: str, name: str, data: bytes, type: int = REG_BINARY) -> None:
        node = self._ensure(path)
        self.h.node_set_value(node, {"key": name, "t": type, "value": bytes(data)})
        self._dirty = True

    def delete_value(self, path: str, name: str) -> None:
        # hivex has no value-delete API; empty the value instead.
        node = self._resolve(path)
        if node is None:
            return
        v = self.h.node_get_value(node, name)
        if v is not None:
            typ, _ = self.h.value_value(v)
            self.h.node_set_value(node, {"key": name, "t": typ, "value": b""})
            self._dirty = True

    # -- lifecycle ----------------------------------------------------------
    def commit(self) -> None:
        if self._dirty:
            self.h.commit(None)
            self._dirty = False

    def close(self) -> None:
        # Discard any uncommitted edits (this is the rollback path).
        if self.h is None:
            return
        self.h = None
        self._dirty = False


# ---------------------------------------------------------------------------
# Windows backend (WinPE / Windows host)
# ---------------------------------------------------------------------------
class WinRegBackend(RegistryBackend):
    """Backend that mounts a hive file with ``reg.exe load`` then edits it via
    ``winreg``. Runs as SYSTEM in WinPE where SAM ACLs grant write access."""

    _winreg: Any = None  # set in __init__ (imported lazily)
    _subprocess: Any = None  # set in __init__ (imported lazily)

    def __init__(self, path: str, writable: bool = True):
        if os.name != "nt":  # pragma: no cover
            raise RegistryError("WinRegBackend requires Windows")
        import winreg  # noqa: F401  (imported lazily so the module imports on Linux)
        import subprocess  # noqa: F401

        self._winreg = winreg
        self._subprocess = subprocess
        self.path = path
        self.writable = writable
        self.mount_name = "WR_" + "".join(
            random.choices(string.ascii_uppercase + string.digits, k=8)
        )
        self.mounted = False
        self._hklm = None
        self._base = None
        self._mount()

    # -- lifecycle ----------------------------------------------------------
    def _mount(self) -> None:
        key = "HKLM\\" + self.mount_name
        r = self._subprocess.run(["reg", "load", key, self.path], capture_output=True)
        if r.returncode != 0:
            raise RegistryError(
                "reg load failed: %s"
                % (r.stderr.decode("utf-8", "replace").strip() or "unknown error")
            )
        try:
            self._hklm = self._winreg.ConnectRegistry(None, self._winreg.HKEY_LOCAL_MACHINE)
            access = self._winreg.KEY_READ
            if self.writable:
                access |= self._winreg.KEY_WRITE
            self._base = self._winreg.OpenKey(self._hklm, self.mount_name, 0, access)
        except Exception:
            # Undo the load we just performed and re-raise.
            try:
                self._subprocess.run(["reg", "unload", key], capture_output=True)
            except Exception:
                pass
            raise
        self.mounted = True

    def _close_handles(self) -> None:
        for handle in (self._base, self._hklm):
            if handle is not None:
                try:
                    self._winreg.CloseKey(handle)
                except Exception:
                    pass
        self._base = None
        self._hklm = None

    def unload(self) -> None:
        if not self.mounted:
            return
        self._close_handles()
        for _ in range(2):  # retry once after closing everything
            r = self._subprocess.run(
                ["reg", "unload", "HKLM\\" + self.mount_name], capture_output=True
            )
            if r.returncode == 0:
                self.mounted = False
                return
        raise RegistryError(
            "reg unload failed: %s"
            % (r.stderr.decode("utf-8", "replace").strip() or "unknown error")
        )

    # -- key walking --------------------------------------------------------
    @contextlib.contextmanager
    def _key(self, path: str):
        """Open the leaf key for ``path``, closing it and every intermediate
        handle opened along the way (never ``self._base``)."""
        key = self._base
        opened = []
        try:
            for seg in path.split("\\"):
                if not seg:
                    continue
                key = self._winreg.OpenKey(key, seg)
                opened.append(key)
            yield key
        finally:
            for k in reversed(opened):
                try:
                    self._winreg.CloseKey(k)
                except Exception:
                    pass

    @contextlib.contextmanager
    def _ensure(self, path: str):
        """Create/open every segment of ``path``, yielding the leaf key and
        closing all intermediate handles on exit."""
        key = self._base
        opened = []
        try:
            for seg in path.split("\\"):
                if not seg:
                    continue
                key = self._winreg.CreateKey(key, seg)
                opened.append(key)
            yield key
        finally:
            for k in reversed(opened):
                try:
                    self._winreg.CloseKey(k)
                except Exception:
                    pass

    @staticmethod
    def _normalize(data) -> bytes:
        """Normalise a winreg value to bytes (M5)."""
        if data is None:
            return b""
        if isinstance(data, bytes):
            return data
        if isinstance(data, int):
            return data.to_bytes(4, "little")
        if isinstance(data, str):
            return data.encode("utf-16-le")
        return bytes(data)

    # -- navigation ---------------------------------------------------------
    def get_key(self, path: str) -> bool:
        try:
            with self._key(path):
                pass
            return True
        except OSError:
            return False

    def create_key(self, path: str) -> None:
        with self._ensure(path):
            pass

    def delete_key(self, path: str) -> None:
        parent_path, _, child_name = path.rpartition("\\")
        if parent_path:
            with self._key(parent_path) as parent:
                self._delete_key_recursive(parent, child_name)
        else:
            self._delete_key_recursive(self._base, child_name)

    def _delete_key_recursive(self, parent, name: str) -> None:
        key = self._winreg.OpenKey(parent, name, 0, self._winreg.KEY_ALL_ACCESS)
        try:
            while True:
                try:
                    sub = self._winreg.EnumKey(key, 0)
                except OSError:
                    break
                self._delete_key_recursive(key, sub)
        finally:
            self._winreg.CloseKey(key)
        self._winreg.DeleteKey(parent, name)

    def list_subkeys(self, path: str) -> list:
        try:
            with self._key(path) as key:
                out = []
                i = 0
                while True:
                    try:
                        out.append(self._winreg.EnumKey(key, i))
                        i += 1
                    except OSError:
                        break
                return out
        except OSError:
            return []

    def list_values(self, path: str) -> list:
        try:
            with self._key(path) as key:
                out = []
                i = 0
                while True:
                    try:
                        name, data, typ = self._winreg.EnumValue(key, i)
                        out.append((name, typ, self._normalize(data)))
                        i += 1
                    except OSError:
                        break
                return out
        except OSError:
            return []

    # -- values -------------------------------------------------------------
    def get_value(self, path: str, name: str) -> Optional[bytes]:
        try:
            with self._key(path) as key:
                data, _ = self._winreg.QueryValueEx(key, name)
                return self._normalize(data)
        except OSError:
            return None

    def get_value_typed(self, path: str, name: str) -> Optional[Tuple[int, bytes]]:
        try:
            with self._key(path) as key:
                data, typ = self._winreg.QueryValueEx(key, name)
                return (typ, self._normalize(data))
        except OSError:
            return None

    def set_value(self, path: str, name: str, data: bytes, type: int = REG_BINARY) -> None:
        with self._ensure(path) as key:
            value = bytes(data)
            if type in (REG_SZ, REG_EXPAND_SZ):
                # winreg requires str for REG_SZ / REG_EXPAND_SZ (bytes gives
                # "Could not convert the data to the specified type")
                value = value.decode("utf-16-le", "replace").rstrip("\x00")
            self._winreg.SetValueEx(key, name, 0, type, value)

    def delete_value(self, path: str, name: str) -> None:
        try:
            with self._key(path) as key:
                self._winreg.DeleteValue(key, name)
        except OSError:
            pass

    # -- lifecycle ----------------------------------------------------------
    def commit(self) -> None:
        # winreg writes through immediately; reg.exe unload flushes.
        pass

    def close(self) -> None:
        self.unload()


# ---------------------------------------------------------------------------
# Factory
# ---------------------------------------------------------------------------
def load_hive(path: str, backend: str = "auto", writable: bool = True) -> RegistryBackend:
    """Open a hive file with the requested backend.

    ``backend='auto'`` selects ``winreg`` on Windows and ``hivex`` elsewhere.
    """
    if backend == "auto":
        backend = "winreg" if os.name == "nt" else "hivex"
    backend = backend.lower()
    if backend in ("hivex", "hive"):
        return HivexBackend(path, writable=writable)
    if backend in ("winreg", "win", "reg"):
        return WinRegBackend(path, writable=writable)
    raise ValueError("unknown backend: %r" % backend)
