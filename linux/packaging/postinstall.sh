#!/bin/sh
# Compiled ahead, as the app cannot write there itself. Then the new permissions are given to a deck already plugged in.
python3 -m compileall -q /usr/lib/hobodeck || true
modprobe uinput 2>/dev/null || true
if command -v udevadm >/dev/null; then
    udevadm control --reload 2>/dev/null || true
    udevadm trigger --subsystem-match=misc --subsystem-match=tty 2>/dev/null || true
fi
exit 0
