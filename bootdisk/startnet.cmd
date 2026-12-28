@echo off
wpeinit
rem Find the USB or CD this was started from (it holds \Drivers) and remember it.
set MEDIA=
for %%d in (C D E F G H I J K L M N O P Q R S T U V W Y Z) do if exist %%d:\Drivers\Storage set MEDIA=%%d:
rem Windows PE gives a PC's own partitions no drive letters; Disk Tools gives them (in memory only) so every tool on the disk finds Windows too.
start "" /wait X:\DiskTools\DiskTools.exe list
net start wlansvc >nul 2>&1
call X:\Tools\menu.cmd
