"""Epic Games tiles. Epic has no launcher for Linux, so these are the games installed through Heroic, the usual way to play them
here. Everything comes from the list Heroic keeps on this PC, so there is nothing to sign in to. It does not say which game is
running or when one was last played, so HoboDeck looks for the game's programs and remembers the last ones itself."""
import json
import os
import re
import signal
import time

from . import icons, system, tiles
from .extras import TileView
from .util import Latest, log

FILES = ("~/.config/heroic/legendaryConfig/legendary/installed.json",
         "~/.var/app/com.heroicgameslauncher.hgl/config/heroic/legendaryConfig/legendary/installed.json")
APPS = ("heroic.desktop", "com.heroicgameslauncher.hgl.desktop")
MARK = " (Epic)"
ASK_FOR, FORCE_FOR = 30, 90      # as for Steam's games
_id = re.compile(r"[A-Za-z0-9_.\-]{1,64}")


def there():
    return any(os.path.isdir(os.path.dirname(os.path.dirname(os.path.dirname(os.path.expanduser(f))))) for f in FILES)


def game_folder(path):
    """Everything in this folder may be closed, so it must be one that only a game has."""
    if not isinstance(path, str) or not os.path.isabs(path):
        return None
    path, home = os.path.realpath(path), os.path.realpath(os.path.expanduser("~"))
    here = os.path.dirname(os.path.realpath(__file__))
    if path.count("/") < 3 or path.startswith(("/usr/", "/bin/", "/etc/", "/lib")) or (home + "/").startswith(path + "/") or here.startswith(path + "/"):
        return None
    return path + "/"


def read():
    """Every installed game, by name."""
    found = {}
    for f in FILES:
        try:
            all_ = json.loads(system.read(os.path.expanduser(f)) or "{}")
        except ValueError:
            continue       # being written just now
        for i, g in all_.items() if isinstance(all_, dict) else ():
            name = g.get("title") if isinstance(g, dict) else None
            name = " ".join(re.sub("[\u2122\u00ae\u00a9|]", " ", name).split()) if isinstance(name, str) else ""
            if name and _id.fullmatch(i) and not g.get("is_dlc") and g.get("executable"):
                found.setdefault(i, {"id": i, "name": name, "folder": game_folder(g.get("install_path"))})
    return sorted(found.values(), key=lambda g: g["name"].lower())


def programs(folder, procs):
    """The programs running from a game's folder. A Windows one says Z:\\home\\... for where it is."""
    found = set()
    for pid, (_, cmd) in procs.items():
        said = re.sub("^[A-Za-z]:", "", cmd[0].replace("\\", "/")) if cmd else ""
        try:
            real = os.readlink("/proc/%d/exe" % pid)
        except OSError:
            real = ""
        if any(x.lower().startswith(folder.lower()) for x in (said, real)):
            found.add(pid)
    return found


def page_name(name):
    """How a page's list of apps names an Epic game."""
    return re.sub(" +", " ", name.replace(",", "")).strip() + MARK


class Epic:
    def __init__(self, config):
        self.config = config
        self.now = Latest(self._look, 2, 20, "epic")
        self.asked, self.asked_until = None, 0
        self.told, self.told_until = set(), 0        # the programs already asked to close

    def _look(self):
        """(every game, the id of the one being played or None)"""
        all_, procs = read(), system.processes()
        on = next((g["id"] for g in all_ if g["folder"] and programs(g["folder"], procs)), None)
        played = self.config["EpicPlayed"]
        if on and played[:1] != [on]:
            self.config.set(EpicPlayed=([on] + [i for i in played if i != on])[:20])
        return all_, on

    def _get(self):
        return self.now.get()[0] or ([], None)

    def list(self):
        return self._get()[0]

    def now_playing(self):
        all_, on = self._get()
        return next((page_name(g["name"]) for g in all_ if g["id"] == on), None)

    def _recent(self, what, all_):
        played = [g for i in self.config["EpicPlayed"] for g in all_ if g["id"] == i]
        n = int(what.split("|")[1])
        return played[n - 1] if n <= len(played) else None

    def describe(self, arg, own_label):
        what, game = tiles.steam_what(arg), tiles.epic_id(arg)
        if not there():
            return TileView(detail="Heroic not found")
        if what.startswith("open|"):
            return TileView()
        if what == "game" and not game:
            return TileView(detail="Choose a game")
        got = self.now.get()[0]
        if got is None:
            return TileView()
        all_, on = got
        if what == "close":
            g = next((g for g in all_ if g["id"] == on and game in (None, on)), None)
            return TileView(detail="Not running" if not g else "Playing" if game else g["name"])
        recent = what.startswith("recent|")
        g = self._recent(what, all_) if recent else next((g for g in all_ if g["id"] == game), None)
        if not g:
            return TileView(detail="None yet" if recent else "Not installed")
        v = TileView(detail="Playing" if g["id"] == on else "", lit=g["id"] == on)
        if recent:
            if own_label:
                v.label = g["name"]
            elif not v.detail:
                v.detail = g["name"]
        return v

    def still_open(self):
        """Is a game that was asked to close a moment ago still here?"""
        return time.monotonic() < self.told_until and any(os.path.exists("/proc/%d" % p) for p in self.told)

    def _open_one(self, arg):
        """The programs of the game a close tile is about."""
        game, procs = tiles.epic_id(arg), system.processes()
        return next((p for g in read() if g["folder"] and game in (None, g["id"]) and (p := programs(g["folder"], procs))), set())

    def asks(self, tile, arg, held=False):
        """Would this tap only ask for a second one?"""
        return (not held and tiles.steam_what(arg) == "close" and (self.asked != tile or time.monotonic() > self.asked_until)
                and not self.still_open() and bool(self._open_one(arg)))

    def tap(self, tile, arg, held=False):
        """Returns a short note to show for a moment, or None."""
        what, game = tiles.steam_what(arg), tiles.epic_id(arg)
        if not there():
            return "Heroic not found"
        if what == "close":
            return self._close(tile, arg, held)
        if what.startswith("open|"):
            return None if any(system.open_it(a) is None for a in APPS) else "Heroic not found"
        all_ = read()
        if what.startswith("recent|"):
            g = self._recent(what, all_)
        else:
            if not game:
                return "Choose a game"
            g = next((g for g in all_ if g["id"] == game), None)
        if not g:
            return "None yet" if what.startswith("recent|") else "Not installed"
        if g["folder"] and programs(g["folder"], system.processes()):
            return "Already playing"
        system.launch(["xdg-open", "heroic://launch/legendary/" + g["id"]])
        return "Starting"

    def _close(self, tile, arg, held):
        """Asks the game to stop. One that has not gone by the next time is made to."""
        if self.asks(tile, arg, held):
            self.asked, self.asked_until = tile, time.monotonic() + ASK_FOR
            return "Tap again to close"
        self.asked, force, sent = None, self.still_open(), set()
        for pid in self._open_one(arg):
            try:
                os.kill(pid, signal.SIGKILL if force else signal.SIGTERM)
                sent.add(pid)
            except OSError:
                pass
        self.told, self.told_until = sent, time.monotonic() + FORCE_FOR
        log("epic: %s %d programs to close" % ("forced" if force else "asked", len(sent)))
        self.now.again()
        return "Closing" if sent else "Not running"
