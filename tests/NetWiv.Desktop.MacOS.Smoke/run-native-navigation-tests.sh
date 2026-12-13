#!/bin/sh
set -eu
test "$(uname -sm)" = 'Darwin arm64' || { echo 'UNAVAILABLE: native navigation tests require macOS arm64'; exit 2; }
source_dir=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
test_dir=$(mktemp -d "${TMPDIR:-/tmp}/netwiv-navigation.XXXXXXXX")
trap 'rm -rf "$test_dir"' EXIT HUP INT TERM
clang -arch arm64 -mmacosx-version-min=12.0 -fobjc-arc -fblocks -Wall -Wextra -Werror \
  "$source_dir/native-navigation.m" -framework AppKit -framework WebKit -framework Network -framework CoreGraphics -o "$test_dir/navigation"
"$test_dir/navigation"
