#!/bin/sh
# Runs pointer.py on a headless GNOME with a session of its own, so it touches neither the desktop in use nor its settings.
cd "$(dirname "$0")" || exit 1
own=$(mktemp -d) && chmod 700 "$own"
trap 'rm -rf --one-file-system "$own"' EXIT
# Without this GNOME starts an ibus-daemon that crashes when the test ends, and Ubuntu pops up a crash report.
mkdir "$own/bin" && printf '#!/bin/sh\nexit 0\n' > "$own/bin/ibus-daemon" && chmod +x "$own/bin/ibus-daemon"
export PATH="$own/bin:$PATH" HOME="$own" XDG_RUNTIME_DIR="$own" XDG_CONFIG_HOME="$own/c" XDG_DATA_HOME="$own/d" XDG_CACHE_HOME="$own/k" GSETTINGS_BACKEND=memory GTK_A11Y=none
unset XDG_CURRENT_DESKTOP GNOME_SHELL_SESSION_MODE DISPLAY WAYLAND_DISPLAY DBUS_SESSION_BUS_ADDRESS GDK_BACKEND
timeout 60 dbus-run-session --config-file="$PWD/quiet-bus.conf" -- sh -c '
    gnome-shell --headless --no-x11 --virtual-monitor 1280x800 --wayland-display=hobodeck-test > "$HOME/shell.log" 2>&1 & shell=$!
    for i in $(seq 100); do [ -S "$XDG_RUNTIME_DIR/hobodeck-test" ] && break; kill -0 $shell || exit 1; sleep 0.1; done
    sleep 1
    WAYLAND_DISPLAY=hobodeck-test GDK_BACKEND=wayland timeout 45 python3 pointer.py; code=$?
    [ $code = 0 ] || tail -n 5 "$HOME/shell.log"
    kill $shell; wait $shell 2>/dev/null; exit $code'
