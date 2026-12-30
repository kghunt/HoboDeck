"""Clock, date, stopwatch, countdown, network speed, macros, toggles, web values and webhooks."""
import json
import math
import os
import re
import threading
import time
import urllib.error
import urllib.parse

from . import keys, second, sounds, system, tiles
from .util import Latest, Trouble, http, log, number, spawn, why


class TileView:
    """What a tile shows. label and icon, when set, are used instead of the tile's own."""

    def __init__(self, value="", detail="", bar=-1, lit=False, label=None, icon=None):
        self.value, self.detail, self.bar, self.lit, self.label, self.icon = value, detail, bar, lit, label, icon
        self.colour = -1        # instead of the tile's own


class Timing:
    started = before = 0.0
    running = done = beeped = False
    length, label = 0, ""          # a countdown's

    def elapsed(self):
        return self.before + (time.monotonic() - self.started if self.running else 0)


KINDS = ("clock", "date", "timer", "countdown", "net", "audioout", "macro", "toggle", "web", "webhook", "sound", "soundstop", "monitor")
TAPPABLE = ("timer", "countdown", "audioout", "macro", "toggle", "webhook", "sound", "soundstop", "monitor")


class Extras:
    """Stopwatches, countdowns and toggles are kept by tile id. They start afresh when HoboDeck restarts."""

    def __init__(self, audio, board, actions):
        self.audio, self.board, self.actions = audio, board, actions
        self.net = system.NetSpeed()
        self.second = second.SecondScreen()
        self.gate = threading.Lock()
        self.timing, self.toggles, self.fetches = {}, {}, {}
        self.announced = False      # an alert for countdowns makes the sound instead, whether or not the tile is on show

    def swap(self, a, b):
        """Two tiles have changed places: a running stopwatch or a lit toggle goes with its tile."""
        with self.gate:
            for d in (self.timing, self.toggles):
                swap(d, a, b)
        self.board.stop(a)
        self.board.stop(b)

    def tap(self, tile, t):
        """Runs a tap. Returns a short note to show for a moment, or None."""
        kind, arg = t["Kind"], t["Arg"]
        if kind in ("timer", "countdown"):
            with self.gate:
                x = self.timing.setdefault(tile, Timing())
                if kind == "timer":   # tap to start, tap to pause, tap again to reset
                    if x.running:
                        x.before, x.running = x.elapsed(), False
                    elif x.before:
                        x.before = 0
                    else:
                        x.started, x.running = time.monotonic(), True
                elif x.running or x.done:
                    self.timing[tile] = Timing()
                else:
                    x.started, x.running, x.length, x.label = time.monotonic(), True, duration(arg), tiles.label(t)
        elif kind == "audioout":
            return self.audio.next_output(arg)
        elif kind == "macro":
            return self.run(arg)
        elif kind == "webhook":
            return send_webhook(arg)
        elif kind == "monitor":
            return self.second.tap(arg)
        elif kind == "sound":
            return self.board.tap(tile, arg)
        elif kind == "soundstop":
            self.board.stop_all()
        elif kind == "toggle":
            with self.gate:
                on = self.toggles[tile] = not self.toggles.get(tile, False)
            return self.run(halves(arg)[0 if on else 1])
        return None

    def just_done(self):
        """The names of the countdowns that have finished since the last look."""
        done = []
        with self.gate:
            for x in self.timing.values():
                if x.length and not x.beeped and (x.done or (x.running and x.elapsed() >= x.length)):
                    x.running, x.done, x.beeped = False, True, True
                    done.append(x.label)
        return done

    def describe(self, tile, t):
        kind, arg, v = t["Kind"], t["Arg"], TileView()
        if kind == "clock":
            v.value = time.strftime("%I:%M %p").lstrip("0") if arg == "12h" else time.strftime("%H:%M")
            v.detail = time.strftime("%a ") + str(time.localtime().tm_mday) + time.strftime(" %b")
        elif kind == "monitor":
            v.detail = self.second.detail(arg)
        elif kind == "date":
            v.value, v.detail = str(time.localtime().tm_mday) + time.strftime(" %b"), time.strftime("%Y")
        elif kind == "timer":
            with self.gate:
                x = self.timing.get(tile) or Timing()
                v.value, v.lit = clock(x.elapsed()), x.running
                v.detail = "Tap to pause" if x.running else "Tap to reset" if x.before else "Tap to start"
        elif kind == "countdown":
            length = duration(arg)
            with self.gate:
                x = self.timing.get(tile) or Timing()
                left = length - x.elapsed()
                if x.running and left <= 0:
                    x.running, x.done = False, True
                if x.done:
                    v.value, v.detail, v.bar, v.lit = "0:00", "Done! Tap to reset", 0, True
                    if not x.beeped and not self.announced:
                        x.beeped = True
                        spawn(sounds.beep)
                else:
                    # Rounded up, so it shows 0:01 until the very end.
                    v.value, v.detail, v.bar = clock(math.ceil(left)), "Tap to cancel" if x.running else "Tap to start", round(100 * left / length)
        elif kind == "net":
            down, up = self.net.down, self.net.up
            if down is None:
                v.value = "--"
            elif arg == "up":
                v.value, v.detail = mbits(up), "Mb/s up"
            else:
                v.value, v.detail = mbits(down), "Mb/s down" + ("" if arg == "down" else ", %s up" % mbits(up))
        elif kind == "audioout":
            v.detail = self.audio.output_name() or "No output"
        elif kind == "sound":
            v.lit = self.board.is_playing(tile)
            v.detail = "Playing" if v.lit else ""
        elif kind == "webhook":
            r = parse_webhook(arg)
            v.detail = "%s %s" % (r[0], urllib.parse.urlsplit(r[1]).hostname) if r else "No address"
        elif kind == "toggle":
            v.lit = self.toggles.get(tile, False)
            v.detail = "On" if v.lit else "Off"
        elif kind == "web":
            address, path, detail = tiles.lines(arg)
            value, more, error = self.fetch(address, path, detail)
            v.value, v.detail, v.lit = ("--", error or "Loading", error is not None) if value is None else (value, more or "", False)
        return v

    # ---- Values from the web or a file ----

    def fetch(self, address, path, detail):
        """(value, value for the line under it, what went wrong)"""
        if not address:
            return None, None, "No address"
        with self.gate:
            if address not in self.fetches:
                web = re.match(r"https?://", address, re.I)
                self.fetches[address] = Latest(lambda: get_text(address, web), 10 if web else 2, 0, "web tile")
        text, error = self.fetches[address].get()
        if text is None:
            return None, None, error
        if not path and not detail:
            # Plain text: the first line, and the second as the detail. "value|detail" also works.
            rows = text.strip().split("\n")
            first, bar, rest = rows[0].partition("|")
            return first.strip(), rest.strip() if bar else rows[1].strip() if len(rows) > 1 else None, None
        try:
            data = json.loads(text)
        except ValueError:
            return None, None, "Not JSON"
        value = shown(find(data, path)) if path else ""
        return value, shown(find(data, detail)) if detail else None, "Not found" if value is None else None

    # ---- Macros: steps such as "keys Ctrl+C", "wait 500", "type hello", "open firefox", one per line ----

    def run(self, steps):
        for line in steps.split("\n"):
            word, _, rest = line.strip().partition(" ")
            word, rest = word.lower(), rest.strip()
            if word in ("", "---"):
                continue
            if word == "keys":
                keys.send(rest)
                time.sleep(0.03)
            elif word == "hold":
                held = hold(rest)
                if held:
                    keys.send(*held)
                    time.sleep(0.03)
            elif word == "wait":
                time.sleep(max(0, min(60000, int(rest) if rest.isdigit() else 0)) / 1000)
            elif word == "type":
                keys.type_text(rest)
            elif word in ("media", "open", "mute", "mic", "screenshot", "snip"):
                self.actions(word, rest)
            else:
                log("macro step not understood: %s" % word)


def hold(rest):
    """"W 800" as the key and how many seconds to hold it, or None."""
    key, _, ms = rest.rpartition(" ")
    return (key.strip(), int(ms) / 1000) if ms.isdigit() and 0 < int(ms) <= 60000 and keys.parse(key) else None


def problem(steps):
    """The first line of a macro that cannot be run, or None if all are fine."""
    for line in steps.split("\n"):
        word, _, rest = line.strip().partition(" ")
        word, rest = word.lower(), rest.strip()
        ok = word in ("", "---", "mute", "mic", "screenshot", "snip") or (word in ("type", "open") and rest) \
            or (word == "keys" and keys.parse(rest)) or (word == "wait" and rest.isdigit() and int(rest) <= 60000) \
            or (word == "hold" and hold(rest)) or (word == "media" and rest in dict(tiles.MEDIA))
        if not ok:
            return line.strip()
    return None


def halves(arg):
    """A toggle's steps: those before a line of --- turn it on, those after turn it off. Without one, the same both ways."""
    parts = re.split(r"(?m)^---.*$", arg, maxsplit=1)
    return parts if len(parts) == 2 else [arg, arg]


def swap(d, a, b):
    x, y = d.pop(a, None), d.pop(b, None)
    if x is not None:
        d[b] = x
    if y is not None:
        d[a] = y


def clock(seconds):
    s = max(0, int(seconds))
    return "%d:%02d:%02d" % (s // 3600, s // 60 % 60, s % 60) if s >= 3600 else "%d:%02d" % (s // 60, s % 60)


def mbits(rate):
    mb = rate * 8 / 1e6
    return "%.*f" % (1 if mb < 10 else 0, mb)


def duration(text):
    """Seconds in "5:00", "1:30:00", "90" (seconds) or "10m"; five minutes if it cannot be read."""
    text = text.strip().lower()
    m = re.fullmatch(r"(\d+(?:\.\d+)?)\s*([hms]?)", text)
    if m:
        total = float(m.group(1)) * {"h": 3600, "m": 60}.get(m.group(2), 1)
    elif re.fullmatch(r"\d+(:\d+){1,2}", text):
        total = 0
        for p in text.split(":"):
            total = total * 60 + int(p)
    else:
        total = 0
    return total or 300


def get_text(address, web):
    if web:
        return http("GET", address, limit=1 << 20).decode("utf-8", "replace")
    try:
        with open(os.path.expanduser(os.path.expandvars(address.strip('"'))), encoding="utf-8-sig", errors="replace") as f:
            return f.read(1 << 20)
    except FileNotFoundError:
        raise Trouble("No such file")


def find(data, path):
    """Follows a path such as current.temperature_2m, items[0].name or items.0.name."""
    for part in path.replace("[", ".").replace("]", "").split("."):
        part = part.strip()
        if not part:
            continue
        if isinstance(data, dict) and part in data:
            data = data[part]
        elif isinstance(data, list) and part.isdigit() and int(part) < len(data):
            data = data[int(part)]
        else:
            return None
    return data


def shown(o):
    if o is None:
        return None
    if isinstance(o, bool):
        return "Yes" if o else "No"
    if isinstance(o, float):
        return number(o, 0 if abs(o) >= 100 else 1 if abs(o) >= 10 else 2)
    return "..." if isinstance(o, (dict, list)) else str(o)


def parse_webhook(arg):
    """(method, address, headers, body) from what is written like an HTTP message, or None."""
    head, _, body = arg.strip().partition("\n\n")
    rows = head.split("\n")
    m = re.fullmatch(r"(?:([A-Za-z]+)\s+)?(https?://\S+)", rows[0].strip(), re.I)
    if not m or not urllib.parse.urlsplit(m.group(2)).hostname:
        return None
    headers = {k.strip(): v.strip() for k, colon, v in (r.partition(":") for r in rows[1:]) if colon and k.strip()}
    return (m.group(1) or "POST").upper(), m.group(2), headers, body.strip()


def send_webhook(arg):
    r = parse_webhook(arg)
    if not r:
        return "No address"
    method, url, headers, body = r
    if body and not any(k.lower() == "content-type" for k in headers):
        headers["Content-Type"] = "application/json" if body[0] in "{[" else "text/plain; charset=utf-8"
    try:
        http(method, url, body.encode() if body and method != "GET" else None, headers)
        note = "Sent"
    except urllib.error.HTTPError as e:
        note = "Error %d" % e.code
    except Exception as e:
        note = why(e)
    log("webhook %s %s: %s" % (method, urllib.parse.urlsplit(url).hostname, note))
    return note
