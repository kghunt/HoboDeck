"""The game data tile: speed, gear, health and so on, from games that offer such things to other programs themselves. Nothing
here reads a game's memory. Each game has its own way:
  Counter-Strike 2         posts JSON to an address in a small settings file (Valve's Game State Integration)
  Forza                    sends "Data Out" packets to an address set in the game
  BeamNG, Live for Speed   send OutGauge packets to an address set in the game
  Euro/American Truck Simulator   have an official plugin system; the plugin for Linux is truckermudgeon's scs-sdk-plugin
  Assetto Corsa            shares a block of figures that is meant for this, but only inside Proton: simshmbridge brings it out
  Elite Dangerous          keeps a Status.json file up to date
Everything arrives on one port, and only from this PC."""
import json
import os
import re
import secrets
import socket
import struct
import threading
import time

from . import steam, system
from .extras import TileView
from .util import Trouble, log, spawn

PORT = 47801
PLUGIN_PAGE = "https://github.com/truckermudgeon/scs-sdk-plugin/releases"
BRIDGE_PAGE = "https://github.com/Spacefreak18/simshmbridge"
SHARED = "/dev/shm"
_most = "ETS2, ATS, Forza, BeamNG, LFS, Assetto Corsa"
READINGS = [("speed", "Speed in km/h (%s)" % _most, "Speed"), ("mph", "Speed in mph (%s)" % _most, "Speed"), ("gear", "Gear (%s)" % _most, "Gear"),
            ("rpm", "Engine revs (%s)" % _most, "Revs"), ("fuel", "Fuel (%s, Elite)" % _most, "Fuel"), ("place", "Race position (Forza)", "Position"),
            ("left", "Distance left (km in ETS2, miles in ATS)", "To go"), ("leftmi", "Distance left in miles (ETS2, ATS)", "To go"),
            ("limit", "Speed limit (km/h in ETS2, mph in ATS)", "Limit"), ("limitmph", "Speed limit in mph (ETS2, ATS)", "Limit"), ("rest", "Time until rest (ETS2, ATS)", "Rest in"),
            ("health", "Health (CS2)", "Health"), ("armour", "Armour (CS2)", "Armour"), ("ammo", "Ammo (CS2)", "Ammo"), ("money", "Money (CS2)", "Money"),
            ("kd", "Kills and deaths (CS2)", "K / D"), ("score", "Score (CS2)", "Score"), ("cargo", "Cargo (Elite)", "Cargo"), ("credits", "Credits (Elite)", "Credits")]


def whole(n):
    return "%d" % round(n) if n == n and abs(n) != float("inf") else "--"


class Readings:
    """What one game last said: a tile for each of its readings."""

    def __init__(self, game, short):
        self.game, self.short, self.at, self.all = game, short, time.monotonic(), {}       # short goes on every tile, before what it says itself

    def set(self, what, value, detail="", bar=-1, lit=False):
        self.all[what] = TileView(value, self.short + ", " + detail if detail else self.game, -1 if bar < 0 or bar != bar else min(100, round(bar)), lit)

    def speed(self, metres, detail="", lit=False):
        self.set("speed", whole(abs(metres) * 3.6), detail or "km/h", lit=lit)
        self.set("mph", whole(abs(metres) * 2.236936), "mph", lit=lit)

    def rpm(self, rpm, most):
        """Lit near the top, as a shift light."""
        self.set("rpm", whole(rpm), "rpm", rpm * 100 / most if most > 0 else -1, most > 0 and rpm > most * 0.93)

    def gear(self, n):
        self.set("gear", "R" if n < 0 else "N" if n == 0 else str(n))

    def fuel(self, part, detail=""):
        """As a part of a full tank."""
        self.set("fuel", whole(part * 100) + "%", detail, part * 100, part < 0.15)


# ---- Packets ----

def _f(b, at):
    return struct.unpack_from("<f", b, at)[0]


def _i(b, at):
    return struct.unpack_from("<i", b, at)[0]


def packet(b):
    """Told apart by length. None for one that is not known, or that comes from a menu."""
    if len(b) in (92, 96):
        return outgauge(b)
    # Forza Horizon puts twelve more bytes in the middle than Motorsport does.
    return forza(b, 12) if len(b) in (323, 324) else forza(b, 0) if len(b) in (311, 331) else None


def forza(b, more):
    if _i(b, 0) != 1:
        return None
    r = Readings("Forza", "Forza")
    r.speed(_f(b, 244 + more))
    r.rpm(_f(b, 16), _f(b, 8))
    r.fuel(_f(b, 276 + more))
    gear, place, lap = b[307 + more], b[302 + more], struct.unpack_from("<H", b, 300 + more)[0]
    if gear <= 10:
        r.gear(gear or -1)
    else:
        r.set("gear", "-")      # 11 is between gears
    r.set("place", str(place) if place else "--", "Lap %d" % (lap + 1) if place else "Not racing")
    return r


def outgauge(b):
    r = Readings("BeamNG.drive", "BeamNG") if b[4:8] == b"beam" else Readings("Live for Speed", "LFS")
    r.speed(_f(b, 12))
    r.set("rpm", whole(_f(b, 16)), "rpm", lit=bool(_i(b, 44) & 1))      # it does not say what the most is, but does say when to change gear
    r.gear(b[10] - 1)
    r.fuel(_f(b, 28))
    return r


# ---- Counter-Strike ----

CONFIG = "gamestate_integration_hobodeck.cfg"


def cs_folder():
    where = steam.folder("730")
    path = where and os.path.join(where, "game/csgo/cfg")
    return path if path and os.path.isdir(path) else None


def token():
    """The word in that file which the game must send with everything, or None when it is not set up."""
    where = cs_folder()
    m = re.search(r'"token"\s+"([0-9a-f]{32})"', system.read(os.path.join(where, CONFIG)) or "") if where else None
    return m and m.group(1)


def set_up_cs(on):
    """A small file in the game's own folder, which is how Valve means it to be done."""
    where = cs_folder()
    if not where:
        raise Trouble("Counter-Strike 2 was not found")
    path = os.path.join(where, CONFIG)
    if not on:
        if os.path.exists(path):
            os.remove(path)
        return
    data = "".join('  "%s" "1"\n' % d for d in ("provider", "map", "round", "player_id", "player_state", "player_weapons", "player_match_stats"))
    with open(path, "w", encoding="utf-8") as f:
        f.write('"HoboDeck"\n{\n "uri" "http://127.0.0.1:%d"\n "timeout" "5.0"\n "buffer" "0.1"\n "throttle" "0.2"\n "heartbeat" "5.0"\n'
                ' "auth"\n {\n  "token" "%s"\n }\n "data"\n {\n%s }\n}\n' % (PORT, secrets.token_hex(16), data))


def _map(o, name):
    v = o.get(name) if isinstance(o, dict) else None
    return v if isinstance(v, dict) else {}


def _int(o, name):
    v = o.get(name)
    return int(v) if isinstance(v, (int, float)) else 0


class CounterStrike:
    own = None      # kills, deaths and assists; while dead, the game reports whoever is being watched

    def read(self, text, word):
        """None for a post that is not from the copy of the game that was set up here."""
        try:
            all_ = json.loads(text)
        except (ValueError, RecursionError):
            return None
        said = _map(all_, "auth").get("token")
        if not word or not isinstance(said, str) or not secrets.compare_digest(said.encode(), word.encode()):
            return None
        r, player, where = Readings("Counter-Strike 2", "CS2"), _map(all_, "player"), _map(all_, "map")
        if not where:
            self.own = None      # in the menus
            return r
        state, stats = _map(player, "state"), _map(player, "match_stats")
        me = player.get("steamid") == _map(all_, "provider").get("steamid")
        watching = "" if me else "Watching"
        if state:
            health, armour = _int(state, "health"), _int(state, "armor")
            r.set("health", str(health), watching, health, 0 < health <= 30)
            r.set("armour", str(armour), "with helmet" if state.get("helmet") is True else "no helmet", armour)
            r.set("money", "$%d" % _int(state, "money"), watching)
        r.set("ammo", "--")
        for w in _map(player, "weapons").values():
            if isinstance(w, dict) and w.get("state") in ("active", "reloading") and "ammo_clip" in w:
                clip, most = _int(w, "ammo_clip"), _int(w, "ammo_clip_max")
                r.set("ammo", str(clip), "Reloading" if w["state"] == "reloading" else "%d more" % _int(w, "ammo_reserve"), clip * 100 / most if most else -1, most > 0 and clip * 5 <= most)
        if me and stats:
            self.own = [_int(stats, k) for k in ("kills", "deaths", "assists")]
        o, planted = self.own, _map(all_, "round").get("bomb") == "planted"
        r.set("kd", "%d/%d" % (o[0], o[1]) if o else "--", "%d assist%s" % (o[2], "" if o[2] == 1 else "s") if o else "")
        r.set("score", "%d-%d" % (_int(_map(where, "team_ct"), "score"), _int(_map(where, "team_t"), "score")), "Bomb planted" if planted else "CT - T", lit=planted)
        return r


# ---- Games with something to look at ----

def shared(name, size):
    """A named block of memory that a game shares on purpose, or None while it is not there."""
    try:
        with open(os.path.join(SHARED, name), "rb") as f:
            b = f.read(size)
        return b if len(b) == size else None
    except OSError:
        return None


def hours(seconds):
    m = int(seconds // 60)
    return "%dh %dm" % (m // 60, m % 60) if m >= 60 else "%dm" % m


def truck(b):
    """Offsets from scs-telemetry-common.hpp, which have been the same since its version 10."""
    if not b or not b[0] or not 10 <= _i(b, 40) <= 19:
        return None
    american = _i(b, 52) == 2
    r = Readings("American Truck", "ATS") if american else Readings("Euro Truck", "ETS2")
    speed, limit, tank, fuel = _f(b, 948), _f(b, 1068), _f(b, 704), _f(b, 1000)
    fast = limit > 0 and speed > limit + 1.5
    r.speed(speed, "limit %s km/h" % whole(limit * 3.6) if limit > 0 else "", fast)
    if limit > 0:
        r.set("mph", whole(abs(speed) * 2.236936), "limit %s mph" % whole(limit * 2.236936), lit=fast)
    r.gear(_i(b, 508))
    r.rpm(_f(b, 952), _f(b, 740))
    if tank > 0:
        r.fuel(fuel / tank, whole(fuel) + " L")
    metres, seconds, rest = _f(b, 1060), _f(b, 1064), _i(b, 500)
    for left, top, miles in (("left", "limit", american), ("leftmi", "limitmph", True)):
        if metres > 0:
            r.set(left, whole(metres / (1609.344 if miles else 1000)) + (" mi" if miles else " km"), hours(max(0, min(1e6, seconds))))
        else:
            r.set(left, "--", "No route")
        r.set(top, whole(limit * (2.236936 if miles else 3.6)) if limit > 0 else "--", ("mph" if miles else "km/h") if limit > 0 else "None", lit=fast)
    r.set("rest", "Now" if rest < 0 else hours(rest * 60), lit=rest < 60)
    return r


def assetto(b):
    r = Readings("Assetto Corsa", "Assetto Corsa")
    r.speed(_f(b, 28) / 3.6)
    r.set("rpm", str(_i(b, 20)), "rpm")
    r.gear(_i(b, 16) - 1)
    r.set("fuel", "%.1f" % _f(b, 12), "litres")
    return r


def assetto_now():
    b, status = shared("acpmf_physics", 32), shared("acpmf_graphics", 8)
    return assetto(b) if b and status and _i(status, 4) == 2 else None      # 2: driving


ELITE = "steamapps/compatdata/359320/pfx/drive_c/users/steamuser/Saved Games/Frontier Developments/Elite Dangerous/Status.json"


def elite(text):
    try:
        all_ = json.loads(text)
    except ValueError:
        return None      # half written
    if not isinstance(all_, dict):
        return None
    r, fuel, n = Readings("Elite Dangerous", "Elite"), _map(all_, "Fuel"), lambda v: isinstance(v, (int, float))
    if n(fuel.get("FuelMain")):
        r.set("fuel", "%.1f" % fuel["FuelMain"], "tonnes")
    if n(all_.get("Cargo")):
        r.set("cargo", whole(all_["Cargo"]), "tonnes")
    if n(all_.get("Balance")):
        c = all_["Balance"]
        r.set("credits", "%.2f bn" % (c / 1e9) if c >= 1e9 else "%.1f m" % (c / 1e6) if c >= 1e6 else "{:,}".format(round(c)), "credits")
    return r


class GameData:
    def __init__(self, playing, port=PORT):
        self.playing, self.port = playing, port        # gives the game being played, whether or not it has anything to say
        self.gate = threading.Lock()
        self.posted = self.sent = self.found = self.trouble = None
        self.looked = -1
        self.listening = False
        self.cs = CounterStrike()
        self.word, self.word_at = None, -1000

    def _token(self):
        now = time.monotonic()
        if now - self.word_at > 30:
            self.word, self.word_at = token(), now
        return self.word

    def forget_token(self):
        self.word_at = -1000

    def describe(self, arg):
        self.listen()
        r = self.now()
        if not r:
            return TileView("--", self.trouble or self.silent())
        return r.all.get(arg) or TileView("--", "Not in " + r.short)

    def silent(self):
        """What to show while nothing is heard: which game that is about, and what it needs."""
        g = self.playing()
        if not g:
            return "No game running"
        exe = re.sub(r"\.exe$", "", g["exe"].lower())
        for start, says in (("eurotrucks2", "ETS2: needs its plugin"), ("amtrucks", "ATS: needs its plugin"), ("forza", "Forza: Data Out is off"), ("beamng", "BeamNG: OutGauge off"),
                            ("lfs", "LFS: OutGauge is off"), ("elitedangerous64", "Elite: waiting"), ("acs", "AC: needs its bridge"), ("ac2", "ACC: needs its bridge")):
            if exe.startswith(start) if len(start) > 4 else exe == start:
                return says
        if exe in ("cs2", "cs2.sh"):
            return "CS2: waiting" if self._token() else "CS2: set it up first"
        none = "Not in " + g["name"]
        return none if len(none) <= 22 else "Not in this game"

    def now(self):
        """Whichever game is talking now, or None."""
        with self.gate:
            now = time.monotonic()
            for r, keep in ((self.posted, 15), (self.sent, 3)):
                if r and now - r.at < keep:
                    return r
            # Several tiles are drawn at once, and one look will do for all of them.
            if now - self.looked > 0.15:
                self.looked, self.found = now, None
                try:
                    self.found = truck(shared("SCSTelemetry", 1640)) or assetto_now() or self._elite()
                except (struct.error, ValueError, OverflowError) as e:
                    log("game data: %s" % e)
            return self.found

    def _elite(self):
        g = self.playing()
        if not g or not g["exe"].lower().startswith("elitedangerous64"):
            return None       # the file stays behind when the game closes
        for place in steam.libraries():
            text = system.read(os.path.join(place, ELITE))
            if text:
                return elite(text)
        return None

    def listen(self):
        with self.gate:
            if self.listening:
                return
            self.listening = True
        udp, tcp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM), socket.socket()
        try:
            tcp.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            udp.bind(("127.0.0.1", self.port))
            tcp.bind(("127.0.0.1", self.port))
            tcp.listen(4)
        except OSError as e:
            udp.close()
            tcp.close()
            self.trouble = "Port %d in use" % self.port
            log("game data: cannot listen, %s" % e)
            return
        self.sockets = udp, tcp
        spawn(self._packets, udp, name="game packets")
        spawn(self._posts, tcp, name="game posts")

    def _packets(self, udp):
        while True:
            try:
                r = packet(udp.recv(2048))
            except OSError:
                return
            except (struct.error, ValueError, OverflowError) as e:
                log("game packet: %s" % e)
                continue
            if r:
                self.sent = r

    def _posts(self, tcp):
        while True:
            try:
                c, _ = tcp.accept()
            except OSError:
                return
            spawn(self._post, c)

    def _post(self, c):
        """This is all of the web server that Counter-Strike needs."""
        try:
            with c:
                c.settimeout(5)
                f = c.makefile("rwb")
                head = b""
                while not head.endswith(b"\r\n\r\n"):
                    row = f.readline(8192)
                    if not row or len(head) > 8192:
                        return
                    head += row
                m = re.search(rb"(?im)^Content-Length:\s*(\d{1,7})\s*$", head)
                if not head.startswith(b"POST ") or not m or int(m.group(1)) > 1 << 20:
                    return
                if re.search(rb"(?im)^Expect:\s*100", head):
                    f.write(b"HTTP/1.1 100 Continue\r\n\r\n")
                    f.flush()
                r = self.cs.read(f.read(int(m.group(1))), self._token())
                f.write(b"HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")
                f.flush()
                if r:
                    self.posted = r
        except OSError:
            pass
        except Exception as e:
            log("game post: %s" % type(e).__name__)
