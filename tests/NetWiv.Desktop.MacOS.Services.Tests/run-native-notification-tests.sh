#!/bin/sh
set -eu
root=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
output=$(mktemp -d "${TMPDIR:-/tmp}/netwiv-notification-tests.XXXXXXXX")
trap 'rm -rf "$output"' EXIT HUP INT TERM
app="$output/NotificationTests.app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
cat > "$app/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict><key>CFBundleIdentifier</key><string>com.example.netwiv.notificationtests</string><key>CFBundleExecutable</key><string>NotificationTests</string><key>CFBundlePackageType</key><string>APPL</string></dict></plist>
PLIST
xcrun clang -arch arm64 -mmacosx-version-min=12.0 -fobjc-arc -fblocks -Wall -Wextra -Werror \
  -framework AppKit -framework WebKit -framework Network -framework Carbon -framework UserNotifications -framework UniformTypeIdentifiers \
  -framework CoreFoundation -framework AudioToolbox \
  "$root/tests/NetWiv.Desktop.MacOS.Services.Tests/native-notifications.m" \
  "$root/native/netwiv-apple/netwiv_apple.m" -o "$app/Contents/MacOS/NotificationTests"
"$app/Contents/MacOS/NotificationTests"
