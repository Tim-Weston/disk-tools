#!/bin/sh
# Downloads the official wimlib build for 64-bit Windows, checks it, and unpacks what Disk Tools needs into build/wimlib.
# wimlib is by Eric Biggers, GNU GPL version 3 or later: its COPYING files are unpacked beside it and must stay with it.
set -e
cd "$(dirname "$0")"
URL=https://wimlib.net/downloads/wimlib-1.14.5-windows-x86_64-bin.zip
SUM=2f446d6fa3866582175f1a22a7be198eeee0aec7aba5b4e04ad25c99eae2d265
mkdir -p build/wimlib
curl -fL -o build/wimlib.zip "$URL"
echo "$SUM  build/wimlib.zip" | sha256sum -c -
unzip -o -j build/wimlib.zip wimlib-imagex.exe libwim-15.dll 'COPYING*' -d build/wimlib
rm build/wimlib.zip
ls -l build/wimlib
