#!/usr/bin/env bash
#
# build-ovpn.sh - build the shared Go OpenVPN core (ovpn-core/) for every
# Android ABI the app packages, into:
#
#   Android/app/src/main/jniLibs/<abi>/libovpn.so
#
# Requires Go 1.21+ and the Android NDK (ANDROID_NDK_HOME / ANDROID_NDK_ROOT,
# or the SDK's ndk/<pinned version>). The NDK version is the same one Gradle
# uses (29.0.14206865) and can be overridden with ANDROID_NDK_HOME.
#
set -euo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd -- "$SCRIPT_DIR/.." && pwd)"
CORE_DIR="$REPO_ROOT/ovpn-core"
OUT_BASE="$SCRIPT_DIR/app/src/main/jniLibs"

NDK="${ANDROID_NDK_HOME:-${ANDROID_NDK_ROOT:-}}"
if [ -z "$NDK" ]; then
  for candidate in \
    "${ANDROID_HOME:-}/ndk/29.0.14206865" \
    "${ANDROID_SDK_ROOT:-}/ndk/29.0.14206865" \
    "$HOME/Android/Sdk/ndk/29.0.14206865"
  do
    if [ -d "$candidate" ]; then NDK="$candidate"; break; fi
  done
fi
[ -n "$NDK" ] && [ -d "$NDK" ] || { echo "build-ovpn: Android NDK not found (set ANDROID_NDK_HOME)" >&2; exit 1; }

TOOLCHAIN="$NDK/toolchains/llvm/prebuilt"
HOST_TAG="$(ls "$TOOLCHAIN" | head -1)"
BIN="$TOOLCHAIN/$HOST_TAG/bin"
[ -d "$BIN" ] || { echo "build-ovpn: NDK toolchain not found at $BIN" >&2; exit 1; }

GO="${GO:-go}"
command -v "$GO" >/dev/null 2>&1 || { echo "build-ovpn: Go not found" >&2; exit 1; }

API=24

build_abi() {
  local abi="$1" goarch="$2" cc="$3"
  local out="$OUT_BASE/$abi"
  mkdir -p "$out"
  echo "[build-ovpn] $abi ($goarch)"
  (
    cd "$CORE_DIR"
    CGO_ENABLED=1 GOOS=android GOARCH="$goarch" \
      CC="$BIN/$cc" \
      CGO_CFLAGS="-O2 -fPIC -D__ANDROID_API__=$API" \
      CGO_LDFLAGS="-Wl,-z,max-page-size=16384 -Wl,-z,common-page-size=16384" \
      "$GO" build -trimpath -buildmode=c-shared \
        -ldflags "-s -w -extldflags=-Wl,-z,max-page-size=16384" \
        -o "$out/libovpn.so" ./libovpn
  )
  rm -f "$out/libovpn.h"
}

build_abi arm64-v8a   arm64 "aarch64-linux-android${API}-clang"
build_abi armeabi-v7a arm   "armv7a-linux-androideabi${API}-clang"
build_abi x86_64      amd64 "x86_64-linux-android${API}-clang"

echo "[build-ovpn] done"
