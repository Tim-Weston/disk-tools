# WinRescue — usage

WinRescue edits the **offline** registry of an installed Windows to recover
access. It runs from a portable folder (Windows PE or any Windows) with no
installation, no PowerShell, and no network access.

## Safety first

Before any write, WinRescue makes a timestamped backup (microsecond-resolution,
unique directory) of the affected hive files (`SAM`, `SECURITY`, `SOFTWARE`,
`SYSTEM`, `DEFAULT`, and any touched `NTUSER.DAT`) into
`WinRescueBackups\WinRescueBackup-<timestamp>\` under the Windows root (or
`X:\WinRescueBackups` when that is not writable). A `manifest.json` records
every copied file with a path *relative to the install root*, so a restore
works even when WinPE drive letters shift.

If an operation fails part-way through, WinRescue rolls back: it unloads the
hives and restores the files from the backup taken at the start of that
operation. Every hive is unloaded on exit, including on error.

## GUI

```
WinRescue.cmd
```

* Top: pick the detected installation (drive letters shift in WinPE — verify
  the edition/build label) and click **Refresh** to rescan.
* Table: Username, RID, Admin, Status (Enabled/Disabled/Locked), MSA.
* Buttons (destructive ones ask for confirmation):
  * **Reset Password…** — set a specific password or leave blank to remove it
    (show/hide toggle provided).
  * **Unlock** — clear the lockout flag and failed-login counter.
  * **Enable / Disable** — toggle the account's disabled flag.
  * **Promote to Admin** — append the account SID to the local Administrators
    alias (idempotent).
  * **Convert MSA to Local** — strip a Microsoft-account link, keeping the SID,
    profile path and `ProfileList` entry.
  * **Create Admin Account…** — create a new local administrator.
  * **Backup Now** / **Restore from Backup…**.

The whole UI is keyboard-navigable (Tab / Enter).

## CLI

```
python\python.exe -m winrescue list --root D:\
python\python.exe -m winrescue reset --root D:\ --user User --password 'NewPass'
python\python.exe -m winrescue reset --root D:\ --user User --blank
python\python.exe -m winrescue unlock    --root D:\ --user User
python\python.exe -m winrescue enable    --root D:\ --user User
python\python.exe -m winrescue disable   --root D:\ --user User
python\python.exe -m winrescue promote   --root D:\ --user User
python\python.exe -m winrescue convert   --root D:\ --user User --password 'NewPass'
python\python.exe -m winrescue create-admin --root D:\ --user newadmin --password 'X'
python\python.exe -m winrescue backup    --root D:\
python\python.exe -m winrescue restore   --root D:\ [--backup-dir DIR]
python\python.exe -m winrescue gui
```

`--user` accepts a username or a RID (decimal, or `0x` hex). Blank passwords
must be requested explicitly with `--blank`; `reset`/`create-admin` require
either `--password` or `--blank`. `convert` refuses (unless `--force`) when the
account is not detected as Microsoft-account linked. `--dry-run` resolves the
user read-only and prints the planned change (non-zero on unknown user).
`--root` may be a Windows install root (`D:\`) or, for tests, a directory that
directly contains the hive files; when several installs are found you must pick
one with `--root`.

Passwords on the command line are visible in the process list and shell
history — prefer the GUI, or use `--blank`.

The CLI exits non-zero on error and prints clear messages.

## Notes / caveats

* **DPAPI:** setting a new NT hash invalidates the user's DPAPI masterkeys, so
  per-user DPAPI-protected secrets (Credential Manager blobs, Chromium/Edge
  cookies, some certs) stop decrypting unless the old password is known.
  Files and profile content are unaffected.
* **BitLocker:** a BitLocker-locked volume cannot be read; the app reports it
  and will not proceed. Unlock the volume first (e.g. `manage-bde -unlock`).
* **Hives must be unloaded** before reboot; WinRescue always unloads on exit,
  including on error.
