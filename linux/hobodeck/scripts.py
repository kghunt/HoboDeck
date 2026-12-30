"""Tiles that scripts fill in. Those on this PC run hobodeck --tile "Name" "Value" "Detail", which comes through the socket in push.py.

Other devices, such as Home Assistant, can send to a small web address instead. It is off until it is turned on, wants a key with
everything, and only listens to private addresses. Whichever way they come, scripts can only show things: they cannot run anything."""
import hmac
import ipaddress
import json
import math
import os
import secrets
import socket
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

from . import config as settings
from . import tiles
from .extras import TileView
from .live import Item
from .util import CONFIG_DIR, log, spawn

USAGE = ('hobodeck --tile "Name" ["Value"] ["Detail"] [--bar 0-100] [--colour blue|orange|green|red|purple|teal] '
         '[--lit] [--seconds 3600] [--page "Page"] [--clear]')
PORT, MOST, LONGEST, BUSIEST = 47802, 100, 16384, 16
NEAR = [ipaddress.ip_network(n) for n in ("127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16", "100.64.0.0/10")]
COLOURS = [c.lower() for c in tiles.COLOURS]
WRONG_COLOUR = "The colours are " + ", ".join(COLOURS)


def percent(text):
    try:
        n = float(str(text).strip().rstrip("%"))
    except ValueError:
        n = math.nan
    if not math.isfinite(n):
        raise ValueError
    return round(max(0, min(100, n)))


def parse(args):
    """What the words after --tile ask for. A ValueError says what is wrong with them."""
    t = {"Tile": "", "Page": "", "Value": "", "Detail": "", "Bar": -1, "Colour": -1, "Lit": False, "Clear": False, "Seconds": 0}
    words, rest = [], iter(args[args.index("--tile") + 1:])
    for a in rest:
        if not a.startswith("--") or a == "--":
            words.append(a)
        elif a in ("--lit", "--clear"):
            t[a[2:].title()] = True
        elif a in ("--colour", "--color", "--bar", "--seconds", "--page"):
            value = next(rest, None)
            if value is None:
                raise ValueError(a + " needs a value after it")
            if a == "--bar":
                try:
                    t["Bar"] = percent(value)
                except ValueError:
                    raise ValueError("--bar needs a number from 0 to 100") from None
            elif a == "--page":
                t["Page"] = value
            elif a == "--seconds":
                if not value.isdecimal():
                    raise ValueError("--seconds needs a whole number")
                t["Seconds"] = int(value)
            elif value.strip().lower() in COLOURS:
                t["Colour"] = COLOURS.index(value.strip().lower())
            else:
                raise ValueError(WRONG_COLOUR)
        else:
            raise ValueError("There is no option " + a)
    if len(words) > 3:
        raise ValueError("Put quotes round the name, the value and the detail")
    if (not words or not words[0].strip()) and not (t["Clear"] and t["Page"].strip()):
        raise ValueError("It needs the tile's name")
    t.update(zip(("Tile", "Value", "Detail"), words))
    return t


def tidy(t):
    """Nothing in it is trusted. A ValueError says what is wrong with it."""
    words = {k: t.get(k) if isinstance(t.get(k), str) else "" for k in ("Tile", "Page", "Value", "Detail")}
    whole = {k: t.get(k) if type(t.get(k)) is int else -1 for k in ("Bar", "Colour", "Seconds", "At")}
    name, page = words["Tile"].strip(), words["Page"].strip()       # the live page it is for, or nothing for a tile the user has put somewhere
    if not name and not (page and t.get("Clear") is True):
        raise ValueError("It needs the tile's name")
    if len(name) > 60 or len(page) > 60:
        raise ValueError("That name is too long")
    return {"Tile": name, "Page": page, "Value": words["Value"][:100], "Detail": words["Detail"][:100], "Bar": max(-1, min(100, whole["Bar"])),
            "Colour": whole["Colour"] if 0 <= whole["Colour"] < 6 else -1, "Lit": t.get("Lit") is True, "Clear": t.get("Clear") is True,
            "Seconds": max(0, whole["Seconds"]), "At": max(0, whole["At"])}


def key_of(t):
    """The same name can be on different pages."""
    return (t["Page"] + "\n" + t["Tile"] if t["Page"] else t["Tile"]).lower()


def word(o, name):
    """Home Assistant's templates send figures and yes or no as text, so either will do."""
    v = o.get(name)
    if isinstance(v, bool):
        return "true" if v else "false"
    if isinstance(v, float) and v.is_integer():
        v = int(v)
    return str(v).strip() if isinstance(v, (str, int, float)) else ""


def yes(o, name, usual=False):
    w = word(o, name).lower()
    return usual if not w else w in ("true", "on", "yes", "1")


def new_key():
    return secrets.token_hex(16)


def address():
    """This PC's address on the network it reaches the internet through. Nothing is sent."""
    try:
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
            s.connect(("192.0.2.1", 9))
            return s.getsockname()[0]
    except OSError:
        return "127.0.0.1"


def for_home_assistant(where, key):
    def one(name, needs, maybe):
        fields = ", ".join(["'%s': %s" % (needs, needs)] + ["'%s': %s | default('')" % (f, f) for f in maybe])
        return ('  hobodeck_%s:\n    url: "%s/%s"\n    method: post\n    content_type: "application/json"\n    headers:\n      authorization: "Bearer %s"\n'
                '    payload: >-\n      {{ {%s} | to_json }}\n' % (name, where, name, key, fields))
    return "rest_command:\n" + one("tile", "name", ("value", "detail", "bar", "colour", "lit", "seconds", "clear")) \
        + one("alert", "title", ("text", "colour", "seconds", "sound", "flash", "buttons"))


class Scripts:
    def __init__(self, config, changed=lambda: None, show=None, port=PORT, file=None):
        """show(message, seconds) puts an alert on the deck, or raises a ValueError with the reason."""
        self.config, self.changed, self.show, self.port = config, changed, show, port
        self.file = file or os.path.join(os.path.dirname(config.path) if getattr(config, "path", None) else CONFIG_DIR, "scripts.json")
        self.gate, self.writing, self.saving = threading.RLock(), threading.Lock(), None
        self.tiles, self.server, self.trouble = {}, None, None
        try:
            with open(self.file, encoding="utf-8") as f:
                for t in map(tidy, json.load(f)):
                    self.tiles[key_of(t)] = t
        except FileNotFoundError:
            pass
        except (OSError, ValueError, AttributeError, TypeError) as e:
            log("script tiles: %s" % e)

    # ---- What they show ----

    def set(self, t):
        """Takes the place of what that tile said before. A ValueError says what is wrong with it."""
        t = tidy(t)
        with self.gate:
            if t["Clear"] and not t["Tile"]:
                self.tiles = {k: x for k, x in self.tiles.items() if x["Page"].lower() != t["Page"].lower()}
            elif t["Clear"]:
                self.tiles.pop(key_of(t), None)
            else:
                if key_of(t) not in self.tiles and len(self.tiles) >= MOST:
                    del self.tiles[min(self.tiles, key=lambda k: self.tiles[k]["At"])]
                t["At"] = int(time.time())
                self.tiles[key_of(t)] = t
            if not self.saving:
                self.saving = threading.Timer(5, self.save)      # some are sent every second
                self.saving.daemon = True
                self.saving.start()
        self.changed()

    def save(self):
        """Keeps them for the next start, as a nightly script will not say it again until tonight."""
        with self.writing:
            with self.gate:
                if not self.saving:
                    return
                self.saving.cancel()
                self.saving, all_ = None, list(self.tiles.values())
            try:
                settings.write_private(self.file, all_)
            except OSError as e:
                log("script tiles: %s" % e)

    def describe(self, name):
        if not name.strip():
            return TileView(detail="Give it a name")
        with self.gate:
            t = self.tiles.get(name.strip().lower())
        if not t:
            return TileView("--", "Nothing sent yet")
        if t["Seconds"] and time.time() - t["At"] > t["Seconds"]:
            return TileView("--", "No news lately")
        v = TileView(t["Value"], t["Detail"], t["Bar"], t["Lit"])
        v.colour = t["Colour"]
        return v

    def items(self, page):
        """(those sent for a live page, by name, and why there are none). One that has had no news for as long as it said leaves."""
        page, now = page.strip().lower(), time.time()
        with self.gate:
            its = [t for t in self.tiles.values() if t["Page"] and t["Page"].lower() == page and not (t["Seconds"] and now - t["At"] > t["Seconds"])]
        return [Item(t["Tile"].lower(), t["Tile"], t["Value"], t["Detail"], t["Bar"], t["Colour"], t["Lit"]) for t in sorted(its, key=lambda t: t["Tile"].lower())], "Nothing sent yet"

    def heard(self):
        """The names scripts have used, the latest first."""
        with self.gate:
            return [t["Tile"] for t in sorted(self.tiles.values(), key=lambda t: -t["At"]) if not t["Page"]]

    # ---- From other devices ----

    def status(self):
        return "Ready for scripts on this PC" if not self.config["ScriptsOn"] else self.trouble or "Open to your network"

    def listen(self):
        """Makes it as the settings say."""
        with self.gate:
            if self.config["ScriptsOn"] == bool(self.server):
                return
            if not self.config["ScriptsOn"]:
                self.stop()
                return
            try:
                self.server = Server(self)
            except OSError as e:
                self.trouble = "Port %d is in use" % self.port
                log("scripts: cannot listen, %s" % e)
                return
            self.trouble = None
            spawn(self.server.serve_forever, name="scripts")

    def stop(self):
        s, self.server = self.server, None
        if s:
            s.shutdown()
            s.server_close()

    def take(self, path, text):
        """Does what a request asks. A ValueError says what is wrong with it, and a Busy that the deck is the trouble."""
        try:
            o = json.loads(text)
        except (ValueError, RecursionError):
            o = None
        if not isinstance(o, dict):
            raise ValueError("That is not JSON")
        o = {k.lower(): v for k, v in o.items()}
        colour = (word(o, "colour") or word(o, "color")).lower()
        if colour and colour not in COLOURS:
            raise ValueError(WRONG_COLOUR)
        colour, much = COLOURS.index(colour) if colour else -1, word(o, "seconds")
        try:
            seconds = int(float(much or 0))
            if not 0 <= seconds < 2 ** 31:
                raise ValueError
        except (ValueError, OverflowError):
            raise ValueError("seconds needs a whole number") from None
        if path == "/tile":
            bar = word(o, "bar")
            try:
                bar = -1 if not bar or bar.startswith("-") and percent(bar) == 0 else percent(bar)
            except ValueError:
                raise ValueError("bar needs a number from 0 to 100") from None
            self.set({"Tile": word(o, "name"), "Page": word(o, "page"), "Value": word(o, "value"), "Detail": word(o, "detail"), "Bar": bar, "Colour": colour,
                      "Lit": yes(o, "lit"), "Clear": yes(o, "clear"), "Seconds": seconds})
            return
        p = {"Title": word(o, "title"), "Text": word(o, "text"), "Colour": 3 if colour < 0 else colour, "Sound": yes(o, "sound"),
             "Flash": yes(o, "flash", True), "Buttons": o.get("buttons")}
        if not p["Title"]:
            raise ValueError("It needs a title")
        try:
            self.show(p, max(3, min(86400, seconds)) if much else 300)
        except ValueError as e:
            raise Busy(str(e)) from None


class Busy(Exception):
    pass


class Server(ThreadingHTTPServer):
    daemon_threads, allow_reuse_address = True, True

    def __init__(self, scripts):
        self.scripts, self.room = scripts, threading.BoundedSemaphore(BUSIEST)
        super().__init__(("0.0.0.0", scripts.port), Handler)

    def process_request(self, request, who):
        if not near(who[0]) or not self.room.acquire(blocking=False):
            self.close_request(request)      # at once, as this is the thread that takes the next one
            return
        super().process_request(request, who)

    def process_request_thread(self, request, who):
        late = threading.Timer(10, lambda: cut(request))        # one that dawdles is cut off
        late.daemon = True
        late.start()
        try:
            super().process_request_thread(request, who)
        finally:
            late.cancel()
            self.room.release()

    def shutdown_request(self, request):
        """Closing with something still unread would throw away the answer too, such as that the key is wrong."""
        try:
            request.shutdown(socket.SHUT_WR)
            request.settimeout(2)
            left = 1 << 18
            while left > 0:
                got = len(request.recv(4096))
                if not got:
                    break
                left -= got
        except OSError:
            pass
        self.close_request(request)

    def handle_error(self, request, who):
        pass        # it has gone, or was cut off


def cut(s):
    try:
        s.shutdown(socket.SHUT_RDWR)
    except OSError:
        pass


def near(who):
    """This PC, a home network, or a private one such as Tailscale: never the internet, even if a router lets it in."""
    return any(ipaddress.ip_address(who) in n for n in NEAR)


class Handler(BaseHTTPRequestHandler):
    protocol_version, server_version, sys_version = "HTTP/1.1", "HoboDeck", ""

    def log_message(self, *a):
        pass

    def answer(self, code, problem=None):
        body = json.dumps({"error": problem} if problem else {"ok": True}).encode()
        self.close_connection = True
        self.send_response(code)
        for k, v in (("Content-Type", "application/json"), ("Content-Length", str(len(body))), ("Connection", "close")):
            self.send_header(k, v)
        self.end_headers()
        self.wfile.write(body)

    def allowed(self):
        """The key comes first: without it, nothing else is read or said."""
        s = self.server.scripts
        key = s.config.secret("scripts")
        if key and hmac.compare_digest((self.headers.get("Authorization") or "").strip().encode("utf-8", "replace"), b"Bearer " + key.encode()):
            return True
        self.answer(401, "The key is missing or wrong")
        return False

    def handle_expect_100(self):
        return self.allowed() and super().handle_expect_100()

    def do_GET(self):
        if self.allowed():
            self.answer(405, "Use POST")

    do_PUT = do_DELETE = do_HEAD = do_PATCH = do_OPTIONS = do_GET

    def do_POST(self):
        if not self.allowed():
            return None
        path, length = self.path.rstrip("/"), self.headers.get("Content-Length") or ""
        if path not in ("/tile", "/alert"):
            return self.answer(404, "Send to /tile or /alert")
        if not (length.isascii() and length.isdecimal()):
            return self.answer(411, "It needs a Content-Length")
        if len(length) > 9 or int(length) > LONGEST:
            return self.answer(413, "That is too long")
        text = self.rfile.read(int(length))
        if len(text) < int(length):
            self.close_connection = True
            return None
        try:
            self.server.scripts.take(path, text.decode("utf-8", "replace"))
        except ValueError as e:
            return self.answer(400, str(e))
        except Busy as e:
            return self.answer(503, str(e))
        return self.answer(200)
