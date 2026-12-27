"""The game server tile: how many people are on a server and which map it is running, and a tap to join it. It asks the
server itself, as Steam's own server list does. Most games on Steam with servers of their own answer."""
import glob
import os
import re
import socket
import struct
import threading
import time
import unicodedata

from . import steam, system
from .extras import TileView
from .util import Latest, Trouble, spawn

ASK_FOR = 8      # seconds to tap again in
GAMES = {"dayz": "DayZ", "hlldir": "Hell Let Loose", "csgo": "Counter-Strike 2", "rust": "Rust", "arma3": "Arma 3", "garrysmod": "Garry's Mod", "tf": "Team Fortress 2"}


# ---- A tile's setting: address|name ----

def address_in(arg):
    return arg.split("|")[0].strip()


def name_in(arg):
    return arg.partition("|")[2]


def default_label(arg):
    return name_in(arg) or address_in(arg) or "Game server"


def typed(address, was):
    """The setting after typing an address: a name from the list belongs only to its own."""
    address = address.replace("|", "").strip()
    return was if address == address_in(was) else address


def split(address):
    """(host, port), or None. Addresses go into links, so nothing but these characters."""
    m = re.fullmatch(r"([A-Za-z0-9][A-Za-z0-9.\-]{0,250})(?::(\d{1,5}))?", address.strip(), re.ASCII)
    port = int(m.group(2) or 27015) if m else 0
    return (m.group(1), port) if 0 < port < 65536 else None


# ---- The servers Steam remembers: favourites, and those played on, newest first ----

def known():
    files = glob.glob(os.path.join(glob.escape(steam.root() or "/nowhere"), "userdata/*/7/remote/serverbrowser_hist.vdf"))
    return read(system.read(max(files, key=os.path.getmtime)) or "") if files else []      # the account used last


def read(text):
    all_, history = {}, text.lower().find('"history"')

    def value(block, name):
        m = re.search(r'"%s"\s+"((?:[^"\\]|\\.)*)"' % name, block, re.I)
        return re.sub(r"\\(.)", r"\1", m.group(1)) if m else ""
    for m in re.finditer(r"\{([^{}]*)\}", text):
        address, played = value(m.group(), "address"), value(m.group(), "LastPlayed")
        if split(address):
            s = all_.setdefault(address, {"address": address, "name": clean(value(m.group(), "name")), "played": 0, "favourite": False, "game": "", "said": None})
            s["played"] = max(s["played"], int(played) if played.isdigit() else 0)
            s["favourite"] |= history < 0 or m.start() < history
    return sorted(all_.values(), key=lambda s: (-s["played"], s["name"].lower()))


def clean(name):
    """Server names are full of decoration. | also separates the parts of a setting."""
    name = re.sub("[|\uFE31\u2502\u2503]", " ", name)
    name = "".join(" " if unicodedata.category(c)[0] == "C" or (unicodedata.category(c) == "So" and not "\u2460" <= c <= "\u24ff") else c for c in name)
    return " ".join(unicodedata.normalize("NFKC", name).replace("|", " ").split())      # a 6 in a circle becomes a plain 6


# ---- Asking a server ----

QUESTION = b"\xff\xff\xff\xffTSource Engine Query\0"


def ask(address, timeout=2.5):
    at = split(address)
    if not at:
        raise Trouble("Check address")
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as udp:
        udp.settimeout(timeout)
        try:
            udp.connect(at)      # so that nobody else's answer is taken
        except OSError:
            raise Trouble("Not found")
        send = QUESTION
        for tries in range(4):
            try:
                udp.send(send)
                got = udp.recv(65536)
            except OSError:
                if tries < 1:
                    continue
                raise Trouble("No answer")
            if len(got) >= 9 and got[4] == 0x41:
                send = QUESTION + got[5:9]     # it wants its number sent back first, to be sure of who is asking
                continue
            info = parse(got)
            if info:
                return info
    raise Trouble("No answer")


def parse(b):
    if len(b) < 12 or b[0] != 0xFF or b[4] != 0x49:
        return None

    def text(at):
        end = b.find(b"\0", at)
        end = len(b) if end < 0 else end
        return b[at:end].decode("utf-8", "replace"), end + 1
    s, at = {}, 6
    for k in ("name", "map", "folder", "game"):
        s[k], at = text(at)
    if at + 3 >= len(b):
        return None
    game, s["players"], s["max"] = struct.unpack_from("<HBB", b, at)
    _, at = text(at + 9)      # past bots, two kinds of system, a password, and cheat protection
    more = b[at] if at < len(b) else 0
    at += 1
    if more & 0x80:
        at += 2
    if more & 0x10:
        at += 8
    if more & 0x40:
        _, at = text(at + 2)
    if more & 0x20:
        _, at = text(at)
    if more & 1 and at + 8 <= len(b):
        game = struct.unpack_from("<Q", b, at)[0] & 0xFFFFFF      # newer games' numbers do not fit in the first place
    s["id"] = str(game) if game else ""
    return s


def map_name(s):
    """"chernarusplus" and "Kursk_N" are for the game, not for people. Empty when there is nothing sensible to say."""
    m, when = s["map"], ""
    if m.lower() in ("chernarusplus", "enoch"):
        return "Chernarus" if m.lower() == "chernarusplus" else "Livonia"
    if m.upper().startswith("DEV_"):
        return ""
    if s["folder"] == "hlldir" and m.endswith("_N"):
        m, when = m[:-2], " (night)"
    m = re.sub("([a-z])([A-Z])", r"\1 \2", m.rpartition("/")[2]).replace("_", " ").strip()
    return m[0].upper() + m[1:] + when if len(m) >= 3 else ""


# ---- The list to pick from. Steam keeps only addresses, so each server is asked what it is ----

def ask_all(all_):
    """Those that answer, by game: the game played last comes first, and so do its servers."""
    def one(s):
        try:
            s["said"] = ask(s["address"], 1.5)
        except Trouble:
            pass       # it is off or has moved
    for t in [spawn(one, s) for s in all_[:100]]:
        t.join()
    names, last = {g["id"]: g["name"] for g in steam.games()}, {}
    there = [s for s in all_[:100] if s["said"]]
    for s in there:
        said = s["said"]
        own = clean(said["game"])
        s["game"] = names.get(said["id"]) or GAMES.get(said["folder"].lower()) or (own if 0 < len(own) <= 30 else clean(said["folder"]))    # some put a message where their name should be
        s["name"] = clean(said["name"]) or s["name"]
        last[s["game"]] = max(last.get(s["game"], 0), s["played"])
    return sorted(there, key=lambda s: (-last[s["game"]], s["game"], -s["played"], s["name"]))


def line(s):
    return "%s%s%s (%d/%d)" % ("\u2605 " if s["favourite"] else "", s["game"] and s["game"] + ": ", s["name"], s["said"]["players"], s["said"]["max"])


class Servers:
    def __init__(self, playing):
        self.playing = playing        # gives the Steam game being played, or None
        self.seen = Latest(lambda: ask_all(known()), 60, 600, "servers")
        self.asked, self.gate = {}, threading.Lock()
        self.asked_by, self.asked_until = None, 0

    def list(self):
        """(setting, words), or None while they are still being asked."""
        got = self.seen.get()[0]
        return None if got is None else [(s["address"] + "|" + s["name"], line(s)) for s in got]

    def describe(self, arg, own_label):
        address = address_in(arg)
        if not address:
            return TileView("--", "Choose a server")
        with self.gate:
            latest = self.asked.setdefault(address, Latest(lambda: ask(address), 15, 60, "server"))
        s, error = latest.get()
        if not s:
            return TileView("--", error or "")
        free = s["max"] - s["players"]
        # Lit when it is worth joining: there are people on it, and room for one more.
        v = TileView("%d/%d" % (s["players"], s["max"]), map_name(s) or ("%d free" % free if free > 0 else "Full"),
                     min(100, s["players"] * 100 // s["max"]) if s["max"] else 0, s["players"] > 0 and free > 0)
        if own_label and name_in(arg) in ("", address):
            v.label = clean(s["name"]) or None
        return v

    def asks(self, tile):
        """Joining takes you out of whatever you are playing, so a tap during a game needs a second one."""
        return self.playing() is not None and (self.asked_by != tile or time.monotonic() > self.asked_until)

    def tap(self, tile, arg):
        if not address_in(arg):
            return "Choose a server"
        at = split(address_in(arg))
        if not at:
            return "Check address"
        if not steam.root():
            return "Steam not found"
        if self.asks(tile):
            self.asked_by, self.asked_until = tile, time.monotonic() + ASK_FOR
            return "Tap again to join"
        self.asked_by = None
        system.launch(["xdg-open", "steam://connect/%s:%d" % at])
        return "Joining"
