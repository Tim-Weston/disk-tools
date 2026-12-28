"""SAM model and mutator tests against copies of the real Win11 hives."""

import os
import shutil
import struct
import tempfile
import unittest

from winrescue.registry import REG_BINARY, REG_DWORD, REG_SZ, load_hive
from winrescue.sam import (
    ACB_AUTO_LOCKED,
    ACB_DISABLED,
    ACB_NORMAL,
    ACB_PW_NO_EXPIRY,
    ACCOUNT_F_NEXT_RID,
    ACCOUNT_PATH,
    ADMIN_ALIAS_KEY,
    ALIASES_PATH,
    F_ACB,
    F_CREATION,
    F_FAILEDCNT,
    F_LOCKOUT_TIME,
    F_RID,
    HASH_HEADER,
    NAMES_PATH,
    PROVIDER_MSA,
    PROVIDER_PASSWORD,
    SW_CACHE_WOW,
    SW_LOGONUI,
    SW_WINLOGON,
    USERS_PATH,
    V_DATA,
    V_LMPW_OFS,
    V_LMPW_LEN,
    V_NTPW_OFS,
    V_NTPW_LEN,
    V_USERNAME_LEN,
    V_USERNAME_OFS,
    Context,
    convert_msa,
    create_user,
    find_user,
    list_users,
    make_user_sid,
    nt_hash,
    promote,
    read_domain_sid,
    set_enabled,
    set_password,
    sid_to_string,
    unlock,
)

HIVES = os.environ.get("WINRESCUE_TEST_HIVES", os.path.join(os.path.dirname(os.path.abspath(__file__)), "hives"))
if not os.path.isfile(os.path.join(HIVES, "SAM")):
    raise unittest.SkipTest("no sample registry files in " + HIVES + " (see the read me)")


def _copy(name, tmp):
    dst = os.path.join(tmp, name)
    shutil.copy2(os.path.join(HIVES, name), dst)
    return dst


def _hash_loc(v, ofs_field, len_field):
    """Independent copy of the hash-location rule (header + 8)."""
    ofs = struct.unpack("<I", v[ofs_field:ofs_field + 4])[0]
    base = V_DATA + ofs
    assert v[base:base + 8] == HASH_HEADER
    return base + 8


class SamTestCase(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp(prefix="winrescue-test-")
        self.addCleanup(shutil.rmtree, self.tmp, ignore_errors=True)
        self.sam_path = _copy("SAM", self.tmp)
        self.software_path = _copy("SOFTWARE", self.tmp)
        self.ntuser_path = _copy("NTUSER_User.DAT", self.tmp)

    def load(self, path, writable=True):
        return load_hive(path, backend="hivex", writable=writable)


class TestListUsers(SamTestCase):
    def test_list_users(self):
        sam = self.load(self.sam_path, writable=False)
        software = self.load(self.software_path, writable=False)
        try:
            users = list_users(sam, software)
        finally:
            sam.close()
            software.close()

        by_name = {u.name: u for u in users}
        expected = {"Administrator": 500, "User": 1001, "Guest": 501,
                    "DefaultAccount": 503, "WDAGUtilityAccount": 504}
        for name, rid in expected.items():
            self.assertIn(name, by_name, "missing user %s" % name)
            self.assertEqual(by_name[name].rid, rid)

        self.assertTrue(by_name["User"].is_admin)
        for u in users:
            self.assertFalse(u.msa_linked, "unexpected MSA link on %s" % u.name)
        self.assertTrue(by_name["User"].sid.endswith("-1001"))

    def test_names_format(self):
        """The Names default value stores the RID in the type field, data empty."""
        sam = self.load(self.sam_path, writable=False)
        self.addCleanup(sam.close)
        for name, rid in (("Administrator", 500), ("User", 1001), ("Guest", 501)):
            typ, data = sam.get_value_typed(NAMES_PATH + "\\" + name, "")
            self.assertEqual(typ, rid, "Names\\%s type should be the RID" % name)
            self.assertEqual(data, b"", "Names\\%s data should be empty" % name)

    def test_list_users_detects_msa_with_software(self):
        """Covers the 0002 path: MSA linkage is visible only when list_users is
        called with the SOFTWARE hive (which actions.convert_account now does)."""
        sam = self.load(self.sam_path, writable=True)
        software = self.load(self.software_path, writable=True)
        self.addCleanup(sam.close)
        self.addCleanup(software.close)
        sid = sid_to_string(make_user_sid(read_domain_sid(sam), 1001))
        # Plant a populated IdentityStore\Cache\<SID> (the MSA marker).
        software.set_value(
            r"Microsoft\IdentityStore\Cache" + "\\" + sid,
            "IdentityType", "MSA\x00".encode("utf-16-le"), REG_SZ,
        )
        users = list_users(sam, software)
        u = next(x for x in users if x.rid == 1001)
        self.assertTrue(u.msa_linked)


class TestMutators(SamTestCase):
    def test_set_password(self):
        sam = self.load(self.sam_path, writable=True)
        self.addCleanup(sam.close)
        rid = 1001
        set_password(sam, rid, "Password123!")

        v = sam.get_value(USERS_PATH + "\\000003E9", "V")
        f = sam.get_value(USERS_PATH + "\\000003E9", "F")

        # Absolute offsets on the real hive (RID 1001): NT block at 0x1E8,
        # 8-byte header at 0x1E8:0x1F0, 16-byte hash at 0x1F0:0x200.
        self.assertEqual(v[0x1E8:0x1F0], HASH_HEADER)
        self.assertEqual(v[0x1F0:0x200], nt_hash("Password123!"))

        nt_abs = _hash_loc(v, V_NTPW_OFS, V_NTPW_LEN)
        lm_abs = _hash_loc(v, V_LMPW_OFS, V_LMPW_LEN)
        self.assertEqual(v[nt_abs:nt_abs + 16], nt_hash("Password123!"))
        self.assertEqual(v[lm_abs:lm_abs + 16], b"\x00" * 16)

        acb = struct.unpack("<H", f[F_ACB:F_ACB + 2])[0]
        self.assertTrue(acb & ACB_PW_NO_EXPIRY)
        self.assertFalse(acb & ACB_AUTO_LOCKED)
        self.assertEqual(struct.unpack("<H", f[F_FAILEDCNT:F_FAILEDCNT + 2])[0], 0)
        self.assertEqual(f[F_LOCKOUT_TIME:F_LOCKOUT_TIME + 8], b"\xff" * 8)

    def test_set_blank_password(self):
        sam = self.load(self.sam_path, writable=True)
        self.addCleanup(sam.close)
        set_password(sam, 1001, None)
        v = sam.get_value(USERS_PATH + "\\000003E9", "V")
        self.assertEqual(v[0x1F0:0x200], b"\x00" * 16)

    def test_set_password_bounds_error(self):
        """A corrupted hash header must raise, not silently extend."""
        sam = self.load(self.sam_path, writable=True)
        self.addCleanup(sam.close)
        key = USERS_PATH + "\\000003E9"
        v = bytearray(sam.get_value(key, "V"))
        v[0x1E8:0x1F0] = b"\x00" * 8  # corrupt the NT hash header
        sam.set_value(key, "V", bytes(v), REG_BINARY)
        with self.assertRaises(ValueError):
            set_password(sam, 1001, "Password123!")

    def test_unlock(self):
        sam = self.load(self.sam_path, writable=True)
        self.addCleanup(sam.close)
        key = USERS_PATH + "\\000003E9"
        f = bytearray(sam.get_value(key, "F"))
        acb = struct.unpack("<H", f[F_ACB:F_ACB + 2])[0]
        f[F_ACB:F_ACB + 2] = struct.pack("<H", acb | ACB_AUTO_LOCKED)
        f[F_FAILEDCNT:F_FAILEDCNT + 2] = struct.pack("<H", 5)
        f[F_LOCKOUT_TIME:F_LOCKOUT_TIME + 8] = b"\x01" * 8
        sam.set_value(key, "F", bytes(f), REG_BINARY)

        unlock(sam, 1001)
        f2 = sam.get_value(key, "F")
        acb2 = struct.unpack("<H", f2[F_ACB:F_ACB + 2])[0]
        self.assertFalse(acb2 & ACB_AUTO_LOCKED)
        self.assertEqual(struct.unpack("<H", f2[F_FAILEDCNT:F_FAILEDCNT + 2])[0], 0)
        self.assertEqual(f2[F_LOCKOUT_TIME:F_LOCKOUT_TIME + 8], b"\xff" * 8)

    def test_set_enabled(self):
        sam = self.load(self.sam_path, writable=True)
        self.addCleanup(sam.close)
        set_enabled(sam, 1001, False)
        f = sam.get_value(USERS_PATH + "\\000003E9", "F")
        self.assertTrue(struct.unpack("<H", f[F_ACB:F_ACB + 2])[0] & ACB_DISABLED)
        set_enabled(sam, 1001, True)
        f = sam.get_value(USERS_PATH + "\\000003E9", "F")
        self.assertFalse(struct.unpack("<H", f[F_ACB:F_ACB + 2])[0] & ACB_DISABLED)


class TestPromote(SamTestCase):
    def _alias(self, sam):
        c = sam.get_value(ALIASES_PATH + "\\" + ADMIN_ALIAS_KEY, "C")
        sids_ofs = struct.unpack("<I", c[0x28:0x2C])[0]
        sids_len = struct.unpack("<I", c[0x2C:0x30])[0]
        count = struct.unpack("<I", c[0x30:0x34])[0]
        arr = c[0x34 + sids_ofs:0x34 + sids_ofs + sids_len]
        members = []
        pos = 0
        while pos + 8 <= len(arr):
            cnt = arr[pos + 1]
            ln = 8 + 4 * cnt
            members.append(sid_to_string(arr[pos:pos + ln]))
            pos += ln
        return c, members, sids_len, count

    def test_promote_adds_sid(self):
        sam = self.load(self.sam_path, writable=True)
        self.addCleanup(sam.close)
        domain_sid = read_domain_sid(sam)
        guest_sid = sid_to_string(make_user_sid(domain_sid, 501))

        _, members, sids_len, count = self._alias(sam)
        self.assertEqual(count, 2)
        self.assertEqual(sids_len, 56)
        self.assertNotIn(guest_sid, members)

        promote(sam, 501)

        _, members2, sids_len2, count2 = self._alias(sam)
        self.assertEqual(count2, 3)
        self.assertEqual(sids_len2, 56 + 28)
        self.assertIn(guest_sid, members2)

    def test_promote_is_idempotent(self):
        sam = self.load(self.sam_path, writable=True)
        self.addCleanup(sam.close)
        promote(sam, 1001)
        _, members, sids_len, count = self._alias(sam)
        self.assertEqual(count, 2)
        self.assertEqual(sids_len, 56)


class TestCreateUser(SamTestCase):
    def test_create_user(self):
        sam = self.load(self.sam_path, writable=True)
        self.addCleanup(sam.close)

        before = struct.unpack("<I", sam.get_value(ACCOUNT_PATH, "F")[ACCOUNT_F_NEXT_RID:ACCOUNT_F_NEXT_RID + 4])[0]
        self.assertEqual(before, 1002)

        new_rid = create_user(sam, "newadmin", "Password123!", is_admin=True)

        self.assertEqual(new_rid, 1002)
        after = struct.unpack("<I", sam.get_value(ACCOUNT_PATH, "F")[ACCOUNT_F_NEXT_RID:ACCOUNT_F_NEXT_RID + 4])[0]
        self.assertEqual(after, 1003)

        typ, data = sam.get_value_typed(NAMES_PATH + "\\newadmin", "")
        self.assertEqual(typ, 1002)
        self.assertEqual(data, b"")

        key = USERS_PATH + "\\%08X" % new_rid
        f = sam.get_value(key, "F")
        v = sam.get_value(key, "V")
        self.assertEqual(struct.unpack("<I", f[F_RID:F_RID + 4])[0], 1002)
        # creation FILETIME is set (non-zero).
        self.assertNotEqual(f[F_CREATION:F_CREATION + 8], b"\x00" * 8)
        uo = struct.unpack("<I", v[V_USERNAME_OFS:V_USERNAME_OFS + 4])[0]
        ul = struct.unpack("<I", v[V_USERNAME_LEN:V_USERNAME_LEN + 4])[0]
        self.assertEqual(v[V_DATA + uo:V_DATA + uo + ul].decode("utf-16-le"), "newadmin")
        nt_abs = _hash_loc(v, V_NTPW_OFS, V_NTPW_LEN)
        self.assertEqual(v[nt_abs:nt_abs + 16], nt_hash("Password123!"))

        domain_sid = read_domain_sid(sam)
        new_sid = sid_to_string(make_user_sid(domain_sid, new_rid))
        c = sam.get_value(ALIASES_PATH + "\\" + ADMIN_ALIAS_KEY, "C")
        sids_ofs = struct.unpack("<I", c[0x28:0x2C])[0]
        sids_len = struct.unpack("<I", c[0x2C:0x30])[0]
        arr = c[0x34 + sids_ofs:0x34 + sids_ofs + sids_len]
        members = []
        pos = 0
        while pos + 8 <= len(arr):
            cnt = arr[pos + 1]
            ln = 8 + 4 * cnt
            members.append(sid_to_string(arr[pos:pos + ln]))
            pos += ln
        self.assertIn(new_sid, members)

        sam.commit()
        sam2 = self.load(self.sam_path, writable=False)
        try:
            u = find_user(sam2, "newadmin")
            self.assertIsNotNone(u)
            self.assertEqual(u.rid, 1002)
            self.assertTrue(u.is_admin)
        finally:
            sam2.close()

    def test_create_user_invalid_name_leaves_hive_unchanged(self):
        sam = self.load(self.sam_path, writable=True)
        self.addCleanup(sam.close)
        before_rid = struct.unpack(
            "<I", sam.get_value(ACCOUNT_PATH, "F")[ACCOUNT_F_NEXT_RID:ACCOUNT_F_NEXT_RID + 4]
        )[0]
        for bad in ("bad:name", "bad\\name", "trailing.", "trailing ", "a" * 21, "x\ty"):
            with self.assertRaises(ValueError):
                create_user(sam, bad, "Password123!", is_admin=True)
            # next-RID unchanged, no Names entry created.
            after_rid = struct.unpack(
                "<I", sam.get_value(ACCOUNT_PATH, "F")[ACCOUNT_F_NEXT_RID:ACCOUNT_F_NEXT_RID + 4]
            )[0]
            self.assertEqual(after_rid, before_rid)
            self.assertFalse(sam.get_key(NAMES_PATH + "\\" + bad))

    def test_create_user_long_name(self):
        """A name longer than the template's forces the V append path."""
        sam = self.load(self.sam_path, writable=True)
        self.addCleanup(sam.close)
        long_name = "LongUsername123456"  # > 13 chars ("Administrator")
        new_rid = create_user(sam, long_name, "Password123!", is_admin=False)
        key = USERS_PATH + "\\%08X" % new_rid
        v = sam.get_value(key, "V")
        uo = struct.unpack("<I", v[V_USERNAME_OFS:V_USERNAME_OFS + 4])[0]
        ul = struct.unpack("<I", v[V_USERNAME_LEN:V_USERNAME_LEN + 4])[0]
        self.assertEqual(v[V_DATA + uo:V_DATA + uo + ul].decode("utf-16-le"), long_name)


class TestConvertMsa(SamTestCase):
    def _sid_1001(self, sam):
        return sid_to_string(make_user_sid(read_domain_sid(sam), 1001))

    def test_convert_msa(self):
        sam = self.load(self.sam_path, writable=True)
        software = self.load(self.software_path, writable=True)
        ntuser = self.load(self.ntuser_path, writable=True)
        self.addCleanup(sam.close)
        self.addCleanup(software.close)
        self.addCleanup(ntuser.close)

        sid = self._sid_1001(sam)

        # Plant MSA markers (64-bit + WOW6432Node) and extra NTUSER keys.
        cache_key = r"Microsoft\IdentityStore\Cache" + "\\" + sid
        cache_wow = SW_CACHE_WOW + "\\" + sid
        software.set_value(cache_key, "IdentityType", "MSA\x00".encode("utf-16-le"), REG_SZ)
        software.set_value(cache_wow, "IdentityType", "MSA\x00".encode("utf-16-le"), REG_SZ)
        ntuser.create_key(r"Software\Microsoft\IdentityCRL")
        ntuser.set_value(r"Software\Microsoft\IdentityCRL", "MigrationDone", b"\x01\x00\x00\x00", 4)
        ntuser.set_value(r"Software\Microsoft\IdentityStore\LogonCache" + "\\" + sid,
                         "IdentityType", "MSA\x00".encode("utf-16-le"), REG_SZ)
        ntuser.create_key(r"Software\Microsoft\Windows\CurrentVersion\Authentication\LogonUI\NgcPin")
        ntuser.create_key(r"Software\Microsoft\Vault")
        software.set_value(SW_LOGONUI, "LastLoggedOnProvider",
                           (PROVIDER_MSA + "\x00").encode("utf-16-le"), REG_SZ)
        # Enable auto-logon to verify it is cleared.
        software.set_value(SW_WINLOGON, "AutoAdminLogon", b"\x01\x00\x00\x00", REG_DWORD)
        software.set_value(SW_WINLOGON, "AutoLogonSID", (sid + "\x00").encode("utf-16-le"), REG_SZ)

        changes = convert_msa(Context(sam=sam, software=software, ntuser=ntuser), 1001, "NewPass123!")

        self.assertTrue(changes, "expected at least one change")

        # SOFTWARE cache gone (both trees).
        self.assertFalse(software.get_key(cache_key))
        self.assertFalse(software.get_key(cache_wow))
        # NTUSER keys gone.
        self.assertFalse(ntuser.get_key(r"Software\Microsoft\IdentityCRL"))
        self.assertFalse(ntuser.get_key(r"Software\Microsoft\IdentityStore\LogonCache" + "\\" + sid))
        self.assertFalse(ntuser.get_key(r"Software\Microsoft\Windows\CurrentVersion\Authentication\LogonUI\NgcPin"))
        self.assertFalse(ntuser.get_key(r"Software\Microsoft\Vault"))
        # Provider reset.
        lpp = software.get_value(SW_LOGONUI, "LastLoggedOnProvider")
        self.assertEqual(lpp.decode("utf-16-le").rstrip("\x00"), PROVIDER_PASSWORD)
        # Auto-logon disabled + SID cleared (hivex "deletes" by emptying).
        self.assertEqual(struct.unpack("<I", software.get_value(SW_WINLOGON, "AutoAdminLogon")[:4])[0], 0)
        self.assertIn(software.get_value(SW_WINLOGON, "AutoLogonSID"), (None, b""))

        # SAM: password set + ACB fixed.
        key = USERS_PATH + "\\000003E9"
        v = sam.get_value(key, "V")
        f = sam.get_value(key, "F")
        nt_abs = _hash_loc(v, V_NTPW_OFS, V_NTPW_LEN)
        self.assertEqual(v[nt_abs:nt_abs + 16], nt_hash("NewPass123!"))
        acb = struct.unpack("<H", f[F_ACB:F_ACB + 2])[0]
        self.assertFalse(acb & ACB_DISABLED)
        self.assertTrue(acb & ACB_NORMAL)
        self.assertTrue(acb & ACB_PW_NO_EXPIRY)
        self.assertFalse(acb & ACB_AUTO_LOCKED)
        self.assertEqual(struct.unpack("<H", f[F_FAILEDCNT:F_FAILEDCNT + 2])[0], 0)
        self.assertEqual(f[F_LOCKOUT_TIME:F_LOCKOUT_TIME + 8], b"\xff" * 8)

        # SID preserved.
        u = find_user(sam, "1001")
        self.assertIsNotNone(u)
        self.assertEqual(u.sid, sid)

    def test_convert_msa_requires_hives(self):
        sam = self.load(self.sam_path, writable=True)
        self.addCleanup(sam.close)
        with self.assertRaises(ValueError):
            convert_msa(Context(sam=sam, software=None, ntuser=None), 1001)


if __name__ == "__main__":
    unittest.main()
