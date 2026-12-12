#!/usr/bin/env bash
set -euo pipefail

# GTK and WebKit are dynamically loaded. NativeAOT needs clang and zlib headers.
packages=(clang zlib1g-dev libgtk-3-0t64 libwebkit2gtk-4.1-0 libayatana-appindicator3-1
          xvfb xauth dbus-x11 xfwm4 x11-utils desktop-file-utils shared-mime-info)
if [[ $1 == feed ]]; then packages+=(build-essential); fi
missing=()
for package in "${packages[@]}"; do
  if [[ $(dpkg-query -W -f='${db:Status-Status}' "$package" 2>/dev/null || true) != installed ]]; then
    missing+=("$package")
  fi
done
if (( ${#missing[@]} )); then
  sudo apt-get update
  sudo apt-get install -y --no-install-recommends "${missing[@]}"
fi
