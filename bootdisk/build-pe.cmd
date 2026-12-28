@echo off
rem build-pe.cmd: builds C:\PE\DiskToolsPE.iso from the ADK's WinPE. Run elevated on a Windows PC that has the ADK and its WinPE add-on. Inputs in C:\PEin (see the read me).
setlocal
set KIT=C:\Program Files (x86)\Windows Kits\10\Assessment and Deployment Kit
set OC=%KIT%\Windows Preinstallation Environment\amd64\WinPE_OCs
call "%KIT%\Deployment Tools\DandISetEnv.bat"
dism /Cleanup-Mountpoints >nul 2>&1
if exist C:\PE rmdir /s /q C:\PE
call copype amd64 C:\PE || exit /b 11
set WIM=C:\PE\media\sources\boot.wim
rem The Wi-Fi service only ships inside Windows' recovery image, so that is the base (same build as this ADK).
copy /y C:\PEin\Winre.wim %WIM% >nul || exit /b 13
set M=C:\PE\mount
dism /Mount-Image /ImageFile:%WIM% /Index:1 /MountDir:%M% || exit /b 12
for %%p in (WinPE-WMI WinPE-NetFx WinPE-Scripting WinPE-StorageWMI WinPE-EnhancedStorage WinPE-SecureStartup WinPE-FMAPI WinPE-WinReCfg WinPE-Dot3Svc WinPE-RNDIS) do (
  echo == %%p
  dism /Image:%M% /Add-Package /PackagePath:"%OC%\%%p.cab" /English | findstr /i "error successfully"
  if exist "%OC%\en-us\%%p_en-us.cab" dism /Image:%M% /Add-Package /PackagePath:"%OC%\en-us\%%p_en-us.cab" /English | findstr /i "error"
)
echo == wifi drivers
if exist C:\PEin\Drivers\WiFi dism /Image:%M% /Add-Driver /Driver:C:\PEin\Drivers\WiFi /Recurse /English | findstr /i "error Found successfully"
echo == storage drivers
if exist C:\PEin\Drivers\Storage dism /Image:%M% /Add-Driver /Driver:C:\PEin\Drivers\Storage /Recurse /English | findstr /i "error Found successfully"
dism /Image:%M% /Set-ScratchSpace:512 /English | findstr /i "error successfully"
xcopy /e /i /q /y C:\PEin\DiskTools %M%\DiskTools >nul
if exist C:\PEin\WinRescue xcopy /e /i /q /y C:\PEin\WinRescue %M%\WinRescue >nul
mkdir %M%\Tools
copy /y C:\PEin\menu.cmd %M%\Tools\menu.cmd >nul
copy /y C:\PEin\startnet.cmd %M%\Windows\System32\startnet.cmd >nul
rem The recovery image starts its own recovery screen; this makes it start the workshop menu instead.
(echo [LaunchApps]& echo %%SYSTEMROOT%%\System32\cmd.exe, /c %%SYSTEMROOT%%\System32\startnet.cmd) > %M%\Windows\System32\winpeshl.ini
dism /Unmount-Image /MountDir:%M% /Commit /English | findstr /i "error successfully"
if not exist C:\PEin\Drivers\Storage mkdir C:\PEin\Drivers\Storage
xcopy /e /i /q /y C:\PEin\Drivers C:\PE\media\Drivers >nul
call MakeWinPEMedia /ISO /F C:\PE C:\PE\DiskToolsPE.iso
dir C:\PE\DiskToolsPE.iso | findstr iso
