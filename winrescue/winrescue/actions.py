"""High-level operations with safety guarantees.

Every destructive operation:
  * refuses to run without a backup of the affected hives,
  * loads/unloads hives cleanly (never leaves a hive loaded on exception),
  * commits explicitly after success, and on any exception restores the
    backup taken at the start (rollback for the write-through WinReg backend),
  * returns a ``Result`` with human-readable messages.
"""

from __future__ import annotations

import os
from dataclasses import dataclass, field
from typing import Callable, List, Optional

from . import sam as sam_mod
from .backup import backup, default_backup_root, default_files, restore
from .install import Install
from .registry import load_hive


@dataclass
class Result:
    ok: bool
    messages: List[str] = field(default_factory=list)
    data: dict = field(default_factory=dict)

    @classmethod
    def success(cls, *msgs, **data) -> "Result":
        return cls(ok=True, messages=list(msgs), data=data)

    @classmethod
    def failure(cls, *msgs) -> "Result":
        return cls(ok=False, messages=list(msgs))

    def __str__(self) -> str:
        return "\n".join(self.messages)


class HiveSession:
    """Loads the install's hives and guarantees they are unloaded.  Does not
    commit (callers must ``commit()`` explicitly after a successful action)."""

    def __init__(self, install: Install, writable: bool = True,
                 ntuser_files: Optional[List[str]] = None):
        self.install = install
        self.writable = writable
        self.ntuser_files = ntuser_files or []
        self.sam = None
        self.software = None
        self.ntuser = None

    def __enter__(self) -> "HiveSession":
        opened = []
        try:
            self.sam = load_hive(self.install.sam_path, writable=self.writable)
            opened.append(self.sam)
            if os.path.isfile(self.install.software_path):
                self.software = load_hive(self.install.software_path, writable=self.writable)
                opened.append(self.software)
            if self.ntuser_files:
                self.ntuser = load_hive(self.ntuser_files[0], writable=self.writable)
                opened.append(self.ntuser)
            return self
        except Exception:
            # Close whatever we already opened before propagating.
            for b in reversed(opened):
                try:
                    b.close()
                except Exception:
                    pass
            raise

    def __exit__(self, exc_type, exc, tb) -> bool:
        for backend in (self.sam, self.software, self.ntuser):
            if backend is not None:
                try:
                    backend.close()
                except Exception:
                    pass
        return False


def _ensure_backup(install: Install, ntuser_files: Optional[List[str]] = None) -> Result:
    """Create a backup of the hives before any write (the mandatory-backup
    guarantee)."""
    files = default_files(install, ntuser_files)
    if not files:
        return Result.failure("no hive files found to back up for %r" % install.root)
    try:
        dest = default_backup_root(install)
        backup_dir = backup(install, files, dest)
        return Result.success("backup created: %s" % backup_dir, backup_dir=backup_dir)
    except Exception as exc:  # pragma: no cover
        return Result.failure("backup failed: %s" % exc)


def _transaction(install: Install, ntuser_files: Optional[List[str]],
                 op: Callable[["HiveSession"], Result]) -> Result:
    """Back up, open hives, run ``op``, commit on success; on exception restore
    the backup and return a failure Result."""
    bk = _ensure_backup(install, ntuser_files)
    if not bk.ok:
        return bk
    backup_dir = bk.data.get("backup_dir")
    try:
        with HiveSession(install, writable=True, ntuser_files=ntuser_files) as hs:
            result = op(hs)
            if result.ok:
                for b in (hs.sam, hs.software, hs.ntuser):
                    if b is not None:
                        b.commit()
            return result
    except Exception as exc:
        if backup_dir:
            try:
                restore(backup_dir, install)
            except Exception as rexc:
                return Result.failure(
                    "operation failed AND rollback failed: %s / %s" % (exc, rexc)
                )
        return Result.failure("operation failed: %s (changes rolled back)" % exc)


def _find_ntuser(install: Install, sam, software, user_name: str) -> Optional[str]:
    """Resolve a user's NTUSER.DAT via the SOFTWARE ProfileList\\<SID> entry
    (M6), mapping the profile path back onto the install root."""
    u = sam_mod.find_user(sam, user_name)
    if u is None:
        return None
    raw = software.get_value(sam_mod.PROFILELIST + "\\" + u.sid, "ProfileImagePath")
    if not raw:
        return None
    prof = raw.decode("utf-16-le", "replace").rstrip("\x00").rstrip("\\")
    profname = os.path.basename(prof)
    if not profname:
        return None
    ntuser = os.path.join(install.root, "Users", profname, "NTUSER.DAT")
    return ntuser if os.path.isfile(ntuser) else None


# ---------------------------------------------------------------------------
# Operations
# ---------------------------------------------------------------------------
def reset_password(install: Install, user: str, password: Optional[str]) -> Result:
    """Reset (or blank) a user's password."""

    def op(hs):
        u = sam_mod.find_user(hs.sam, user)
        if u is None:
            return Result.failure("user %r not found" % user)
        sam_mod.set_password(hs.sam, u.rid, password)
        return Result.success("password reset for %s (RID %d)" % (u.name, u.rid))

    return _transaction(install, None, op)


def unlock_account(install: Install, user: str) -> Result:
    def op(hs):
        u = sam_mod.find_user(hs.sam, user)
        if u is None:
            return Result.failure("user %r not found" % user)
        sam_mod.unlock(hs.sam, u.rid)
        return Result.success("unlocked %s" % u.name)

    return _transaction(install, None, op)


def set_account_enabled(install: Install, user: str, enabled: bool) -> Result:
    def op(hs):
        u = sam_mod.find_user(hs.sam, user)
        if u is None:
            return Result.failure("user %r not found" % user)
        sam_mod.set_enabled(hs.sam, u.rid, enabled)
        return Result.success("%s %s" % ("enabled" if enabled else "disabled", u.name))

    return _transaction(install, None, op)


def promote_account(install: Install, user: str) -> Result:
    def op(hs):
        u = sam_mod.find_user(hs.sam, user)
        if u is None:
            return Result.failure("user %r not found" % user)
        sam_mod.promote(hs.sam, u.rid)
        return Result.success("promoted %s to Administrators" % u.name)

    return _transaction(install, None, op)


def create_admin(install: Install, user: str, password: str) -> Result:
    def op(hs):
        rid = sam_mod.create_user(hs.sam, user, password, is_admin=True)
        return Result.success("created local admin %r (RID %d)" % (user, rid), rid=rid)

    return _transaction(install, None, op)


def convert_account(install: Install, user: str, password: Optional[str] = None,
                    force: bool = False) -> Result:
    """Convert an MSA-linked account to a local account.

    Refuses (unless ``force``) when the account is not MSA-linked.  Resolves
    the profile's NTUSER.DAT via ProfileList and backs up SAM/SOFTWARE/NTUSER
    before making changes.
    """
    # Read-only pre-pass: find the user, check MSA, resolve NTUSER.
    try:
        sam = load_hive(install.sam_path, writable=False)
        software = load_hive(install.software_path, writable=False)
    except Exception as exc:
        return Result.failure("cannot open hives: %s" % exc)
    try:
        u = sam_mod.find_user(sam, user)
        if u is None:
            return Result.failure("user %r not found" % user)
        # find_user() calls list_users(sam) without the SOFTWARE hive, so
        # u.msa_linked is always False here; re-check with SOFTWARE loaded.
        linked = any(x.rid == u.rid and x.msa_linked for x in sam_mod.list_users(sam, software))
        if not linked and not force:
            return Result.failure(
                "account %r is not MSA-linked; use --force to convert anyway" % u.name
            )
        ntuser_path = _find_ntuser(install, sam, software, user)
    finally:
        sam.close()
        software.close()

    if ntuser_path is None:
        return Result.failure(
            "could not locate NTUSER.DAT for %r (ProfileList entry missing)" % user
        )
    ntuser_files = [ntuser_path]

    def op(hs):
        u2 = sam_mod.find_user(hs.sam, user)
        if u2 is None:
            return Result.failure("user %r not found" % user)
        ctx = sam_mod.Context(sam=hs.sam, software=hs.software, ntuser=hs.ntuser)
        changes = sam_mod.convert_msa(ctx, u2.rid, password)
        return Result.success(
            "converted %s to a local account" % u2.name,
            "changes:\n  - " + "\n  - ".join(changes) if changes else "no changes",
            changes=changes,
        )

    return _transaction(install, ntuser_files, op)


def backup_now(install: Install) -> Result:
    files = default_files(install)
    if not files:
        return Result.failure("no hive files found to back up for %r" % install.root)
    try:
        dest = default_backup_root(install)
        backup_dir = backup(install, files, dest)
        return Result.success("backup created: %s" % backup_dir, backup_dir=backup_dir)
    except Exception as exc:
        return Result.failure("backup failed: %s" % exc)


def restore_backup(install: Install, backup_dir: str) -> Result:
    try:
        restored = restore(backup_dir, install)
        return Result.success(
            "restored %d file(s) from %s" % (len(restored), backup_dir),
            restored=restored,
        )
    except Exception as exc:
        return Result.failure("restore failed: %s" % exc)
