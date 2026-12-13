#!/bin/sh
set -eu
# Maintainer-only native build. NuGet consumers use the packaged arm64 asset.
root=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
output=${1:-"$root/runtimes/osx-arm64/native"}
mkdir -p "$output"
build_shim() {
  name=$1
  shift
  xcrun clang -arch arm64 -mmacosx-version-min=12.0 -fobjc-arc -fblocks \
    -Wall -Wextra -Werror -dynamiclib -framework AppKit -framework WebKit -framework Network \
    -framework CoreFoundation -framework Carbon -framework UserNotifications \
    -framework UniformTypeIdentifiers -framework AudioToolbox -install_name "@rpath/lib$name-apple.dylib" \
    "$@" "$root/netwiv_apple.m" "$root/netwiv_apple_services.m" -o "$output/lib$name-apple.dylib"
}
build_shim netwiv
build_shim desktop -DNW_WHITE_LABEL
