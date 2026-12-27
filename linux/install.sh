#!/bin/sh
# Installs HoboDeck from this copy of the repository, for you alone, in ~/.local. Run it again to update.
# Most people want a package instead: see README.md.
#   ./install.sh              asks before it uses sudo, for missing packages and for permission to use the deck
#   ./install.sh --no-sudo    leaves the system alone, and prints what it would have done
#   ./install.sh --uninstall  takes it all off again, apart from your settings in ~/.config/hobodeck
set -eu
here=$(cd "$(dirname "$0")" && pwd)
id=io.github.kghunt.HoboDeck
data=${XDG_DATA_HOME:-$HOME/.local/share}
app=$data/hobodeck
bin=$HOME/.local/bin/hobodeck
desktop=$data/applications/$id.desktop
icon=$data/icons/hicolor/256x256/apps/$id.png
autostart=${XDG_CONFIG_HOME:-$HOME/.config}/autostart/$id.desktop
rules=/etc/udev/rules.d/70-hobodeck.rules
module=/etc/modules-load.d/hobodeck.conf

if [ "$(id -u)" = 0 ]; then echo "Run this as yourself, not with sudo. It asks for sudo when it needs it."; exit 1; fi
ask() { printf '%s [Y/n] ' "$1"; read -r a || a=n; case $a in n*|N*) return 1;; esac; }

if [ "${1:-}" = --uninstall ]; then
    rm -rf "$app"
    rm -f "$bin" "$desktop" "$icon" "$autostart"
    if [ -e $rules ] || [ -e $module ]; then
        if ask "Remove the permission rules too? This needs sudo."; then sudo rm -f $rules $module; sudo udevadm control --reload; fi
    fi
    echo "HoboDeck is removed. Your pages and settings are still in ~/.config/hobodeck."
    exit 0
fi
if [ -e /usr/lib/hobodeck ]; then echo "HoboDeck is already installed as a package. Remove that first."; exit 1; fi
system=yes; [ "${1:-}" = --no-sudo ] && system=no

# ---- Packages ----
needs() {
    python3 - <<'P' 2>/dev/null
import ctypes, shutil
import gi, serial, PIL, websocket, dateutil, cryptography
for name, version in (("Gtk", "4.0"), ("Adw", "1"), ("Gst", "1.0"), ("Secret", "1")):
    gi.require_version(name, version)
ctypes.CDLL("libxkbcommon.so.0")
assert shutil.which("pactl") and (shutil.which("esptool") or shutil.which("esptool.py"))
P
}
if ! needs; then
    if command -v apt-get >/dev/null; then
        get="apt-get install python3-gi gir1.2-gtk-4.0 gir1.2-adw-1 gir1.2-secret-1 gir1.2-gstreamer-1.0 gstreamer1.0-plugins-good python3-serial python3-pil python3-websocket python3-dateutil python3-cryptography pulseaudio-utils libxkbcommon0 esptool"
    elif command -v dnf >/dev/null; then
        get="dnf install python3-gobject gtk4 libadwaita libsecret gstreamer1-plugins-good python3-pyserial python3-pillow python3-websocket-client python3-dateutil python3-cryptography pulseaudio-utils libxkbcommon esptool"
    elif command -v pacman >/dev/null; then
        get="pacman -S --needed python-gobject gtk4 libadwaita libsecret gst-plugins-good python-pyserial python-pillow python-websocket-client python-dateutil python-cryptography libpulse libxkbcommon esptool"
    else
        get=
    fi
    if [ -z "$get" ]; then
        echo "Install these with your package manager: Python 3 with PyGObject, pyserial, Pillow, websocket-client, dateutil and cryptography; GTK 4, libadwaita, libsecret, GStreamer's good plugins, pactl and esptool."
    elif [ $system = no ]; then
        echo "Some packages are missing. To install them:  sudo $get"
    else
        echo "Some packages are missing. This installs them:"; echo "  sudo $get"
        if ask "Go ahead?"; then sudo $get; fi
    fi
fi

# ---- The app ----
mkdir -p "$app" "$(dirname "$bin")" "$(dirname "$desktop")" "$(dirname "$icon")"
rm -rf "$app/hobodeck"
mkdir "$app/hobodeck"
cp "$here"/hobodeck/*.py "$app/hobodeck/"
sed -n 's/.*const string Version = "\(.*\)".*/\1/p' "$here/../companion/Updater.cs" > "$app/hobodeck/version"
cp "$here/packaging/start.py" "$app/__main__.py"
python3 "$app/hobodeck/firmware.py" "$here/../release/HoboDeck.zip" "$here/../HoboDeck.ino" "$app/hobodeck" || echo "No firmware was found, so decks cannot be updated from this copy."
python3 "$here/packaging/make_icon.py" "$here/../companion/HoboDeck.ico" "$icon" || true
cat > "$bin" <<X
#!/bin/sh
exec python3 "$app" "\$@"
X
chmod +x "$bin"
sed "s|^Exec=.*|Exec=\"$bin\"|" "$here/packaging/$id.desktop" > "$desktop"
command -v update-desktop-database >/dev/null && update-desktop-database -q "$(dirname "$desktop")" || true

# ---- Permission ----
if ! cmp -s "$here/packaging/70-hobodeck.rules" $rules; then
    echo
    echo "HoboDeck needs permission to use the deck, and to press keys for keyboard shortcut tiles."
    echo "This adds $rules, for whoever is signed in at the screen. It lets any program you run press keys, not only HoboDeck."
    if [ $system = yes ] && ask "Add it? This needs sudo."; then
        sudo install -m 644 "$here/packaging/70-hobodeck.rules" $rules
        sudo install -m 644 "$here/packaging/hobodeck.conf" $module
        sudo modprobe uinput || true
        sudo udevadm control --reload
        sudo udevadm trigger --subsystem-match=misc --subsystem-match=tty
    else
        echo "Left out. Without it, shortcuts do not work, and the deck only does if you are in the dialout (or uucp) group."
    fi
fi

echo
echo "HoboDeck is installed. Open it from your apps, or run $bin"
