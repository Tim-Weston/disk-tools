# Boot disk (Windows PE)

Builds a bootable ISO that starts a PC from USB without using its own Windows and shows a menu: Disk Tools, a command
prompt, restart, turn off, and WinRescue (the password tool) if you add it. Write the ISO to a USB stick of 8 GB or more with Rufus (GPT, UEFI).

> **Not heavily tested.** An ISO built this way has started virtual machines and one real laptop. Cloning from it
> worked on a virtual machine. No Wi-Fi card, network share or Secure Boot start has been tried. The scripts in this
> folder were tidied for publishing after the last test build and have not been run again since.

## What you need

- A Windows 10 or 11 PC, 64-bit, and an administrator command prompt.
- Microsoft's **Windows ADK** and its **Windows PE add-on** (free downloads from Microsoft; the same version of each).
- **`Winre.wim`**, Windows' own recovery image, from a Windows 11 of the same build as the ADK. It is inside
  `install.wim` on Windows installation media, under `Windows\System32\Recovery`. The plain WinPE that ships with the
  ADK has no Wi-Fi service; the recovery image has, which is why it is the base. Check that your Windows licence
  allows this use.
- `DiskTools.exe` and its `wimlib` folder, built as the main read me says.

## Lay out the inputs

```
C:\PEin\Winre.wim
C:\PEin\DiskTools\DiskTools.exe
C:\PEin\DiskTools\wimlib\...
C:\PEin\startnet.cmd            (from this folder)
C:\PEin\menu.cmd                (from this folder)
C:\PEin\WinRescue\...           (optional: the dist\WinRescue folder built in ..\winrescue)
C:\PEin\Drivers\Storage\...     (optional: unpacked .inf drivers, any folder depth)
C:\PEin\Drivers\WiFi\...        (optional)
```

Then run `build-pe.cmd` from an administrator command prompt. It deletes and remakes `C:\PE` and writes
`C:\PE\DiskToolsPE.iso`.

## Drivers

None are included: they belong to their makers. Put unpacked drivers (folders with `.inf` files, not installers)
under `Drivers\Storage` and `Drivers\WiFi`. They are built into the image and also copied to the stick's `\Drivers`
folder. Useful ones for a workshop are Intel RST / VMD, AMD RAID, and the Wi-Fi drivers from Intel, Realtek, MediaTek
and Qualcomm. A driver that is missing on the day can be unpacked into `\Drivers` on the stick and loaded with
"Load a driver..." in Disk Tools.

## Good to know

- Windows PE gives a PC's own partitions no drive letters. Disk Tools assigns them, in memory only, when it lists disks.
- A newer `DiskTools` folder copied to the root of the stick is used instead of the one built into the image.
- Menu item 2, and the "Reset a password..." button in Disk Tools, start WinRescue when `C:\PEin\WinRescue` was there at build time.
- After a clone or restore, run `reagentc /enable` as administrator on first start from the new disk.
