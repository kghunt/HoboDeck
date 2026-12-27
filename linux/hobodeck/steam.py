"""Steam tiles. Everything comes from the files Steam keeps on this PC, so there is nothing to sign in to. Only the number
of people playing a game is asked for online, which Steam gives to anyone."""
import glob
import json
import os
import re
import threading
import time

from . import icons, system, tiles
from .extras import TileView
from .util import Latest, Trouble, http, log

ROOTS = ("~/.local/share/Steam", "~/.steam/steam", "~/.steam/debian-installation", "~/.var/app/com.valvesoftware.Steam/.local/share/Steam",
         "~/snap/steam/common/.local/share/Steam")
# Listed like games, but not ones: Proton, the runtimes and the redistributables.
NOT_GAMES = re.compile(r"^(Proton( |$)|Steam Linux Runtime|Steamworks Common Redistributables)", re.I)
MARK = " (Steam)"
# Holding a tile is deliberate, so it closes the game at once. A tap could be a slip, so it needs a second one.
ASK_FOR = 30     # seconds to tap again in
FORCE_FOR = 90   # seconds in which the next try forces a game that did not go when asked


def root():
    return next((r for r in map(os.path.expanduser, ROOTS) if os.path.isdir(os.path.join(r, "steamapps"))), None)


def libraries(where=None):
    """Every folder that games are installed in."""
    where = where or root()
    if not where:
        return []
    more = re.finditer(r'"path"\s+"([^"]+)"', system.read(os.path.join(where, "steamapps", "libraryfolders.vdf")) or "")
    return sorted({os.path.realpath(p) for p in [where] + [m.group(1).replace("\\\\", "\\") for m in more]})


def folder(game):
    """Where a game is installed, or None."""
    for place in libraries():
        name = _field(system.read(os.path.join(place, "steamapps", "appmanifest_%s.acf" % game)) or "", "installdir")
        path = os.path.join(place, "steamapps", "common", name)
        if name and os.path.isdir(path):
            return path
    return None


def _field(text, name):
    m = re.search(r'^\t"%s"\s+"((?:[^"\\]|\\.)*)"' % name, text, re.M | re.I)
    return re.sub(r"\\(.)", r"\1", m.group(1)) if m else ""


def games(where=None):
    """Every game in every library, by name: id, name, flags (Steam's own: 2 is waiting for an update, 4 is installed) and when last played."""
    found = {}
    for place in libraries(where):
        for path in glob.glob(os.path.join(glob.escape(place), "steamapps", "appmanifest_*.acf")):
            text = system.read(path) or ""
            game, name = _field(text, "appid"), re.sub(r"[|\s]+", " ", re.sub("[\u2122\u00ae\u00a9]", "", _field(text, "name"))).strip()
            if re.fullmatch(r"[0-9]{1,10}", game) and name and not NOT_GAMES.match(name):
                num = lambda f: int(_field(text, f)) if _field(text, f).isdigit() else 0
                found.setdefault(game, {"id": game, "name": name, "flags": num("StateFlags"), "played": num("LastPlayed"),
                                        "updating": num("BytesToDownload") > num("BytesDownloaded") > 0})
    return sorted(found.values(), key=lambda g: g["name"].lower())


_pictures = {}


def picture(game):
    """The game's own small icon, as a tile's icon setting, or None."""
    if not game:
        return None
    if game not in _pictures:
        where = root()
        folder = os.path.join(where or "", "appcache", "librarycache", game)
        if not where or not os.path.isdir(folder):
            return None
        _pictures[game] = None
        try:
            f = next((f for f in sorted(os.listdir(folder)) if re.fullmatch(r"[0-9a-f]{40}\.jpg", f)), None)
            _pictures[game] = icons.from_file(os.path.join(folder, f)) if f else None
        except (OSError, ValueError) as e:
            log("steam icon: %s" % e)
    return _pictures[game]


def page_name(name):
    """How a page's list of apps names a Steam game."""
    return re.sub(" +", " ", name.replace(",", "")).strip() + MARK


def tappable(arg):
    return tiles.steam_what(arg) != "players"


class Steam:
    def __init__(self, running):
        self.running = running                       # gives the id of the game being played, or None
        self.games = Latest(games, 20, 120, "steam")
        self.players, self.gate = {}, threading.Lock()
        self.was = None
        self.asked, self.asked_until = None, 0
        self.told, self.told_until = set(), 0        # the programs already asked to close

    def list(self):
        if self.running() != self.was:
            self.was = self.running()
            self.games.again()   # what was played last has changed
        return self.games.get()[0]

    def name(self, game):
        g = next((g for g in self.list() or games() if g["id"] == game), None)
        return g["name"] if g else None

    def now_playing(self):
        name = self.running() and self.name(self.running())
        return page_name(name) if name else None

    def _recent(self, what, all_):
        """The one being played, then the others by when they were last."""
        on = self.running()
        played = sorted((g for g in all_ or [] if g["id"] == on or (g["played"] and g["flags"] & 4)), key=lambda g: (g["id"] != on, -g["played"]))
        n = int(what.split("|")[1])
        return played[n - 1] if n <= len(played) else None

    def describe(self, arg, own_label):
        what, game = tiles.steam_what(arg), tiles.steam_id(arg)
        if what == "players":
            return self._players(game)
        if not root():
            return TileView(detail="Steam not found")
        if what.startswith(("open|", "status|")):
            return TileView()
        all_, on = self.list(), self.running()
        if what == "updates":
            waiting = [g for g in all_ or [] if g["flags"] & 2]
            now = next((g for g in waiting if g["updating"]), None)
            return TileView("--") if all_ is None else TileView(str(len(waiting)), now["name"] if now else "All up to date" if not waiting else
                                                                waiting[0]["name"] if len(waiting) == 1 else "Waiting", lit=now is not None)
        if what == "close":
            if on and game in (None, on):
                return TileView(detail="Playing" if game else self.name(on) or "Playing")
            return TileView(detail="Not running")
        recent = what.startswith("recent|")
        if not recent and not game:
            return TileView(detail="Choose a game")
        if all_ is None:
            return TileView()
        g = self._recent(what, all_) if recent else next((g for g in all_ if g["id"] == game), None)
        if not g:
            return TileView(detail="None yet" if recent else "Not installed")
        v = TileView(lit=g["id"] == on)
        v.detail = "Playing" if v.lit else "Not installed" if not g["flags"] & 4 else "Updating" if g["updating"] else "Update waiting" if g["flags"] & 2 else ""
        if recent:
            if own_label:
                v.label = g["name"]
            elif not v.detail:
                v.detail = g["name"]
            v.icon = icons.get(picture(g["id"]))
        return v

    def _players(self, game):
        if not game:
            return TileView("--", "Choose a game")

        def ask():
            n = json.loads(http("GET", "https://api.steampowered.com/ISteamUserStats/GetNumberOfCurrentPlayers/v1/?appid=" + game))["response"].get("player_count")
            if n is None:
                raise Trouble("No figures")
            return (n,)
        with self.gate:
            latest = self.players.setdefault(game, Latest(ask, 60, 600, "steam players"))
        n, error = latest.get()
        return TileView("{:,}".format(n[0]), "playing now") if n else TileView("--", error or "")

    def still_open(self):
        """Is a game that was asked to close a moment ago still here?"""
        return time.monotonic() < self.told_until and system.game_has(self.told)

    def asks(self, tile, arg, held=False):
        """Would this tap only ask for a second one?"""
        on, game = self.running(), tiles.steam_id(arg)
        return (not held and tiles.steam_what(arg) == "close" and on is not None and game in (None, on)
                and (self.asked != tile or time.monotonic() > self.asked_until) and not self.still_open())

    def tap(self, tile, arg, held=False):
        """Returns a short note to show for a moment, or None."""
        what, game = tiles.steam_what(arg), tiles.steam_id(arg)
        if not root():
            return "Steam not found"
        if what == "close":
            return self._close(tile, arg, held)
        if what == "updates":
            what = "open|downloads"
        if what.startswith("open|"):
            system.launch(["xdg-open", "steam://open/" + what[5:]])
            return None
        if what.startswith("status|"):
            system.launch(["xdg-open", "steam://friends/status/" + what[7:]])
            return "Done"
        if what.startswith("recent|"):
            g = self._recent(what, self.list() or games())
            game = g["id"] if g else None
        if not game:
            return "Choose a game" if what == "game" else "None yet"
        if game == self.running():
            return "Already playing"
        system.launch(["xdg-open", "steam://rungameid/" + game])
        return "Starting"

    def _close(self, tile, arg, held):
        """Asks the game to stop. One that has not gone by the next time is made to."""
        on, game = self.running(), tiles.steam_id(arg)
        if on is None or game not in (None, on):
            return "Not running"
        if self.asks(tile, arg, held):
            self.asked, self.asked_until = tile, time.monotonic() + ASK_FOR
            return "Tap again to close"
        self.asked, force = None, self.still_open()
        sent = self.told = system.close_game(force)
        self.told_until = time.monotonic() + FORCE_FOR
        log("steam: %s %d programs to close" % ("forced" if force else "asked", len(sent)))
        return "Closing" if sent else "Cannot find it"
