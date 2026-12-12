#!/bin/sh
set -eu
root=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
output=${1:-"$root/runtimes/osx-arm64/native"}
mkdir -p "$output"
xcrun clang -arch arm64 -mmacosx-version-min=14.0 -fobjc-arc -fblocks \
  -Wall -Wextra -Werror -dynamiclib -framework AppKit -framework WebKit \
  -install_name @rpath/libnetwiv-benchmark-apple.dylib \
  "$root/benchmark_apple.m" -o "$output/libnetwiv-benchmark-apple.dylib"
