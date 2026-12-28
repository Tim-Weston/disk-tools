@echo off
title Disk Tools boot disk - new and not heavily tested
:menu
cls
echo.
echo   DISK TOOLS BOOT DISK   (new and not heavily tested: have a backup)
echo   ==================================================================
echo.
echo    1  Disk Tools    clone, image, restore, rescue, fix start-up, MBR to GPT, BitLocker,
echo                     load a driver, Wi-Fi and network folders
if exist X:\WinRescue\WinRescue.cmd echo    2  WinRescue     reset a Windows password, unlock an account, Microsoft account to local
if not exist X:\WinRescue\WinRescue.cmd echo    2  Password tool: none on this disk
echo    3  Command prompt
echo    4  Restart the PC
echo    5  Turn the PC off
echo.
echo   Both tools can be open at once: come back to this window (Alt+Tab) to start the other.
echo.
if defined MEDIA (echo   Drivers folder: %MEDIA%\Drivers) else (echo   Drivers folder: not found - plug the USB back in for Load a driver)
echo.
set PICK=
set /p PICK=  Type a number and press Enter: 
rem A newer Disk Tools copied onto the USB (\DiskTools) is used instead of the one built in, so an update needs no rebuild.
set DT=X:\DiskTools\DiskTools.exe
if defined MEDIA if exist %MEDIA%\DiskTools\DiskTools.exe set DT=%MEDIA%\DiskTools\DiskTools.exe
if "%PICK%"=="1" start "" %DT%
if "%PICK%"=="2" if exist X:\WinRescue\WinRescue.cmd start "" /wait X:\DiskTools\DiskTools.exe list
if "%PICK%"=="2" if exist X:\WinRescue\WinRescue.cmd start "WinRescue" /min cmd /c X:\WinRescue\WinRescue.cmd
if "%PICK%"=="3" start "Command prompt - type exit to go back" /wait cmd.exe /k cd /d X:\
if "%PICK%"=="4" wpeutil reboot
if "%PICK%"=="5" wpeutil shutdown
goto menu
