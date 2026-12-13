#!/bin/sh
set -eu
root=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
output=$(mktemp -d "${TMPDIR:-/tmp}/netwiv-menu-tests.XXXXXXXX")
trap 'rm -rf "$output"' EXIT HUP INT TERM
app="$output/MenuTests.app"
mkdir -p "$app/Contents/MacOS"
cat > "$app/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict><key>CFBundleIdentifier</key><string>com.example.netwiv.menutests</string><key>CFBundleExecutable</key><string>MenuTests</string><key>CFBundlePackageType</key><string>APPL</string></dict></plist>
PLIST
xcrun clang -arch arm64 -mmacosx-version-min=12.0 -fobjc-arc -fblocks -Wall -Wextra -Werror \
  -framework AppKit -framework WebKit -framework Network -framework Carbon -framework UserNotifications \
  -framework UniformTypeIdentifiers -framework CoreFoundation -framework AudioToolbox \
  "$root/tests/NetWiv.Desktop.MacOS.Services.Tests/native-menus.m" -o "$app/Contents/MacOS/MenuTests"
"$app/Contents/MacOS/MenuTests" "$@"
