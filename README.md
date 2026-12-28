# Disk Tools

A free Windows tool for a repair bench: clone a Windows disk to a new one, save and restore images, copy what can
be read off a failing disk, fix a PC that will not start, and manage BitLocker. It runs inside Windows 10 or 11, or
from a Windows PE boot USB you build yourself with the scripts in `bootdisk/`.

The boot USB can also carry **WinRescue**, in `winrescue/`: reset a Windows password, unlock an account, or turn a
Microsoft-account sign-in into a local one. It has its own [read me and warnings](winrescue/README.md).

> ## Warning: new and not heavily tested
>
> - This is version 0.1, written in December 2026. **Treat it as experimental.**
> - **It wipes disks.** Clone, Restore and Convert erase the disk you pick as the target.
> - Almost all testing so far was on **virtual machines**. On real hardware it has only been started once from
>   USB on one laptop, where it listed the disks. No real customer job has been done with it yet.
> - Several parts have **never been tried at all** (see "What has been tested" below).
> - Have a backup you have checked before you point it at a disk that matters. Unplug disks that are not part
>   of the job. Read what each screen says it will do.
> - **No warranty.** See [LICENSE](LICENSE). You use it at your own risk.
>
> Bug reports are welcome. Please say what the PC and disks were and attach the report the program shows at the end.

## What it does

| Job | What happens |
| --- | --- |
| Clone | Copies a Windows disk to another disk, bigger or smaller, and makes the copy bootable. The source is only read. |
| Save an image | Saves the Windows partition as a `.wim` plus the recovery partition into a folder (external disk or network share). |
| Restore an image | Wipes a disk and puts a saved image back, bootable. |
| Health check | SMART, Windows' error log and timed test reads, judged good / caution / failing. A failing disk is refused for Clone and sent to Rescue. |
| Rescue | For a failing disk: copies the readable parts first (file system and user files before the rest), with a time limit on every read, a map file so it can stop and resume, and a list of damaged files. Output is a mountable `.vhd` or another disk. |
| Fix start-up | Backs up and rebuilds the boot files (UEFI or legacy BIOS). |
| Move to a different PC | Readies an installed Windows for different hardware: storage drivers switched on, extra drivers injected. |
| MBR to GPT | Converts a legacy-BIOS disk for UEFI start-up. |
| BitLocker | Shows status; unlock, show or save recovery keys, suspend, resume, lock, turn off, turn on. |
| On the boot disk | Load a storage or Wi-Fi driver, join Wi-Fi, connect a network share. |

Safety rules built in:

- The disk Windows is running from, and the boot USB, are never offered as a target.
- Wiping jobs need the word `yes` typed in the window. From the command line they need the last four characters of
  the target disk's serial number.
- The source disk is never written to. A clone from a running Windows reads from a snapshot.
- It refuses to clone a Windows that is waiting for a restart to finish updates.

Every job is also a command (`DiskTools.exe list`, `check-clone 0 1`, `clone 0 1 --confirm ABCD`, and so on) that
prints JSON. Any unknown command, for example `DiskTools.exe help 2>&1 | more`, prints the list. The program is a
window program, so a console only shows its output when it is piped like that.

## What has been tested

All on QEMU virtual machines running Windows 11 unless it says otherwise.

**Seen working**

- Clone to a bigger disk and to a smaller disk; the copies start, `chkdsk` is clean, and the recovery
  environment works again after `reagentc /enable`. One copy was also started with Secure Boot on.
- Clone to a legacy BIOS (MBR) layout, MBR to GPT by clone and in place.
- Save an image, restore it, start the restored disk.
- Rescue with simulated bad areas and with the disk unplugged mid-copy; a clone made from the rescued `.vhd` starts.
- Fix start-up on UEFI and on MBR after the boot files were deleted by hand.
- Move to a different PC, once.
- BitLocker on a data drive (turn on, keys, suspend, resume, lock, unlock, turn off).
- From the boot disk: clone, twice; the copy starts.
- Window layout at 800 x 600 and at a forced 125 % scale.
- WinRescue: see [its read me](winrescue/README.md). In short, one virtual machine, and signing in with a newly
  set password was never confirmed.

**Not tested**

- **Any real job on real hardware.**
- **A disk that is really failing.** The rescue copier has only met simulated faults.
- BitLocker on the Windows drive, with a TPM or with a password.
- Any Wi-Fi card, joining Wi-Fi, or connecting a network share from the boot disk.
- Image, restore, rescue, fix start-up, convert and BitLocker *from the boot disk*.
- Secure Boot with the boot disk.
- Windows 10, Windows on ARM, dual-boot PCs, dynamic disks, Storage Spaces, ReFS, 4K-native disks.
- A real high-resolution screen.
- Building with anything except Mono's `mcs` (below).

**Known gaps**

- After a clone or restore, run `reagentc /enable` as administrator on first start from the new disk.
- A copy of a BitLocker-protected Windows is **not encrypted**. Turn BitLocker on again afterwards.
- Only standard layouts are handled: one Windows partition, with its EFI or System Reserved and recovery partitions.
  Other data partitions on the source disk are not copied.
- English only.

## Build

The program is one .NET Framework 4.8 executable (WinForms, C#), which Windows 10 and 11 already have the runtime for.
It is built on Linux with Mono's compiler in Docker:

```sh
./build.sh          # writes build/DiskTools.exe
./get-wimlib.sh     # downloads wimlib 1.14.5 from wimlib.net, checks its SHA-256, unpacks it to build/wimlib
sh tests/run.sh     # rule tests under Mono; needs qemu-img for the VHD check
```

Copy the `build` folder's `DiskTools.exe` and `wimlib` folder to the PC together and run `DiskTools.exe`. It asks
for administrator rights.

No prebuilt download is offered yet.

## Boot disk

`bootdisk/` holds the scripts that build a Windows PE boot ISO around Disk Tools. You need a Windows PC, Microsoft's
ADK with the WinPE add-on, and a Windows recovery image of the same build. See [bootdisk/README.md](bootdisk/README.md).
No ISO is published here: Windows PE and the makers' drivers are not ours to hand out.

## WinRescue

The password tool for the boot disk. Build it with `winrescue/build.sh`; see [winrescue/README.md](winrescue/README.md).
**Only use it on a PC you own or have the owner's permission to work on.**

## Licence and credits

Disk Tools and WinRescue are under the MIT licence: see [LICENSE](LICENSE).

File-level copying and images use [wimlib](https://wimlib.net/) by Eric Biggers, run as a separate program
(`wimlib-imagex.exe`). wimlib is not part of this repository; `get-wimlib.sh` downloads the official build. wimlib is
under the GNU GPL version 3 or later: if you pass on a folder that contains it, keep its `COPYING` files with it
and follow that licence.

WinRescue's build downloads a portable Python from
[python-build-standalone](https://github.com/astral-sh/python-build-standalone); it is not part of this repository.

Windows, Windows PE and BitLocker are Microsoft's. This project is not connected with Microsoft.
