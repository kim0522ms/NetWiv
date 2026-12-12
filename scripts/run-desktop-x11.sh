#!/usr/bin/env bash
set -euo pipefail

if [[ ${1:-} != --session ]]; then
  exec dbus-run-session -- xvfb-run -a -s '-screen 0 1600x1200x24' bash "$0" --session "$@"
fi
shift
if [[ $# == 0 ]]; then
  echo 'A desktop test executable is required.' >&2
  exit 2
fi

export GDK_BACKEND=x11 GDK_SCALE=2 NETWIV_TEST_OWNED_X11=1
xfwm4 --compositor=off >&2 &
window_manager=$!
trap 'kill "$window_manager" 2>/dev/null || true; wait "$window_manager" 2>/dev/null || true' EXIT
ready=false
for attempt in {1..100}; do
  if xprop -root _NET_SUPPORTING_WM_CHECK | grep -q 'window id'; then
    ready=true
    break
  fi
  kill -0 "$window_manager"
  sleep 0.1
done
if [[ $ready != true ]]; then
  echo 'The owned X11 window manager did not become ready.' >&2
  exit 1
fi
"$@"
