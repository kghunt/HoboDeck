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
| **Alerts: Reply in Discord** | HoboDeck has to bring Discord to the front to type in it. That works on X11, Hyprland and Sway. GNOME and KDE on Wayland allow it only while Discord runs as an X11 app. |
| **Recording a macro** | Press the keys in the recording window itself, as Linux does not let programs see keys pressed in others. |
| **Epic Games, frame rate, game data** | See [Games](#games). |
| **Second screen** | Pictures work on every desktop. Moving apps and web pages works on X11, Hyprland and Sway, but not on GNOME or KDE with Wayland, which do not let one program move another's windows. Tiling desktops put the window beside what is there. Where the desktop has no main monitor, HoboDeck uses the second from the left. |
| **Pages that follow an app** | Games started from Steam are always noticed. Other apps are noticed on X11; on Wayland only those running through XWayland, as Wayland does not tell programs which window is in front. |
| **Screenshot** | Taken by the desktop, which asks for permission the first time, and always of every screen. |
| **Keyboard shortcuts** | Pressed by a virtual keyboard, so they work in games and on Wayland. Shortcuts for Windows features need changing. |
| **Open** | Takes an app, a file, an address or a command. Paths in pages from Windows need changing. |
| **GPU** | Use, memory and temperature for AMD and NVIDIA; use only for Intel. |
| **CPU temperature and fans** | No driver or administrator needed. Some boards need a kernel module, such as `nct6775`, before fans show. |
| **Call audio** | No virtual cable to install. Turn it on in **Settings**, then choose **HoboDeck-microphone** as the microphone in the call app. |
| **Passwords and tokens** | Kept in the desktop's keyring, or without one in `~/.config/hobodeck/secrets.json`, which only you can read. |
| **Updates** | The app looks once a day and tells you when there is a new version. **Settings > Updates** or the notification opens its page; install the newer package from there. |

### Games

- **Epic Games:** Epic has no launcher for Linux, so these tiles are for the Epic games you installed with [Heroic](https://heroicgameslauncher.com). **Library** and
  **Store** both open Heroic. A game HoboDeck closes is asked to stop, not sent a click on its X, so save first.
- **FPS:** Linux does not tell other programs a game's frame rate, but [MangoHud](https://github.com/flightlessmango/MangoHud) can. Install it, turn on
  **Connections > Frame rate**, and start the game with it: in Steam, set its launch options to `mangohud %command%`. The switch adds a few lines to
  `~/.config/MangoHud/MangoHud.conf`, and turning it off takes them out. A game with a MangoHud settings file of its own does not use that one.
- **Game data:** set up on the **Connections** tab.

| Game | On Linux |
| --- | --- |
| **Counter-Strike 2**, **Forza**, **BeamNG.drive**, **Live for Speed** | As on Windows. |
| **Euro Truck Simulator 2**, **American Truck Simulator** | The games' Linux versions, with [this version of the plugin](https://github.com/truckermudgeon/scs-sdk-plugin/releases) in `bin/linux_x64/plugins`. |
| **Assetto Corsa** | Only with [simshmbridge](https://github.com/Spacefreak18/simshmbridge), as the game shares its figures only inside Proton. |
| **Elite Dangerous** | When it is installed through Steam. |

The Epic, frame rate, truck and Assetto Corsa parts were made from those projects' own code and descriptions, and have not been tried with the real games yet.
If one does not work for you, [say so](https://github.com/kghunt/HoboDeck/issues).

Setting up [Discord](../README.md#setting-up-discord), [OBS](../README.md#obs), [Home Assistant](../README.md#home-assistant),
[Twitch](../README.md#twitch), your [calendar](../README.md#calendar), [lights](../README.md#lights) and [tile packs](../README.md#tile-packs) works as on Windows, on the **Connections** tab. [Wi-Fi](../README.md#wi-fi) is on the **Settings** tab. Discord can be the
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
| `tests/run.sh` | The link, tiles, services, alerts, Wi-Fi, lights, tile packs, games and firmware update, against pretend ones of each. About 15 seconds. |
| `tests/window.py` | Draws the editor for every kind of tile. |
| `tests/pointer.sh` | Clicks and drags in the window, on a headless GNOME of its own. |
| `packaging/test.sh` | Installs the packages in Ubuntu, Debian, Fedora, Arch and openSUSE containers and runs the tests there. Needs Docker. |
| `tests/fakedeck.py` | A pretend deck to run the app with. |
