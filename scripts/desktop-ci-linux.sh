#!/usr/bin/env bash
set -euo pipefail

# The managed integration tests also register desktop entries and MIME types.
packages=(clang zlib1g-dev desktop-file-utils shared-mime-info)
if [[ $1 == managed ]]; then
  packages+=(libsqlite3-dev)
else
  packages+=(libgtk-3-0t64 libwebkit2gtk-4.1-0 libayatana-appindicator3-1
             xvfb xauth dbus-x11 xfwm4 x11-utils libxcb-keysyms1 libxtst6)
fi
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
