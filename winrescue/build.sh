#!/usr/bin/env bash
#
# Build a portable WinRescue folder for Windows PE.
#
# Assembles:  dist/WinRescue/
#   python/          portable Python 3.12 (with Tcl/Tk) from
#                    astral-sh/python-build-standalone
#   winrescue/       the WinRescue package
#   WinRescue.cmd    launcher (python\python.exe -m winrescue gui)
#
# The embeddable Python zip does NOT ship tkinter, so we use the
# python-build-standalone "install_only" tarball which includes a full
# stdlib (tkinter included).
#
# Usage:
#   ./build.sh                 # download latest 3.12 build and assemble
#   PY_ARCHIVE=/path/x.tar.gz ./build.sh   # use a pre-downloaded archive
#
set -euo pipefail

HERE="$(cd "$(dirname "$0")" && pwd)"
DIST="$HERE/dist/WinRescue"
ARCH="x86_64-pc-windows-msvc"

# ---------------------------------------------------------------------------
# Resolve the portable Python archive URL.
# ---------------------------------------------------------------------------
if [[ -n "${PY_ARCHIVE:-}" ]]; then
  ARCHIVE="$PY_ARCHIVE"
  echo "Using pre-downloaded archive: $ARCHIVE"
else
  echo "Discovering latest python-build-standalone 3.12 (${ARCH}) release..."
  # Query the GitHub API, following pagination (the latest release can carry
  # more than the first page of 30 assets), and pick the install_only asset.
  ASSET_URL="$(python3 - <<'PY'
import json, urllib.request

UA = {"User-Agent": "winrescue-build"}
API = "https://api.github.com/repos/astral-sh/python-build-standalone/releases/latest"

def fetch(url):
    req = urllib.request.Request(url, headers=UA)
    with urllib.request.urlopen(req) as r:
        return json.load(r), r.headers

rel, _ = fetch(API)

assets = []
url = rel.get("assets_url")
while url:
    sep = "&" if "?" in url else "?"
    page, headers = fetch(url + sep + "per_page=100")
    assets.extend(page)
    # Follow the Link: <...>; rel="next" header when present.
    link = headers.get("Link")
    url = None
    if link:
        for part in link.split(","):
            if 'rel="next"' in part:
                url = part.split(";")[0].strip().strip("<>")
                break

for a in assets:
    n = a["name"]
    if (n.startswith("cpython-3.12.")
            and n.endswith("-install_only.tar.gz")
            and "-x86_64-pc-windows-msvc-" in n):
        print(a["browser_download_url"])
        break
else:
    raise SystemExit("no matching asset found")
PY
)"
  if [[ -z "$ASSET_URL" ]]; then
    echo "ERROR: could not resolve a portable Python asset URL." >&2
    echo "Set PY_ARCHIVE to a pre-downloaded cpython-3.12.*-x86_64-pc-windows-msvc-install_only.tar.gz" >&2
    echo "or fetch one from: https://github.com/astral-sh/python-build-standalone/releases" >&2
    exit 1
  fi
  ARCHIVE="$HERE/dist/.download/$(basename "$ASSET_URL")"
  mkdir -p "$(dirname "$ARCHIVE")"
  echo "Downloading $ASSET_URL"
  curl -fL --retry 3 -o "$ARCHIVE" "$ASSET_URL"
fi

# ---------------------------------------------------------------------------
# Assemble the folder.
# ---------------------------------------------------------------------------
rm -rf "$DIST"
mkdir -p "$DIST"

echo "Extracting portable Python..."
mkdir -p "$DIST/python"
tar -xzf "$ARCHIVE" -C "$DIST/python" --strip-components=1

echo "Copying WinRescue package..."
cp -r "$HERE/winrescue" "$DIST/winrescue"
# Strip Python bytecode caches so the bundle stays clean.
find "$DIST/winrescue" -name '__pycache__' -type d -prune -exec rm -rf {} + 2>/dev/null || true

echo "Writing launcher..."
cat > "$DIST/WinRescue.cmd" <<'EOF'
@echo off
rem WinRescue launcher for Windows PE
cd /d "%~dp0"
"%~dp0python\python.exe" -m winrescue gui
if errorlevel 1 (
  echo.
  echo WinRescue exited with an error. Press any key to close...
  pause >nul
)
EOF

echo
echo "Built: $DIST"
echo "  - copy the whole folder onto the PE media and run WinRescue.cmd"
echo "  - or:  python\python.exe -m winrescue --help   for the CLI"
