#!/usr/bin/env bash
# Build Palera1nWin-hardened openra1n.exe (mineek tree + Windows patches).
set -euo pipefail

ROOT="/mnt/e/Work/Palera1n-Windows"
USB="${USB_ROOT:-/tmp/libusb-win}"
SRC="${OPENRA1N_SRC:-$ROOT/vendor/openra1n}"
OUT="$ROOT/dist/openra1n-win"
PATCH="$ROOT/build/patch-openra1n-win-hardened.py"
PAL_PONGO="${PALERA1N_PONGO:-/home/sahil/pln/palera1n/src/resources/Pongo.bin}"

if [ ! -f "$USB/MinGW64/static/libusb-1.0.a" ]; then
  echo "libusb missing at $USB - extract libusb-1.0.27.7z there first"
  exit 1
fi
if [ ! -d "$SRC" ] || [ ! -f "$SRC/openra1n.c" ]; then
  echo "Missing vendored openra1n at $SRC (git clone mineek/openra1n)"
  exit 1
fi

mkdir -p "$USB/include/libusb-1.0"
if [ -f "$USB/include/libusb.h" ] && [ ! -f "$USB/include/libusb-1.0/libusb.h" ]; then
  cp -f "$USB/include/libusb.h" "$USB/include/libusb-1.0/libusb.h"
fi

# Reset stock sources then apply our Windows fork patches (idempotent).
if [ -d "$SRC/.git" ]; then
  git -C "$SRC" -c safe.directory="$SRC" checkout -- openra1n.c payloads/Pongo.bin 2>/dev/null || true
fi
python3 "$PATCH" "$SRC/openra1n.c"

if [ ! -f "$PAL_PONGO" ]; then
  echo "Missing palera1n Pongo.bin at $PAL_PONGO"
  exit 1
fi
PAL_VER=$(strings "$PAL_PONGO" | grep -m1 'pongoOS-' || true)
echo "Using palera1n Pongo: $PAL_VER"
cp -f "$PAL_PONGO" "$SRC/payloads/Pongo.bin"
PBYTES=$(wc -c < "$SRC/payloads/Pongo.bin")
echo "Replaced openra1n payloads/Pongo.bin ($PBYTES bytes)"

mkdir -p "$SRC/include/payloads"
(
  cd "$SRC"
  for file in payloads/*; do
    xxd -i "$file" > "include/$file.h"
  done
)

CC=x86_64-w64-mingw32-gcc
CFLAGS="-I${SRC}/include -I${USB}/include -Wall -Wno-pointer-sign -Os -DHAVE_LIBUSB -D__USE_MINGW_ANSI_STDIO=1"
LDFLAGS="-L${USB}/MinGW64/static -lusb-1.0 -static-libgcc"

echo " CC openra1n.exe (Palera1nWin hardened)"
( cd "$SRC" && $CC $CFLAGS openra1n.c lz4/lz4.c lz4/lz4hc.c $LDFLAGS -o openra1n-patched.exe )
x86_64-w64-mingw32-strip "$SRC/openra1n-patched.exe" || true
mkdir -p "$OUT"
cp -f "$SRC/openra1n-patched.exe" "$OUT/openra1n.exe"
# Ship libusbK.dll beside openra1n so libusb can talk to libusbK.sys devices.
LIBK_DLL="$ROOT/dist/native/libusbK/libusbK-3.1.0.0-bin/bin/dll/amd64/libusbK.dll"
if [ -f "$LIBK_DLL" ]; then
  cp -f "$LIBK_DLL" "$OUT/libusbK.dll"
  echo "Bundled libusbK.dll next to openra1n.exe"
fi
ls -la "$OUT/openra1n.exe"
file "$OUT/openra1n.exe"
echo -n "Embedded: "
strings "$OUT/openra1n.exe" | grep -m1 'pongoOS-' || true
echo -n "Banner: "
strings "$OUT/openra1n.exe" | grep -m1 'Palera1nWin' || true
echo BUILD_DONE
