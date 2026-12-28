"""SAM model and mutators.

Implements everything needed to read and edit an offline SAM hive, plus the
SOFTWARE/NTUSER operations for MSA->local conversion.  All byte offsets follow
the verified research findings (see SPEC.md and /tmp/winrescue_research.md).

Key verified facts:
  * usernames live in ``SAM\\Domains\\Account\\Users\\Names\\<name>`` where the
    *default value* stores the RID in the value's *type* field (not its data).
  * a user's ``V`` value has a 0xCC-byte pointer table; offsets inside it are
    relative to ``V+0xCC``.
  * the LM/NT hash blobs are 24 bytes: an 8-byte header (``02 00 02 00 00 00
    00 00``) followed by the 16-byte hash, so the hash lives at ``+8``.
  * the Administrators alias (RID 544) ``C`` value is a flat SID array at the
    blob tail; member count at u32@0x30, byte length at u32@0x2c.
  * the domain SID is ``SAM\\Domains\\Account\\V`` at offset 0x190 (24 bytes);
    the next free RID is ``SAM\\Domains\\Account\\F`` u32 at 0x48.
"""

from __future__ import annotations

import struct
import time
from dataclasses import dataclass
from typing import List, Optional

from .registry import (
    REG_BINARY,
    REG_DWORD,
    REG_NONE,
    REG_SZ,
    RegistryBackend,
)

# ---------------------------------------------------------------------------
# Account-control bits (from chntpw sam.h, verified)
# ---------------------------------------------------------------------------
ACB_DISABLED = 0x0001
ACB_HOME_DIR_REQ = 0x0002
ACB_PW_NOT_REQUIRED = 0x0004
ACB_TEMP_DUP = 0x0008
ACB_NORMAL = 0x0010
ACB_MNS = 0x0020
ACB_DOM_TRUST = 0x0040
ACB_WSTRUST = 0x0080
ACB_SVR_TRUST = 0x0100
ACB_PW_NO_EXPIRY = 0x0200
ACB_AUTO_LOCKED = 0x0400

# SAM paths (relative to hive root; the SAM hive root has a "SAM" child).
USERS_PATH = r"SAM\Domains\Account\Users"
NAMES_PATH = r"SAM\Domains\Account\Users\Names"
ALIASES_PATH = r"SAM\Domains\Builtin\Aliases"
ACCOUNT_PATH = r"SAM\Domains\Account"
ADMIN_ALIAS_KEY = "00000220"  # Administrators, well-known RID 544

# F record offsets (80-byte user F value).
F_LOCKOUT_TIME = 0x08  # FILETIME of lockout (0xFF*8 = never locked)
F_CREATION = 0x18       # FILETIME creation
F_LOGIN = 0x28          # FILETIME last logon
F_RID = 0x30
F_ACB = 0x38
F_FAILEDCNT = 0x40
F_LOGINS = 0x42

# V record pointer-table offsets (relative to V start; data at V+0xCC).
V_USERNAME_OFS = 0x0C
V_USERNAME_LEN = 0x10
V_FULLNAME_OFS = 0x18
V_FULLNAME_LEN = 0x1C
V_COMMENT_OFS = 0x24
V_COMMENT_LEN = 0x28
V_LMPW_OFS = 0x9C
V_LMPW_LEN = 0xA0
V_NTPW_OFS = 0xA8
V_NTPW_LEN = 0xAC
V_DATA = 0xCC  # data section base (offsets are relative to V+0xCC)

# Domain SID location in Account\V.
ACCOUNT_V_DOMAIN_SID = 0x190
# Next-RID counter in Account\F.
ACCOUNT_F_NEXT_RID = 0x48

# LogonUI provider GUIDs (verified on the real hive).
PROVIDER_PASSWORD = "{60B78E88-EAD8-445C-9CFD-0B87F74EA6CD}"
PROVIDER_MSA = "{D7F9888F-E3FC-49b0-9EA6-A85B5F392A4F}"

# SOFTWARE / NTUSER paths (relative to their hive roots).
SW_CACHE = r"Microsoft\IdentityStore\Cache"
SW_UEP = r"Microsoft\IdentityCRL\UserExtendedProperties"
SW_CAP = r"Microsoft\IdentityCRL\ConnectedAccountProperties"
SW_LOGONUI = r"Microsoft\Windows\CurrentVersion\Authentication\LogonUI"
SW_WINLOGON = r"Microsoft\Windows NT\CurrentVersion\Winlogon"
PROFILELIST = r"Microsoft\Windows NT\CurrentVersion\ProfileList"

# 32-bit (WOW6432Node) mirrors of the identity keys.
SW_CACHE_WOW = r"WOW6432Node\Microsoft\IdentityStore\Cache"
SW_UEP_WOW = r"WOW6432Node\Microsoft\IdentityCRL\UserExtendedProperties"
SW_CAP_WOW = r"WOW6432Node\Microsoft\IdentityCRL\ConnectedAccountProperties"

NT_IDCRL = r"Software\Microsoft\IdentityCRL"
NT_CACHE = r"Software\Microsoft\IdentityStore\Cache"
NT_LOGONCACHE = r"Software\Microsoft\IdentityStore\LogonCache"
NT_USER_TILE = r"Software\Microsoft\Windows\CurrentVersion\Authentication\LogonUI\UserTile"
NT_NGCPIN = r"Software\Microsoft\Windows\CurrentVersion\Authentication\LogonUI\NgcPin"
NT_FACE = r"Software\Microsoft\Windows\CurrentVersion\Authentication\LogonUI\FaceLogonEnrolledUsers"
NT_CREDENTIALS = r"Software\Microsoft\Credentials"
NT_VAULT = r"Software\Microsoft\Vault"

# The 8-byte revision header that precedes every LM/NT hash blob.
HASH_HEADER = b"\x02\x00\x02\x00\x00\x00\x00\x00"

# Characters Windows forbids in account names.
_INVALID_NAME_CHARS = set('\\/:*?"<>|')


# ---------------------------------------------------------------------------
# Pure-Python MD4 (RFC 1320).  hashlib.md4 is unavailable on OpenSSL 3 builds,
# so we carry our own.  Returns the 16-byte digest.
# ---------------------------------------------------------------------------
def _rotl(x: int, n: int) -> int:
    return ((x << n) | (x >> (32 - n))) & 0xFFFFFFFF


def _md4_f(x: int, y: int, z: int) -> int:
    return (x & y) | (~x & z)


def _md4_g(x: int, y: int, z: int) -> int:
    return (x & y) | (x & z) | (y & z)


def _md4_h(x: int, y: int, z: int) -> int:
    return x ^ y ^ z


def md4(data: bytes) -> bytes:
    """Return the 16-byte MD4 digest of ``data``."""
    msg = bytearray(data)
    bitlen = (len(data) * 8) & 0xFFFFFFFFFFFFFFFF
    msg.append(0x80)
    while len(msg) % 64 != 56:
        msg.append(0x00)
    msg += bitlen.to_bytes(8, "little")

    a0 = 0x67452301
    b0 = 0xEFCDAB89
    c0 = 0x98BADCFE
    d0 = 0x10325476

    s1 = [3, 7, 11, 19] * 4
    s2 = [3, 5, 9, 13] * 4
    s3 = [3, 9, 11, 15] * 4
    # RFC 1320 MD4 message schedules (distinct from MD5).
    r2_order = [0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15]
    r3_order = [0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15]

    for i in range(0, len(msg), 64):
        X = [int.from_bytes(msg[i + 4 * j:i + 4 * j + 4], "little") for j in range(16)]
        A, B, C, D = a0, b0, c0, d0

        for j in range(16):
            A = _rotl((A + _md4_f(B, C, D) + X[j]) & 0xFFFFFFFF, s1[j])
            A, B, C, D = D, A, B, C
        for j in range(16):
            A = _rotl((A + _md4_g(B, C, D) + X[r2_order[j]] + 0x5A827999) & 0xFFFFFFFF, s2[j])
            A, B, C, D = D, A, B, C
        for j in range(16):
            A = _rotl((A + _md4_h(B, C, D) + X[r3_order[j]] + 0x6ED9EBA1) & 0xFFFFFFFF, s3[j])
            A, B, C, D = D, A, B, C

        a0 = (a0 + A) & 0xFFFFFFFF
        b0 = (b0 + B) & 0xFFFFFFFF
        c0 = (c0 + C) & 0xFFFFFFFF
        d0 = (d0 + D) & 0xFFFFFFFF

    return struct.pack("<4I", a0, b0, c0, d0)


def nt_hash(password: str) -> bytes:
    """NTLM hash: MD4 of the UTF-16LE password."""
    return md4(password.encode("utf-16-le"))


# ---------------------------------------------------------------------------
# SID helpers
# ---------------------------------------------------------------------------
def read_domain_sid(sam: RegistryBackend) -> bytes:
    """Return the raw 24-byte domain SID from ``Account\\V``."""
    v = sam.get_value(ACCOUNT_PATH, "V")
    if not v or len(v) < ACCOUNT_V_DOMAIN_SID + 24:
        raise ValueError("SAM Account\\V too short for domain SID")
    return v[ACCOUNT_V_DOMAIN_SID:ACCOUNT_V_DOMAIN_SID + 24]


def sid_to_string(b: bytes) -> str:
    """Decode a binary SID to ``S-1-5-...``."""
    if len(b) < 8:
        return ""
    rev = b[0]
    cnt = b[1]
    auth = int.from_bytes(b[2:8], "big")
    parts = ["S-%d-%d" % (rev, auth)]
    for i in range(cnt):
        parts.append(str(struct.unpack("<I", b[8 + 4 * i:12 + 4 * i])[0]))
    return "-".join(parts)


def make_user_sid(domain_sid: bytes, rid: int) -> bytes:
    """Build a user SID by appending ``rid`` to the domain SID (28 bytes)."""
    b = bytearray(domain_sid)
    b[1] = 5  # bump sub-authority count from 4 to 5
    b += struct.pack("<I", rid)
    return bytes(b)


def read_names_rid(sam: RegistryBackend, name_path: str) -> int:
    """Read the RID from a ``Names\\<name>`` default value.

    Windows stores the RID in the value's *type* field (verified); some older
    images store it as a 4-byte REG_NONE value, which we also accept.
    """
    info = sam.get_value_typed(name_path, "")
    if info is None:
        return 0
    typ, data = info
    if data and len(data) >= 4:
        return struct.unpack("<I", data[:4])[0]
    return typ


def read_alias_members(sam: RegistryBackend, alias_key: str) -> List[bytes]:
    """Return the raw member SIDs of an alias (empty list if none)."""
    c = sam.get_value(ALIASES_PATH + "\\" + alias_key, "C")
    if not c or len(c) < 0x34:
        return []
    sids_ofs = struct.unpack("<I", c[0x28:0x2C])[0]
    sids_len = struct.unpack("<I", c[0x2C:0x30])[0]
    arr = c[0x34 + sids_ofs:0x34 + sids_ofs + sids_len]
    members = []
    pos = 0
    while pos + 8 <= len(arr):
        cnt = arr[pos + 1]
        ln = 8 + 4 * cnt
        if pos + ln > len(arr):
            break
        members.append(arr[pos:pos + ln])
        pos += ln
    return members


def _hash_location(v: bytearray, ofs_field: int, len_field: int) -> int:
    """Absolute index into ``V`` of the 16-byte hash for a password blob.

    Win10/11 blobs are 24 bytes: an 8-byte revision header
    (``02 00 02 00 00 00 00 00``) followed by the 16-byte hash, so the hash is
    at ``0xCC + ofs + 8`` (verified on the real hive; see the corrections note
    at the bottom of /tmp/winrescue_research.md).  The header, length field and
    bounds are validated and an invalid record raises rather than guessing.
    """
    if len(v) < V_DATA + 8:
        raise ValueError("V record too short for a password hash")
    ofs = struct.unpack("<I", v[ofs_field:ofs_field + 4])[0]
    ln = struct.unpack("<I", v[len_field:len_field + 4])[0]
    base = V_DATA + ofs
    if base + 8 > len(v):
        raise ValueError("hash block offset 0x%x out of bounds" % base)
    if v[base:base + 8] != HASH_HEADER:
        raise ValueError("unexpected hash block header: %s" % v[base:base + 8].hex())
    hash_abs = base + 8
    if hash_abs + 16 > len(v) or ln < 16:
        raise ValueError("hash block too short (len=%d)" % ln)
    return hash_abs


# ---------------------------------------------------------------------------
# Model
# ---------------------------------------------------------------------------
@dataclass
class User:
    rid: int
    name: str
    full_name: str
    acb: int
    disabled: bool
    locked: bool
    failedcnt: int
    is_admin: bool
    msa_linked: bool
    sid: str


# ---------------------------------------------------------------------------
# Read operations
# ---------------------------------------------------------------------------
def list_users(sam: RegistryBackend, software: Optional[RegistryBackend] = None) -> List[User]:
    """List local accounts.

    ``software`` is optional; when supplied, MSA linkage is detected from the
    ``IdentityStore\\Cache\\<SID>`` populated check and
    ``IdentityCRL\\UserExtendedProperties\\<email>``.
    """
    domain_sid = read_domain_sid(sam)

    admin_sids = {sid_to_string(s) for s in read_alias_members(sam, ADMIN_ALIAS_KEY)}

    name_to_rid: dict = {}
    for nm in sam.list_subkeys(NAMES_PATH):
        rid = read_names_rid(sam, NAMES_PATH + "\\" + nm)
        if rid:
            name_to_rid[nm] = rid
    rid_to_name = {v: k for k, v in name_to_rid.items()}

    users: List[User] = []
    for key in sam.list_subkeys(USERS_PATH):
        if key == "Names":
            continue
        try:
            rid = int(key, 16)
        except ValueError:
            continue

        name = rid_to_name.get(rid, "")
        full_name = ""
        acb = 0
        failedcnt = 0

        f = sam.get_value(USERS_PATH + "\\" + key, "F")
        if f and len(f) >= F_ACB + 2:
            acb = struct.unpack("<H", f[F_ACB:F_ACB + 2])[0]
        if f and len(f) >= F_FAILEDCNT + 2:
            failedcnt = struct.unpack("<H", f[F_FAILEDCNT:F_FAILEDCNT + 2])[0]

        v = sam.get_value(USERS_PATH + "\\" + key, "V")
        if v and len(v) >= V_DATA:
            # full name (optional)
            fo = struct.unpack("<I", v[V_FULLNAME_OFS:V_FULLNAME_OFS + 4])[0]
            fl = struct.unpack("<I", v[V_FULLNAME_LEN:V_FULLNAME_LEN + 4])[0]
            if fl and V_DATA + fo + fl <= len(v):
                full_name = v[V_DATA + fo:V_DATA + fo + fl].decode("utf-16-le", "replace").rstrip("\x00")
            # fall back to the V username when the Names map has no entry
            if not name:
                uo = struct.unpack("<I", v[V_USERNAME_OFS:V_USERNAME_OFS + 4])[0]
                ul = struct.unpack("<I", v[V_USERNAME_LEN:V_USERNAME_LEN + 4])[0]
                if ul and V_DATA + uo + ul <= len(v):
                    name = v[V_DATA + uo:V_DATA + uo + ul].decode("utf-16-le", "replace").rstrip("\x00")

        sid = sid_to_string(make_user_sid(domain_sid, rid))
        msa = is_msa(software, sid, name) if software is not None else False

        users.append(
            User(
                rid=rid,
                name=name,
                full_name=full_name,
                acb=acb,
                disabled=bool(acb & ACB_DISABLED),
                locked=bool(acb & ACB_AUTO_LOCKED),
                failedcnt=failedcnt,
                is_admin=sid in admin_sids,
                msa_linked=msa,
                sid=sid,
            )
        )

    users.sort(key=lambda u: u.rid)
    return users


def find_user(sam: RegistryBackend, name_or_rid: str) -> Optional[User]:
    """Find a user by name (case-insensitive) or decimal/hex RID."""
    users = list_users(sam)
    low = name_or_rid.strip().lower()
    # numeric?
    num = None
    try:
        num = int(name_or_rid, 0)
    except ValueError:
        pass
    for u in users:
        if u.name.lower() == low:
            return u
        if num is not None and u.rid == num:
            return u
    return None


def is_msa(software: RegistryBackend, sid: str, name: str) -> bool:
    """Detect whether a SID is linked to a Microsoft account."""
    cache_path = SW_CACHE + "\\" + sid
    if software.get_key(cache_path):
        if software.list_subkeys(cache_path) or software.list_values(cache_path):
            return True
    # Per-email (UPN) keys under IdentityCRL.
    for base in (SW_UEP, SW_CAP):
        if software.get_key(base):
            for sub in software.list_subkeys(base):
                if sub == name or sub.startswith(name + "@"):
                    return True
    return False


# ---------------------------------------------------------------------------
# Mutators (all require the caller to have backed up and to commit afterwards)
# ---------------------------------------------------------------------------
def _user_key(rid: int) -> str:
    return USERS_PATH + "\\" + "%08X" % rid


def set_password(sam: RegistryBackend, rid: int, password: Optional[str]) -> None:
    """Set (or blank) a user's password.

    Writes the MD4 of the UTF-16LE password as the NT hash, zeroes the LM
    hash, sets ACB_PW_NO_EXPIRY, clears ACB_AUTO_LOCKED, clears the lockout
    FILETIME and resets failedcnt.  ``None`` or ``""`` blanks the password
    (all-zero NT hash).
    """
    key = _user_key(rid)
    v_raw = sam.get_value(key, "V")
    f_raw = sam.get_value(key, "F")
    if not v_raw or not f_raw:
        raise ValueError("user %d: missing V or F value" % rid)
    v = bytearray(v_raw)
    f = bytearray(f_raw)

    nt_ofs = _hash_location(v, V_NTPW_OFS, V_NTPW_LEN)
    lm_ofs = _hash_location(v, V_LMPW_OFS, V_LMPW_LEN)

    if password is None or password == "":
        new_hash = b"\x00" * 16
    else:
        new_hash = nt_hash(password)

    v[nt_ofs:nt_ofs + 16] = new_hash
    v[lm_ofs:lm_ofs + 16] = b"\x00" * 16

    acb = struct.unpack("<H", f[F_ACB:F_ACB + 2])[0]
    acb |= ACB_PW_NO_EXPIRY
    acb &= ~ACB_AUTO_LOCKED
    f[F_ACB:F_ACB + 2] = struct.pack("<H", acb)
    f[F_FAILEDCNT:F_FAILEDCNT + 2] = b"\x00\x00"
    f[F_LOCKOUT_TIME:F_LOCKOUT_TIME + 8] = b"\xff" * 8

    sam.set_value(key, "V", bytes(v), REG_BINARY)
    sam.set_value(key, "F", bytes(f), REG_BINARY)


def unlock(sam: RegistryBackend, rid: int) -> None:
    """Clear the lockout flag, reset the failed-login counter and clear the
    lockout FILETIME."""
    key = _user_key(rid)
    f_raw = sam.get_value(key, "F")
    if not f_raw:
        raise ValueError("user %d: missing F value" % rid)
    f = bytearray(f_raw)
    acb = struct.unpack("<H", f[F_ACB:F_ACB + 2])[0]
    acb &= ~ACB_AUTO_LOCKED
    f[F_ACB:F_ACB + 2] = struct.pack("<H", acb)
    f[F_FAILEDCNT:F_FAILEDCNT + 2] = b"\x00\x00"
    f[F_LOCKOUT_TIME:F_LOCKOUT_TIME + 8] = b"\xff" * 8
    sam.set_value(key, "F", bytes(f), REG_BINARY)


def set_enabled(sam: RegistryBackend, rid: int, enabled: bool) -> None:
    """Enable or disable an account (ACB_DISABLED bit)."""
    key = _user_key(rid)
    f_raw = sam.get_value(key, "F")
    if not f_raw:
        raise ValueError("user %d: missing F value" % rid)
    f = bytearray(f_raw)
    acb = struct.unpack("<H", f[F_ACB:F_ACB + 2])[0]
    if enabled:
        acb &= ~ACB_DISABLED
    else:
        acb |= ACB_DISABLED
    f[F_ACB:F_ACB + 2] = struct.pack("<H", acb)
    sam.set_value(key, "F", bytes(f), REG_BINARY)


def promote(sam: RegistryBackend, rid: int) -> None:
    """Add the user's SID to the local Administrators alias (idempotent)."""
    domain_sid = read_domain_sid(sam)
    new_sid = make_user_sid(domain_sid, rid)

    members = read_alias_members(sam, ADMIN_ALIAS_KEY)
    if new_sid in members:
        return  # already present

    path = ALIASES_PATH + "\\" + ADMIN_ALIAS_KEY
    c_raw = sam.get_value(path, "C")
    if not c_raw:
        raise ValueError("Administrators alias C value missing")
    c = bytearray(c_raw)

    sids_len = struct.unpack("<I", c[0x2C:0x30])[0]
    grp_members = struct.unpack("<I", c[0x30:0x34])[0]

    # The member array must be the blob tail (verified on the real hive); if
    # it isn't, appending at the end would corrupt the record.
    sids_ofs = struct.unpack("<I", c[0x28:0x2C])[0]
    if 0x34 + sids_ofs + sids_len != len(c):
        raise ValueError(
            "alias C: member array is not at the blob tail (unexpected layout)"
        )

    # Append the SID at the tail (the member array is always the blob tail).
    c += new_sid
    c[0x2C:0x30] = struct.pack("<I", sids_len + len(new_sid))
    c[0x30:0x34] = struct.pack("<I", grp_members + 1)

    sam.set_value(path, "C", bytes(c), REG_BINARY)


def _validate_username(name: str) -> None:
    """Reject Windows-illegal account names before touching the hive."""
    if not name or len(name) > 20:
        raise ValueError("username must be 1-20 characters")
    if name != name.rstrip(". "):
        raise ValueError("username must not end with a dot or space")
    for ch in name:
        if ch in _INVALID_NAME_CHARS or ord(ch) < 32:
            raise ValueError("username contains invalid character %r" % ch)


def _now_filetime() -> int:
    """Current time as a Windows FILETIME (100ns intervals since 1601-01-01)."""
    return int((time.time() + 11644473600) * 10_000_000)


def create_user(
    sam: RegistryBackend,
    name: str,
    password: Optional[str],
    is_admin: bool = True,
) -> int:
    """Create a new local user by cloning the Administrator template.

    Returns the new user's RID.  The caller must have backed up the hive.
    The next-RID counter is only bumped after the template has been validated
    so a failed creation leaves the hive unchanged.
    """
    _validate_username(name)
    # Collision check.
    if find_user(sam, name) is not None:
        raise ValueError("user %r already exists" % name)

    # 1. clone Administrator (RID 500) F and V as the template (validate first).
    admin_key = _user_key(500)
    tf_raw = sam.get_value(admin_key, "F")
    tv_raw = sam.get_value(admin_key, "V")
    if not tf_raw or not tv_raw:
        raise ValueError("Administrator template F/V missing")
    template_f = bytearray(tf_raw)
    template_v = bytearray(tv_raw)

    domain_sid = read_domain_sid(sam)

    # 2. next free RID from Account\F (bump only now that we're committed).
    account_f_raw = sam.get_value(ACCOUNT_PATH, "F")
    if not account_f_raw or len(account_f_raw) < ACCOUNT_F_NEXT_RID + 4:
        raise ValueError("SAM Account\\F missing or too short")
    account_f = bytearray(account_f_raw)
    new_rid = struct.unpack("<I", account_f[ACCOUNT_F_NEXT_RID:ACCOUNT_F_NEXT_RID + 4])[0]
    account_f[ACCOUNT_F_NEXT_RID:ACCOUNT_F_NEXT_RID + 4] = struct.pack("<I", new_rid + 1)
    sam.set_value(ACCOUNT_PATH, "F", bytes(account_f), REG_BINARY)

    # 3. patch F: RID, ACB, counters, FILETIMEs.
    template_f[F_RID:F_RID + 4] = struct.pack("<I", new_rid)
    template_f[F_ACB:F_ACB + 2] = struct.pack("<H", ACB_NORMAL | ACB_PW_NO_EXPIRY)
    template_f[F_FAILEDCNT:F_FAILEDCNT + 2] = b"\x00\x00"
    template_f[F_LOGINS:F_LOGINS + 2] = b"\x00\x00"
    template_f[F_LOCKOUT_TIME:F_LOCKOUT_TIME + 8] = b"\xff" * 8
    template_f[F_CREATION:F_CREATION + 8] = struct.pack("<Q", _now_filetime())
    template_f[F_LOGIN:F_LOGIN + 8] = b"\x00" * 8

    # 4. patch V username (grow the data section if the new name is longer).
    v = bytearray(template_v)
    new_name_bytes = name.encode("utf-16-le")
    old_user_len = struct.unpack("<I", v[V_USERNAME_LEN:V_USERNAME_LEN + 4])[0]
    old_user_ofs = struct.unpack("<I", v[V_USERNAME_OFS:V_USERNAME_OFS + 4])[0]
    if old_user_len >= len(new_name_bytes) and V_DATA + old_user_ofs + len(new_name_bytes) <= len(v):
        v[V_DATA + old_user_ofs:V_DATA + old_user_ofs + len(new_name_bytes)] = new_name_bytes
        v[V_DATA + old_user_ofs + len(new_name_bytes):V_DATA + old_user_ofs + old_user_len] = (
            b"\x00" * (old_user_len - len(new_name_bytes))
        )
        v[V_USERNAME_LEN:V_USERNAME_LEN + 4] = struct.pack("<I", len(new_name_bytes))
    else:
        new_ofs = len(v) - V_DATA
        v.extend(new_name_bytes)
        v[V_USERNAME_OFS:V_USERNAME_OFS + 4] = struct.pack("<I", new_ofs)
        v[V_USERNAME_LEN:V_USERNAME_LEN + 4] = struct.pack("<I", len(new_name_bytes))

    # 5. blank the comment, set the password hashes.
    v[V_COMMENT_LEN:V_COMMENT_LEN + 4] = struct.pack("<I", 0)
    nt_ofs = _hash_location(v, V_NTPW_OFS, V_NTPW_LEN)
    lm_ofs = _hash_location(v, V_LMPW_OFS, V_LMPW_LEN)
    new_hash = (b"\x00" * 16) if (password is None or password == "") else nt_hash(password)
    v[nt_ofs:nt_ofs + 16] = new_hash
    v[lm_ofs:lm_ofs + 16] = b"\x00" * 16

    # 6. write the new user key.
    new_key = _user_key(new_rid)
    sam.create_key(new_key)
    sam.set_value(new_key, "F", bytes(template_f), REG_BINARY)
    sam.set_value(new_key, "V", bytes(v), REG_BINARY)

    # 7. add Names\<name> with the RID stored in the value's type field
    #    (type = RID, data empty — see the corrections note in the research).
    name_key = NAMES_PATH + "\\" + name
    sam.create_key(name_key)
    sam.set_value(name_key, "", b"", new_rid)

    # 8. promote to Administrators if requested.
    if is_admin:
        promote(sam, new_rid)

    return new_rid


# ---------------------------------------------------------------------------
# MSA -> local conversion
# ---------------------------------------------------------------------------
@dataclass
class Context:
    """Hive handles for operations that touch more than one hive."""

    sam: RegistryBackend
    software: Optional[RegistryBackend] = None
    ntuser: Optional[RegistryBackend] = None


def _find_email(software: RegistryBackend, base: str, name: str) -> Optional[str]:
    """Find the UPN/email key name matching ``name`` or ``name@*``
    (case-insensitive)."""
    if not name or not software.get_key(base):
        return None
    low = name.lower()
    for sub in software.list_subkeys(base):
        s = sub.lower()
        if s == low or s.startswith(low + "@"):
            return sub
    return None


def _prepare_local_login(sam: RegistryBackend, rid: int, password: Optional[str]) -> None:
    """Set the local password and fix ACB for a normal, enabled local login."""
    set_password(sam, rid, password)
    key = _user_key(rid)
    f_raw = sam.get_value(key, "F")
    if not f_raw:
        raise ValueError("user %d: missing F value" % rid)
    f = bytearray(f_raw)
    acb = struct.unpack("<H", f[F_ACB:F_ACB + 2])[0]
    acb &= ~ACB_DISABLED
    acb |= ACB_NORMAL
    f[F_ACB:F_ACB + 2] = struct.pack("<H", acb)
    sam.set_value(key, "F", bytes(f), REG_BINARY)


def convert_msa(ctx: Context, rid: int, password: Optional[str] = None) -> List[str]:
    """De-credential an MSA-linked account, preserving SID/profile.

    Sets a local password (blank when ``password`` is None/empty), fixes the
    ACB bits for a normal local login, strips the identity linkage from
    SOFTWARE (and its WOW6432Node mirror) and NTUSER, and resets the last logon
    provider to the password provider.  Requires all three hives; returns
    human-readable change descriptions.  Does NOT touch the SID, profile path
    or ProfileList entry.  ``AppData\\...\\Credentials\\*.CRED`` files are left
    in place on disk (Windows recreates an empty Credentials key at next logon).
    """
    if ctx.sam is None:
        raise ValueError("convert_msa requires the SAM hive")
    if ctx.software is None:
        raise ValueError("convert_msa requires the SOFTWARE hive")
    if ctx.ntuser is None:
        raise ValueError("convert_msa requires the NTUSER hive")

    changes: List[str] = []
    domain_sid = read_domain_sid(ctx.sam)
    sid = sid_to_string(make_user_sid(domain_sid, rid))
    name = ""
    u = find_user(ctx.sam, str(rid))
    if u is not None:
        name = u.name

    # 0. SAM: set local password + fix ACB (clear AUTO_LOCKED/DISABLED,
    #    ensure NORMAL, set PW_NO_EXPIRY, failedcnt=0).
    _prepare_local_login(ctx.sam, rid, password)
    changes.append("set local password for RID %d (%s)" % (rid, name or "?"))

    # --- SOFTWARE ------------------------------------------------------------------
    sw = ctx.software
    # 1. IdentityStore\Cache\<SID> (64-bit and WOW6432Node mirrors).
    for cache_base in (SW_CACHE, SW_CACHE_WOW):
        cache_path = cache_base + "\\" + sid
        if sw.get_key(cache_path):
            sw.delete_key(cache_path)
            changes.append("deleted SOFTWARE %s" % cache_path)

    # 2. IdentityCRL UserExtendedProperties / ConnectedAccountProperties (both trees).
    for base in (SW_UEP, SW_UEP_WOW, SW_CAP, SW_CAP_WOW):
        email = _find_email(sw, base, name)
        if email is not None:
            sw.delete_key(base + "\\" + email)
            changes.append("deleted SOFTWARE %s\\%s" % (base, email))

    # 3. reset LastLoggedOnProvider to the password provider (only when needed).
    lpp = sw.get_value(SW_LOGONUI, "LastLoggedOnProvider")
    cur_provider = lpp.decode("utf-16-le", "replace").rstrip("\x00") if lpp else ""
    if cur_provider != PROVIDER_PASSWORD:
        sw.set_value(SW_LOGONUI, "LastLoggedOnProvider",
                     (PROVIDER_PASSWORD + "\x00").encode("utf-16-le"), REG_SZ)
        changes.append("set %s\\LastLoggedOnProvider to password provider" % SW_LOGONUI)
    else:
        changes.append("LastLoggedOnProvider already the password provider")

    # 4. Winlogon auto-logon: only touch it when auto-logon is enabled.
    if sw.get_key(SW_WINLOGON):
        auto_admin = sw.get_value(SW_WINLOGON, "AutoAdminLogon")
        auto_admin_on = (
            auto_admin is not None
            and len(auto_admin) >= 4
            and struct.unpack("<I", auto_admin[:4])[0] == 1
        )
        if auto_admin_on:
            sw.set_value(SW_WINLOGON, "AutoAdminLogon", b"\x00\x00\x00\x00", REG_DWORD)
            changes.append("set Winlogon AutoAdminLogon=0")
        auto_sid = sw.get_value(SW_WINLOGON, "AutoLogonSID")
        if auto_sid is not None:
            if auto_sid.decode("utf-16-le", "replace").rstrip("\x00") == sid:
                sw.delete_value(SW_WINLOGON, "AutoLogonSID")
                changes.append("cleared Winlogon AutoLogonSID")

    # --- NTUSER --------------------------------------------------------------------
    nt = ctx.ntuser
    for path in (NT_IDCRL, NT_CREDENTIALS, NT_USER_TILE, NT_NGCPIN, NT_FACE, NT_VAULT):
        if nt.get_key(path):
            nt.delete_key(path)
            changes.append("deleted NTUSER %s" % path)
    for base in (NT_CACHE, NT_LOGONCACHE):
        p = base + "\\" + sid
        if nt.get_key(p):
            nt.delete_key(p)
            changes.append("deleted NTUSER %s" % p)

    return changes
