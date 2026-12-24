# HoboDeck on Linux

A native app for the same deck and the same firmware. Pages saved as `.hobodeck` files open on both Windows and Linux.

## Installing

Download the package for your distro from the [latest release](../../../releases/latest):

| Distro | Package |
| --- | --- |
| Ubuntu 24.04 and later, Debian 12 and later, Linux Mint 22, Pop!_OS 24.04 | `.deb` |
| Fedora, openSUSE Tumbleweed | `.rpm` |
| Arch, Manjaro, EndeavourOS | `.pkg.tar.zst` |

Open it with your software app, or install it from a terminal, in the folder you downloaded it to:

```bash
sudo apt install ./hobodeck_*_all.deb
```

```bash
sudo dnf install ./hobodeck-*.noarch.rpm
```

```bash
sudo zypper install --allow-unsigned-rpm ./hobodeck-*.noarch.rpm
```

```bash
sudo pacman -U hobodeck-*-any.pkg.tar.zst
```

Then open **HoboDeck** from your apps. It lives in the system tray: closing the window leaves the deck running, and **Quit** is in the tray menu.
Turn on **Settings > Start when I sign in** to have it start by itself.

HoboDeck tells you when there is a new version. To update, install the newer package the same way. Your pages and settings are in `~/.config/hobodeck` and are kept, also if you remove it.

The package lets whoever is signed in at the screen use the deck, and press keys for shortcut, macro and toggle tiles. The second
lets any program you run press keys, not only HoboDeck.

It needs GTK 4, libadwaita 1.2 or newer, and PipeWire or PulseAudio. Ubuntu 22.04 and Linux Mint 21 are too old.

**The tray icon** shows on Ubuntu, KDE Plasma, Cinnamon, XFCE, MATE, Budgie and others. Plain GNOME, as on Fedora, Debian and Arch, needs the
[AppIndicator extension](https://extensions.gnome.org/extension/615/appindicator-support/). Without it everything else works, and
opening HoboDeck again brings its window back.

**A new board** needs its firmware first: plug it in and choose **Settings > Firmware > Install...**. After that the deck
updates over USB with no buttons to press.

## What is different from Windows

| | On Linux |
| --- | --- |
| **Pages that follow an app** | Games started from Steam are always noticed. Other apps are noticed on X11; on Wayland only those running through XWayland, as Wayland does not tell programs which window is in front. |
| **Screenshot** | Taken by the desktop, which asks for permission the first time, and always of every screen. |
| **Keyboard shortcuts** | Pressed by a virtual keyboard, so they work in games and on Wayland. Shortcuts for Windows features need changing. |
| **Open** | Takes an app, a file, an address or a command. Paths in pages from Windows need changing. |
| **GPU** | Use, memory and temperature for AMD and NVIDIA; use only for Intel. |
| **CPU temperature and fans** | No driver or administrator needed. Some boards need a kernel module, such as `nct6775`, before fans show. |
| **Call audio** | No virtual cable to install. Turn it on in **Settings**, then choose **HoboDeck-microphone** as the microphone in the call app. |
| **Passwords and tokens** | Kept in the desktop's keyring, or without one in `~/.config/hobodeck/secrets.json`, which only you can read. |
| **Updates** | The app looks once a day and tells you when there is a new version. **Settings > Updates** or the notification opens its page; install the newer package from there. |

Setting up [Discord](../README.md#setting-up-discord), [OBS](../README.md#obs), [Home Assistant](../README.md#home-assistant),
[Twitch](../README.md#twitch) and your [calendar](../README.md#calendar) works as on Windows, on the **Connections** tab. Discord can be the
.deb, Snap or Flatpak version, but not the website.

## If something is wrong

- **The deck is not found.** Check that the cable carries data. `lsusb` should list `1a86:7523` (CH340) or `10c4:ea60` (CP210x). On
  Ubuntu, the braille driver `brltty` is known to take CH340 devices for itself; if you do not use a braille display,
  `sudo apt remove brltty` and plug the deck back in.
- **No permission to use the port.** Unplug the deck and plug it back in, or restart the PC.
- **Anything else.** The log is `~/.local/state/hobodeck/hobodeck.log`. Settings are in `~/.config/hobodeck/hobodeck.json`.

`hobodeck --headless` runs the deck with no window, and `hobodeck --demo` shows a pretend Discord call.

## Working on it

```bash
PYTHONPATH=linux python3 -m hobodeck
```

`install.sh` installs this copy of the repository for you alone, in `~/.local`, without a package. `packaging/build.sh` makes the packages, from
`packaging/nfpm.yaml`; it needs Go. Pushing a version tag builds them on GitHub and adds them to the release.

| | |
| --- | --- |
| `tests/run.sh` | The link, tiles, services and firmware update, against a pretend deck, Discord, OBS and web server. About 10 seconds. |
| `tests/window.py` | Draws the editor for every kind of tile. |
| `tests/pointer.sh` | Clicks and drags in the window, on a headless GNOME of its own. |
| `packaging/test.sh` | Installs the packages in Ubuntu, Debian, Fedora, Arch and openSUSE containers and runs the tests there. Needs Docker. |
| `tests/fakedeck.py` | A pretend deck to run the app with. |
