#!/bin/sh
# What test.sh runs in each container.
set -eu
dist=/repo/linux/packaging/dist
case $1 in
ubuntu|debian)
    export DEBIAN_FRONTEND=noninteractive
    apt-get update -q; apt-get install -qy $dist/*.deb; apt-get install -qy xvfb dbus-daemon;;
fedora) dnf install -qy $dist/*.rpm; dnf install -qy xorg-x11-server-Xvfb dbus-daemon;;
arch) pacman -Syu --noconfirm --noprogressbar; pacman -U --noconfirm --noprogressbar $dist/*.zst; pacman -S --noconfirm --needed --noprogressbar xorg-server-xvfb;;
opensuse) zypper -nq --gpg-auto-import-keys refresh; zypper -nq --no-gpg-checks install $dist/*.rpm; zypper -nq install xorg-x11-server-Xvfb dbus-1-daemon python3-esptool dejavu-fonts;;
esac
echo "==== installed"
ls /usr/lib/hobodeck/hobodeck/__pycache__ | wc -l
PYTHONPATH=/usr/lib/hobodeck python3 -c "from hobodeck import firmware; print('esptool:', firmware.esptool()); from hobodeck import update; print('version:', update.VERSION); assert update.VERSION"
mkdir -p /w/linux
cp -r /repo/release /repo/companion /repo/HoboDeck.ino /w/
cp -r /repo/linux/tests /w/linux/
ln -s /usr/lib/hobodeck/hobodeck /w/linux/hobodeck     # the installed copy, not the repository's
export XDG_RUNTIME_DIR=/tmp/run; mkdir -p -m 700 $XDG_RUNTIME_DIR
python3 - <<'P'
import sys
sys.path.insert(0, "/usr/lib/hobodeck")
import hobodeck, gi
gi.require_version("Gst", "1.0"); gi.require_version("Secret", "1"); gi.require_version("Adw", "1")
from gi.repository import Gst, Adw
Gst.init(None)
print("libadwaita", Adw.VERSION_S, "python", sys.version.split()[0])
gone = [e for e in ("playbin", "wavparse", "pulsesink", "vorbisdec", "flacdec", "mpg123audiodec") if not Gst.ElementFactory.find(e)]
print("sound parts missing:", gone or "none")
assert not set(gone) & {"playbin", "wavparse", "pulsesink"}
P
/w/linux/tests/run.sh
cd /w/linux/tests
Xvfb :7 -screen 0 1280x800x24 >/dev/null 2>&1 &
sleep 2
DISPLAY=:7 GDK_BACKEND=x11 GSK_RENDERER=cairo LIBGL_ALWAYS_SOFTWARE=1 GTK_A11Y=none timeout 60 dbus-run-session -- python3 window.py
hobodeck --headless & sleep 3; kill $!; wait $! && echo "starts and stops cleanly"
case $1 in
ubuntu|debian) apt-get remove -qy hobodeck;; fedora) dnf remove -qy hobodeck;; arch) pacman -R --noconfirm hobodeck;; opensuse) zypper -nq remove hobodeck;;
esac
if [ -e /usr/lib/hobodeck ] || [ -e /usr/lib/udev/rules.d/70-hobodeck.rules ]; then echo "something was left behind"; find /usr/lib/hobodeck; exit 1; fi
echo "ALL OK"
