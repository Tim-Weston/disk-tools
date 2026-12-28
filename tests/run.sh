#!/bin/sh
set -e
cd "$(dirname "$0")/.."
mkdir -p build
rm -f build/vhd-test.vhd build/vhd-test.vhd.raw
docker run --rm -u "$(id -u):$(id -g)" -e VHD_TEST_OUT=/w/build/vhd-test.vhd -v "$PWD":/w -w /w mono:6.12 sh -c 'mcs -nologo -r:System.Management.dll -r:System.Web.Extensions.dll -r:System.Windows.Forms.dll -r:System.Drawing.dll -out:build/PlanTests.exe src/Disks.cs src/Plan.cs src/RescueMap.cs src/Raw.cs src/NtfsScan.cs src/VhdFile.cs src/Drivers.cs src/BitLocker.cs src/Run.cs src/NetworkForm.cs src/Ui.cs tests/PlanTests.cs && mono build/PlanTests.exe'
# The VHD the tests wrote must satisfy another program's reader: qemu's.
qemu-img info -f vpc build/vhd-test.vhd >/dev/null && qemu-img compare -f vpc -F raw build/vhd-test.vhd build/vhd-test.vhd.raw && echo "ok   vhd: qemu-img accepts the file and reads the same bytes"
mkdir -p build
rm -f build/vhd-test.vhd build/vhd-test.vhd.raw
