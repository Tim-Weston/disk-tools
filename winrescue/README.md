# WinRescue

Gets you back into a Windows PC you are locked out of, by editing its account database while Windows is not running.
It runs from the boot disk (Windows PE). Python with a small window, standard library only.

> ## Warning: new and not heavily tested
>
> - Version 1.0.0, written in December 2026. **Treat it as experimental.**
> - It **writes to the Windows registry files** (SAM, SOFTWARE and others) of the installed Windows. It backs them
>   up first, every time, and can restore them, but a bad write could still leave a PC that will not sign in.
> - It has only been tested on **one Windows 11 virtual machine**. It has not been used on a real PC yet.
> - **Signing in with a newly set password was never confirmed.** The value written matched what Windows itself
>   writes for the same password, byte for byte, but the test machine never asked for a password at sign-in, so the
>   last step could not be checked. Removing a password (blank) was confirmed by signing in.
> - Converting a Microsoft account to a local account was only tried on an account made to *look* like a Microsoft
>   account, not on a real one.
> - After a password reset, things Windows protected with the old password stop opening: saved browser passwords
>   and cookies, Credential Manager entries, EFS-encrypted files, some certificates. Files in the profile are untouched.
> - A BitLocker-locked drive must be unlocked first (Disk Tools can do that with the recovery key).
> - **No warranty.** See the [LICENSE](../LICENSE). You use it at your own risk.
>
> **Only use it on a PC you own or have the owner's permission to work on.**

## What it does

- Lists the Windows installations it finds and their local accounts: administrator or not, disabled, locked out,
  linked to a Microsoft account.
- Reset a password, or remove it.
- Unlock an account, enable or disable it, make it an administrator.
- Turn a Microsoft-account sign-in into a local account, keeping the profile.
- Create a new local administrator.
- Back up and restore the registry files it touches.

Everything is also a command: see [docs/USAGE.md](docs/USAGE.md).

## Build

```sh
./build.sh        # downloads a portable Python 3.12 for Windows and writes dist/WinRescue
```

Copy `dist/WinRescue` to `C:\PEin\WinRescue` before running the boot disk build in `../bootdisk`. The boot menu
and Disk Tools' "Reset a password..." button then start it.

## Tests

```sh
python3 -m unittest discover -s . -p 'test_*.py'
```

The account tests need the registry files of a throwaway Windows (`SAM`, `SOFTWARE`, `SYSTEM`, `SECURITY`,
`DEFAULT`, and one `NTUSER.DAT` saved as `NTUSER_User.DAT`) in `tests/hives`, or in a folder named by
`WINRESCUE_TEST_HIVES`, plus the `hivex` Python module. They are skipped without them. No sample files are included:
they are parts of Windows and hold that machine's accounts.
