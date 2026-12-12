#!/usr/bin/env bash
set -euo pipefail
ulimit -c 0

if [[ ${1:-} != --session ]]; then
  if [[ $# == 0 ]]; then echo 'An owned Services test executable is required.' >&2; exit 2; fi
  fixture=$(mktemp -d)
  trap 'rm -rf -- "$fixture"' EXIT
  export NETWIV_TEST_INTERACTION_SESSION="$fixture"
  export XDG_CONFIG_HOME="$fixture/config" XDG_DATA_HOME="$fixture/data" XDG_CACHE_HOME="$fixture/cache" XDG_STATE_HOME="$fixture/state" XDG_RUNTIME_DIR="$fixture/runtime"
  mkdir -p "$XDG_CONFIG_HOME" "$XDG_DATA_HOME" "$XDG_CACHE_HOME" "$XDG_STATE_HOME" "$XDG_RUNTIME_DIR"
  chmod 700 "$fixture" "$XDG_RUNTIME_DIR"
  dbus-run-session -- xvfb-run -a -s '-screen 0 1280x800x24 -nolisten tcp -noreset' bash "$0" --session "$@"
  exit $?
fi
shift
unset SESSION_MANAGER DBUS_STARTER_ADDRESS DBUS_STARTER_BUS_TYPE
export GDK_BACKEND=x11 GDK_SCALE=1 NETWIV_TEST_OWNED_X11=1
export G_DEBUG=fatal-criticals WEBKIT_DISABLE_COMPOSITING_MODE=1
xfwm4 --compositor=off >/dev/null 2>&1 &
manager=$!
trap 'if jobs -pr | grep -qx "$manager"; then kill "$manager" 2>/dev/null || true; fi; wait "$manager" 2>/dev/null || true' EXIT
ready=false
for attempt in {1..100}; do
  if xprop -root _NET_SUPPORTING_WM_CHECK | grep -q 'window id'; then ready=true; break; fi
  kill -0 "$manager"
  sleep 0.1
done
if [[ $ready != true ]]; then echo 'The owned X11 manager did not become ready.' >&2; exit 1; fi
if [[ ${1:-} == --services ]]; then shift; "$@"; else "$@" --interaction; fi
