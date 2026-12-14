#!/usr/bin/env bash
set -euo pipefail
ulimit -c 0

if [[ ${1:-} != --session ]]; then
  if [[ $# == 0 ]]; then echo 'An owned Services test executable is required.' >&2; exit 2; fi
  fixture=$(mktemp -d)
  trap 'rm -rf -- "$fixture"' EXIT
  # Do not let GVfs mount a FUSE filesystem in the disposable session directory.
  export GIO_USE_VFS=local NETWIV_TEST_INTERACTION_SESSION="$fixture"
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
# Own xfconfd so it cannot recreate configuration files during fixture cleanup.
xfconfd=$(sed -n 's/^Exec=//p' /usr/share/dbus-1/services/org.xfce.Xfconf.service)
"$xfconfd" &
settings=$!
cleanup() {
  for pid in "${manager:-}" "$settings"; do
    [[ -n $pid ]] || continue
    if jobs -pr | grep -qx "$pid"; then kill "$pid" 2>/dev/null || true; fi
    wait "$pid" 2>/dev/null || true
  done
}
trap cleanup EXIT
gdbus wait --session --timeout 10 org.xfce.Xfconf
kill -0 "$settings"
xfwm4 --compositor=off >/dev/null 2>&1 &
manager=$!
ready=false
for attempt in {1..100}; do
  if xprop -root _NET_SUPPORTING_WM_CHECK | grep -q 'window id'; then ready=true; break; fi
  kill -0 "$manager"
  sleep 0.1
done
if [[ $ready != true ]]; then echo 'The owned X11 manager did not become ready.' >&2; exit 1; fi
if [[ ${1:-} == --services ]]; then shift; "$@"; else "$@" --interaction; fi
