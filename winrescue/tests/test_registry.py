"""WinRegBackend unit tests using fake winreg/subprocess modules.

These exercise the handle-closing and unload semantics on Linux by injecting
fake ``winreg`` and ``subprocess`` modules and forcing ``os.name == "nt"``.
"""

import sys
import unittest
from unittest import mock

from winrescue.registry import REG_BINARY, REG_DWORD, REG_SZ, RegistryError, WinRegBackend


class FakeWinReg:
    """Tracks open/closed handles and stores values in memory."""

    HKEY_LOCAL_MACHINE = 0
    KEY_READ = 1
    KEY_WRITE = 2
    KEY_ALL_ACCESS = 3

    def __init__(self):
        self._next = 100
        self.open_handles = set()
        self.closed = []
        self.values = {}  # (handle, name) -> (data, type)
        self.set_calls = []  # (name, type, data) as passed to SetValueEx

    def _new(self):
        h = self._next
        self._next += 1
        self.open_handles.add(h)
        return h

    def ConnectRegistry(self, computer, hkey):
        return self._new()

    def OpenKey(self, parent, name, reserved=0, access=0):
        return self._new()

    def CreateKey(self, parent, name):
        return self._new()

    def CloseKey(self, handle):
        if handle in self.open_handles:
            self.open_handles.remove(handle)
            self.closed.append(handle)

    def EnumKey(self, handle, i):
        raise OSError("no more keys")

    def EnumValue(self, handle, i):
        raise OSError("no more values")

    def QueryValueEx(self, handle, name):
        return self.values.get((handle, name), (b"", 3))

    def SetValueEx(self, handle, name, reserved, type, data):
        self.values[(handle, name)] = (data, type)
        self.set_calls.append((name, type, data))

    def DeleteValue(self, handle, name):
        self.values.pop((handle, name), None)

    def DeleteKey(self, parent, name):
        pass


class FakeRunResult:
    def __init__(self, returncode, stderr=b""):
        self.returncode = returncode
        self.stderr = stderr


class FakeSubprocess:
    def __init__(self):
        self.calls = []
        self.unload_returncode = 0

    def run(self, args, capture_output=False):
        self.calls.append(args)
        cmd = args[1] if len(args) > 1 else ""
        if cmd == "load":
            return FakeRunResult(0)
        if cmd == "unload":
            return FakeRunResult(self.unload_returncode,
                                 b"unload error" if self.unload_returncode else b"")
        return FakeRunResult(0)


class WinRegTestCase(unittest.TestCase):
    def make(self, wr=None, sp=None):
        self.wr = wr or FakeWinReg()
        self.sp = sp or FakeSubprocess()
        with mock.patch.dict(sys.modules, {"winreg": self.wr, "subprocess": self.sp}):
            with mock.patch("os.name", "nt"):
                self.backend = WinRegBackend(r"C:\Windows\System32\config\SAM", writable=True)
        return self.backend

    def test_handles_closed_after_operations(self):
        b = self.make()
        base = {b._hklm, b._base}

        b.get_key(r"A\B\C")
        b.list_subkeys(r"A\B")
        b.list_values(r"A\B")
        b.get_value(r"A\B", "V")
        b.get_value_typed(r"A\B", "F")
        b.set_value(r"A\B", "V", b"data", 3)
        b.delete_value(r"A\B", "V")
        b.create_key(r"A\B\C")
        b.delete_key(r"A\B\C")

        # Only the mounted root handles may remain open.
        self.assertEqual(self.wr.open_handles, base)

    def test_list_values_normalizes_to_bytes(self):
        b = self.make()
        # Plant a REG_SZ (str) and REG_DWORD (int) value via the fake.
        # We need the leaf handle; easiest is to use set_value then read back.
        b.set_value(r"Microsoft\Windows NT\CurrentVersion", "ProductName",
                    "Windows\x00".encode("utf-16-le"), REG_SZ)
        b.set_value(r"Microsoft\Windows NT\CurrentVersion", "Build", b"\x01\x00\x00\x00", REG_DWORD)
        vals = b.list_values(r"Microsoft\Windows NT\CurrentVersion")
        for name, typ, data in vals:
            self.assertIsInstance(data, bytes, "value %r should be bytes" % name)

    def test_failed_unload_raises_and_keeps_mounted(self):
        b = self.make()
        self.sp.unload_returncode = 1
        with self.assertRaises(RegistryError):
            b.close()
        # mounted stays True so the caller knows the hive is still loaded.
        self.assertTrue(b.mounted)
        # it retried once after closing handles.
        self.assertEqual(len(self.sp.calls), 3)  # 1 load + 2 unload

    def test_normalize_none(self):
        """winreg returns None for the zero-length Names default value."""
        self.assertEqual(WinRegBackend._normalize(None), b"")

    def test_set_value_reg_sz_passes_str(self):
        """REG_SZ/REG_EXPAND_SZ must be passed to SetValueEx as str, not bytes."""
        b = self.make()
        b.set_value(r"A\B", "V", "hello\x00".encode("utf-16-le"), REG_SZ)
        name, typ, data = self.wr.set_calls[-1]
        self.assertIsInstance(data, str)
        self.assertEqual(data, "hello")

        b.set_value(r"A\B", "V", b"\x01\x02\x03", REG_BINARY)
        name, typ, data = self.wr.set_calls[-1]
        self.assertIsInstance(data, bytes)
        self.assertEqual(data, b"\x01\x02\x03")


if __name__ == "__main__":
    unittest.main()
