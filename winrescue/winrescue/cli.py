"""Argparse command-line interface for WinRescue.

Note: passwords passed on the command line are visible in the process list and
shell history — prefer the GUI, or use ``--blank`` for a blank password.
"""

from __future__ import annotations

import argparse
import os
import sys
from typing import Optional

from . import __version__
from .backup import list_backups, default_backup_root
from .install import Install, find_installs
from .registry import load_hive
from .sam import list_users


def resolve_install(root: Optional[str]) -> Install:
    """Resolve ``--root`` to an Install. Accepts a Windows install root, a
    directory containing hive files directly, or None (auto-detect)."""
    if root:
        root = root.rstrip("\\/")
        config = os.path.join(root, "Windows", "System32", "config")
        if os.path.isfile(os.path.join(config, "SAM")):
            return Install.from_root(root)
        if os.path.isfile(os.path.join(root, "SAM")):
            return Install.from_hives_dir(root)
        raise SystemExit("no Windows installation or hive files found at %r" % root)

    installs = find_installs()
    if not installs:
        raise SystemExit("no Windows installation found")
    if len(installs) > 1:
        raise SystemExit(
            "multiple installations found (%s); re-run with --root to pick one"
            % ", ".join(i.root for i in installs)
        )
    return installs[0]


def _print_users(install: Install) -> int:
    sam = load_hive(install.sam_path, writable=False)
    software = None
    if os.path.isfile(install.software_path):
        software = load_hive(install.software_path, writable=False)
    try:
        users = list_users(sam, software)
    finally:
        sam.close()
        if software is not None:
            software.close()

    if not users:
        print("No local accounts found.")
        return 0

    hdr = "%-8s %-24s %-6s %-12s %-12s %s" % (
        "RID", "Username", "Admin", "Status", "Failed", "MSA"
    )
    print(hdr)
    print("-" * len(hdr))
    for u in users:
        status = []
        if u.disabled:
            status.append("Disabled")
        if u.locked:
            status.append("Locked")
        if not status:
            status.append("Enabled")
        print(
            "%-8d %-24s %-6s %-12s %-12d %s"
            % (
                u.rid,
                u.name,
                "yes" if u.is_admin else "no",
                ",".join(status),
                u.failedcnt,
                "yes" if u.msa_linked else "no",
            )
        )
    return 0


def _resolve_password(args, allow_default_blank: bool = False) -> str:
    """Resolve the password from --password/--blank, enforcing that blanking is
    explicit."""
    pw = getattr(args, "password", None)
    blank = getattr(args, "blank", False)
    if blank and pw not in (None, ""):
        raise SystemExit("--blank and --password are mutually exclusive")
    if blank:
        return ""
    if pw not in (None, ""):
        return pw
    if allow_default_blank:
        return ""
    raise SystemExit("specify --password or --blank")


def _dry_run(install: Install, kind: str, user: str) -> int:
    """Resolve the user read-only and print the planned change (M11)."""
    from . import sam as sam_mod
    sam = load_hive(install.sam_path, writable=False)
    try:
        u = sam_mod.find_user(sam, user)
    finally:
        sam.close()
    if u is None:
        print("ERROR: user %r not found" % user, file=sys.stderr)
        return 1
    print("[dry-run] %s %s (RID %d) on %s" % (kind, u.name, u.rid, install.root))
    return 0


def _run_action(kind: str, install: Install, user: str,
                password: Optional[str], dry_run: bool,
                force: bool = False) -> int:
    from . import actions

    if dry_run:
        return _dry_run(install, kind, user)

    if kind == "reset":
        result = actions.reset_password(install, user, password)
    elif kind == "unlock":
        result = actions.unlock_account(install, user)
    elif kind == "enable":
        result = actions.set_account_enabled(install, user, True)
    elif kind == "disable":
        result = actions.set_account_enabled(install, user, False)
    elif kind == "promote":
        result = actions.promote_account(install, user)
    elif kind == "convert":
        result = actions.convert_account(install, user, password, force=force)
    elif kind == "create-admin":
        result = actions.create_admin(install, user, password or "")
    else:
        raise SystemExit("unknown action %r" % kind)

    if result.ok:
        print(result)
        return 0
    print("ERROR: %s" % result, file=sys.stderr)
    return 1


def build_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(
        prog="winrescue",
        description="Offline Windows account recovery (WinPE).",
    )
    p.add_argument("--version", action="version", version="WinRescue " + __version__)

    sub = p.add_subparsers(dest="command")

    def add_root(sp):
        sp.add_argument("--root", help="Windows install root (e.g. D:\\) or a dir containing hive files")
        sp.add_argument("--dry-run", action="store_true", help="show what would happen without writing")

    def add_user(sp, required=True):
        sp.add_argument("--user", required=required, help="username or RID (decimal or 0x hex)")

    def add_password(sp, required_group=True):
        sp.add_argument("--password", default="", help="new password")
        sp.add_argument("--blank", action="store_true", help="set a blank password")

    sp_list = sub.add_parser("list", help="list local accounts")
    add_root(sp_list)

    sp_reset = sub.add_parser("reset", help="reset/blank a password")
    add_root(sp_reset)
    add_user(sp_reset)
    add_password(sp_reset)

    sp_unlock = sub.add_parser("unlock", help="clear lockout")
    add_root(sp_unlock)
    add_user(sp_unlock)

    sp_enable = sub.add_parser("enable", help="enable an account")
    add_root(sp_enable)
    add_user(sp_enable)

    sp_disable = sub.add_parser("disable", help="disable an account")
    add_root(sp_disable)
    add_user(sp_disable)

    sp_promote = sub.add_parser("promote", help="promote to Administrators")
    add_root(sp_promote)
    add_user(sp_promote)

    sp_convert = sub.add_parser("convert", help="convert MSA login to local")
    add_root(sp_convert)
    add_user(sp_convert)
    sp_convert.add_argument("--password", default="", help="new local password (empty = blank)")
    sp_convert.add_argument("--blank", action="store_true", help="set a blank local password")
    sp_convert.add_argument("--force", action="store_true",
                            help="convert even if the account is not detected as MSA-linked")

    sp_create = sub.add_parser("create-admin", help="create a local admin account")
    add_root(sp_create)
    sp_create.add_argument("--user", required=True, help="new username")
    add_password(sp_create)

    sp_backup = sub.add_parser("backup", help="back up hives")
    add_root(sp_backup)

    sp_restore = sub.add_parser("restore", help="restore hives from a backup")
    add_root(sp_restore)
    sp_restore.add_argument("--backup-dir", help="path to a WinRescueBackup-* directory (default: newest)")

    sub.add_parser("gui", help="launch the graphical interface")

    return p


def main(argv: Optional[list] = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)

    if args.command is None:
        if os.name == "nt":
            args.command = "gui"
        else:
            parser.print_help()
            return 0

    if args.command == "gui":
        from .gui import run_gui
        return run_gui()

    install = resolve_install(getattr(args, "root", None))

    if args.command == "list":
        return _print_users(install)

    if args.command == "backup":
        from . import actions
        if getattr(args, "dry_run", False):
            print("[dry-run] backup %s" % install.root)
            return 0
        result = actions.backup_now(install)
        if result.ok:
            print(result)
            return 0
        print("ERROR: %s" % result, file=sys.stderr)
        return 1

    if args.command == "restore":
        from . import actions
        backup_dir = getattr(args, "backup_dir", None)
        if not backup_dir:
            backups = list_backups(default_backup_root(install))
            if not backups:
                print("ERROR: no backups found under %r" % default_backup_root(install),
                      file=sys.stderr)
                return 1
            backup_dir = backups[0]
        if getattr(args, "dry_run", False):
            print("[dry-run] restore %s on %s" % (backup_dir, install.root))
            return 0
        result = actions.restore_backup(install, backup_dir)
        if result.ok:
            print(result)
            return 0
        print("ERROR: %s" % result, file=sys.stderr)
        return 1

    user = getattr(args, "user", None)
    if args.command in ("reset", "create-admin"):
        password = _resolve_password(args, allow_default_blank=False)
    elif args.command == "convert":
        password = _resolve_password(args, allow_default_blank=True)
    else:
        password = None
    force = getattr(args, "force", False)
    return _run_action(args.command, install, user, password,
                       getattr(args, "dry_run", False), force=force)


if __name__ == "__main__":
    sys.exit(main())
