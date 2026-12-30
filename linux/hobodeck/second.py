"""Second screen tiles: each tap shows the next of a list of apps, pictures and web pages on another monitor."""
import json
import os
import re
import shlex
import shutil
import threading
import time

from . import system, tiles
from .util import log, spawn, why

PICTURES = (".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".webp", ".svg")


def is_web(target):
    return re.match(r"https?://", target, re.I) is not None


def is_picture(target):
    return not is_web(target) and target.strip('"').lower().endswith(PICTURES)


def short(target):
    if is_web(target):
        return re.sub(r"^www\.", "", re.sub(r"^https?://|[/?#:].*$", "", target, flags=re.I)) or target
    name = os.path.basename(tiles.split_open(target)[0].rstrip("/"))
    if name.endswith(".desktop"):
        return name[:-8].split(".")[-1]
    return os.path.splitext(name)[0] or target


class Things:
    """A tile's setting: one thing to a line, as an app, file or address, or "Name = " and one. A line "back" goes the other way,
    and one such as "screen 3" picks the monitor."""

    def __init__(self, arg):
        self.items, self.back, self.screen = [], False, 0
        for line in arg.replace("\r", "").split("\n"):
            line = line.strip()
            m = re.fullmatch(r"screen\s*([1-9])", line, re.I)
            if m:
                self.screen = int(m.group(1))
            elif line.lower() == "back":
                self.back = True
            elif line:
                name, there, target = line.partition(" = ")     # addresses have = too, but no spaces
                target = target.strip() if there and name else line
                if target:
                    self.items.append((name.strip() if there and name else short(target), target))
        # the same for a tile and its hold when they list the same things, whichever way each goes
        self.key = "\n".join(t for _, t in self.items)


def app_names(target):
    """What an app's windows may be called, in small letters; empty for a folder, document or link."""
    if is_web(target):
        return set()
    path = tiles.split_open(target)[0]
    if re.fullmatch(r"[^/\s]+\.desktop", path):
        names = {path[:-8], path[:-8].split(".")[-1]}
        try:
            from gi.repository import Gio
            app = Gio.DesktopAppInfo.new(path)
            names |= {app.get_startup_wm_class() or "", os.path.basename(app.get_executable() or "")} - {"flatpak", "env", "sh"}
        except (ImportError, TypeError):
            pass
        return {n.lower() for n in names if n}
    try:
        word = (shlex.split(target) or [""])[0]
    except ValueError:
        return set()
    word = os.path.expanduser(word)
    if re.match(r"[a-z][a-z0-9+.-]*:", word, re.I) or os.path.isdir(word) or (os.path.isfile(word) and not os.access(word, os.X_OK)):
        return set()
    name = os.path.basename(word).lower()
    return {name, os.path.splitext(name)[0]} if name else set()


def monitors():
    """(name, whether it is the main one, x, y, width, height) of each, left to right. None where the desktop does not let one
    program move another's windows, which is most of those on Wayland."""
    found = []
    if os.environ.get("HYPRLAND_INSTANCE_SIGNATURE"):
        for m in json.loads(system._run("hyprctl", "monitors", "-j") or "[]"):
            found.append((m["name"], False, m["x"], m["y"], m["width"], m["height"]))
    elif os.environ.get("SWAYSOCK"):
        for m in json.loads(system._run("swaymsg", "-t", "get_outputs", "-r") or "[]"):
            if m.get("active"):
                r = m["rect"]
                found.append((m["name"], False, r["x"], r["y"], r["width"], r["height"]))
    elif os.environ.get("DISPLAY") and not os.environ.get("WAYLAND_DISPLAY") and shutil.which("xrandr") and shutil.which("xprop"):
        for m in re.finditer(r"(?m)^(\S+) connected (primary )?(\d+)x(\d+)\+(-?\d+)\+(-?\d+)", system._run("xrandr", "--query")):
            found.append((m.group(1), bool(m.group(2)), int(m.group(5)), int(m.group(6)), int(m.group(3)), int(m.group(4))))
    else:
        return None
    return sorted(found, key=lambda m: (m[2], m[3]))


def pick(all_, number):
    """Which one, counting from 0: the number asked for, else the first that is not the main one, else the second from the left."""
    if number:
        return number - 1 if number <= len(all_) else None
    if len(all_) < 2:
        return None
    return next((i for i, m in enumerate(all_) if not m[1]), 1) if any(m[1] for m in all_) else 1


def place(window, monitor):
    """Shows a window on a monitor, over the others there. The one in front keeps the focus, or gets it back."""
    name, _, x, y, w, h = monitor
    if os.environ.get("HYPRLAND_INSTANCE_SIGNATURE"):
        there = next((m for m in json.loads(system._run("hyprctl", "monitors", "-j")) if m["name"] == name), None)
        if there:
            system._run("hyprctl", "dispatch", "movetoworkspacesilent", "%s,address:%s" % (there["activeWorkspace"]["id"], window))
            system._run("hyprctl", "dispatch", "alterzorder", "top,address:%s" % window)
        return bool(there)
    front = system.front_window()
    if os.environ.get("SWAYSOCK"):
        system._run("swaymsg", "[con_id=%s] move container to output %s" % (window, json.dumps(name)))
        system.bring(window)
    else:
        if "_HIDDEN" in system._run("xprop", "-id", str(window), "_NET_WM_STATE"):
            system.bring(window)
        full = ["_NET_WM_STATE_MAXIMIZED_VERT", "_NET_WM_STATE_MAXIMIZED_HORZ", 2]
        if not on(window, monitor):
            system.x_ask(window, ("_NET_WM_STATE", [0] + full),
                         ("_NET_MOVERESIZE_WINDOW", [1 | 15 << 8 | 2 << 12, x, y, w, h]),      # all four of them, for a taskbar or the like
                         ("_NET_WM_STATE", [1] + full))      # which leaves room for panels
        system.x_ask(window, ("_NET_RESTACK_WINDOW", [2, 0, 0]))
    if front is not None and front != window and system.front_window() == window:
        system.bring(front)
    return True


def on(window, monitor):
    """Is the middle of an X window on it? No when that cannot be told."""
    try:
        said = system._run("xwininfo", "-id", str(window))
    except OSError:
        return False
    n = [re.search(what + r":\s*(-?\d+)", said) for what in ("Absolute upper-left X", "Absolute upper-left Y", "Width", "Height")]
    if not all(n):
        return False
    left, top, w, h = (int(m.group(1)) for m in n)
    return monitor[2] <= left + w // 2 < monitor[2] + monitor[4] and monitor[3] <= top + h // 2 < monitor[3] + monitor[5]


def open_page(address):
    """In a window of its own, so that coming round again does not open another tab."""
    from gi.repository import Gio
    app = Gio.AppInfo.get_default_for_uri_scheme("https")
    words = [w for w in shlex.split(app.get_commandline() or "") if w[:1] not in "%@"] if app else []
    name = ((app.get_id() or "") + " " + " ".join(words)).lower()
    if words and re.search("chrom|brave|vivaldi|edge", name):
        system.launch(words + ["--app=" + address])
    elif words and "firefox" in name:
        system.launch(words + ["--new-window", address])
    else:
        system.launch(["xdg-open", address])


class SecondScreen:
    FOLLOW = 30     # seconds to wait for an app's window

    def __init__(self):
        self.gate = threading.Lock()
        self.places, self.opened, self.last, self.taps = {}, {}, None, 0
        self.picture = None     # the app's: shows a picture on the nth monitor, or puts it away when given None

    def step(self, things):
        """The next thing, or the one before, and the list it is from. "back" alone goes back through whatever was shown last."""
        with self.gate:
            all_ = things if things.items else self.last
            if not all_:
                return None, None
            at = self.places.get(all_.key, 0 if things.back else -1) + (-1 if things.back else 1)
            self.places[all_.key] = at = at % len(all_.items)
            self.last = all_
            return all_.items[at], all_

    def detail(self, arg):
        """The name of what was shown last, or how many there are."""
        things = Things(arg)
        with self.gate:
            all_ = things if things.items else self.last
            if not all_:
                return "" if things.back else "Nothing listed"
            if self.last and self.last.key == all_.key:
                return all_.items[self.places[all_.key]][0]
            return all_.items[0][0] if len(all_.items) == 1 else "%d things" % len(all_.items)

    def tap(self, arg):
        things = Things(arg)
        if not things.items and not things.back:
            return "Nothing listed"
        item, all_ = self.step(things)
        if not item:
            return "Nothing to go back to"
        with self.gate:
            self.taps += 1
            tap = self.taps
        note = self.show(item[1], things.screen or all_.screen, tap)
        log("second screen: " + (note or "shown"))
        return note

    def show(self, target, screen, tap):
        path = os.path.expanduser(os.path.expandvars(tiles.split_open(target)[0]))
        if is_picture(path):
            if not os.path.isfile(path):
                return "Picture not found"
            return self.picture(path, screen) if self.picture else "Cannot show it"
        all_ = monitors()
        if all_ is None:
            return "Pictures only here"     # this desktop does not let it move windows
        at = pick(all_, screen)
        if at is None:
            return "No screen %d" % screen if screen else "No second screen"
        names, before = app_names(target), list(system._windows())
        now = next((w for w, name, _ in before if name in names or name.split(".")[-1] in names), None) if names else self.known(target, before)
        if now is not None:
            place(now, all_[at])
            self.away()
            return None
        if is_web(target):
            open_page(target)
        else:
            note = system.open_it(target)
            if note:
                return note
        spawn(self.follow, target, names, {w for w, _, _ in before}, system.front_window(), all_[at], tap, name="second screen")
        return "Opening"

    def known(self, target, windows):
        """The window of a page or file this opened, if it is still there."""
        with self.gate:
            w = self.opened.get(target)
        return w if w is not None and any(w == x for x, _, _ in windows) else None

    def follow(self, target, names, before, front, monitor, tap):
        """Moves the window once it appears, and any after it, as some apps show a small one first. Another tap ends this."""
        placed, end = set(), time.monotonic() + self.FOLLOW
        while time.monotonic() < end and tap == self.taps:
            try:
                for w, name, _ in list(system._windows()):
                    if w in before or w in placed or (names and name not in names and name.split(".")[-1] not in names) or (placed and not names):
                        continue
                    place(w, monitor)
                    if front is not None and system.front_window() == w:
                        system.bring(front)
                    if not placed:
                        self.away()
                        end = time.monotonic() + min(self.FOLLOW, 8)
                    placed.add(w)
                    if not names:
                        with self.gate:
                            self.opened[target] = w
            except Exception as e:
                log("second screen: " + why(e))
            time.sleep(0.2)
        if not placed and tap == self.taps:
            log("second screen: no window appeared")

    def away(self):
        if self.picture:
            self.picture(None, 0)
