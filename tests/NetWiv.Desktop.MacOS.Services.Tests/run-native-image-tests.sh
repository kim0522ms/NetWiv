#!/bin/sh
set -eu
test "$(uname -sm)" = 'Darwin arm64' || { echo 'UNAVAILABLE: native image tests require macOS arm64'; exit 2; }
root=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
output=$(mktemp -d "${TMPDIR:-/tmp}/netwiv-image-tests.XXXXXXXX")
trap 'rm -rf "$output"' EXIT HUP INT TERM
xcrun clang -arch arm64 -mmacosx-version-min=12.0 -fobjc-arc -fblocks -Wall -Wextra -Werror \
  -framework AppKit -framework WebKit -framework Network -framework Carbon -framework UserNotifications -framework UniformTypeIdentifiers \
  -framework CoreFoundation -framework AudioToolbox \
  "$root/tests/NetWiv.Desktop.MacOS.Services.Tests/native-images.m" \
  "$root/native/netwiv-apple/netwiv_apple.m" -o "$output/images"
"$output/images"
