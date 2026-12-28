#!/bin/sh
# Builds build/DiskTools.exe (a .NET Framework program for Windows 10/11) with the Mono C# compiler in Docker.
set -e
cd "$(dirname "$0")"
mkdir -p build
docker run --rm -u "$(id -u):$(id -g)" -v "$PWD":/w -w /w mono:6.12 mcs -nologo -sdk:4.8-api -warn:4 -target:winexe -platform:anycpu \
  -r:System.Management.dll -r:System.Windows.Forms.dll -r:System.Drawing.dll -r:System.Web.Extensions.dll \
  -out:build/DiskTools.exe src/*.cs
ls -l build/DiskTools.exe
