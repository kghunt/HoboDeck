"""Tile packs: tiles described in a file, added from a GitHub link. A pack has no code. It can only ask the web addresses it
lists, which are shown before it is added, and show the answers. docs/tile-packs.md explains how to write one."""
import gzip
import http.client
import io
import ipaddress
import json
import math
import os
import re
import socket
import threading
import time
import urllib.parse
from datetime import datetime, timedelta
from decimal import ROUND_HALF_UP, Decimal
from urllib.error import HTTPError

from . import tiles
from .extras import TileView, find, shown
from .live import Item
from .util import Latest, Trouble, ascii_text, field, log, number

FILE_NAME = "hobodeck-pack.json"
MOST = 200000


class Bad(ValueError):
    """Tells a pack's author what is wrong with it."""


def _str(o, name, most, needed, where):
    s = o.get(name) if isinstance(o, dict) else None
    if s is None:
        if needed:
            raise Bad('%s has no "%s"' % (where, name))
        return ""
    if not isinstance(s, str):
        raise Bad('"%s" in %s should be text' % (name, where))
    if len(s) > most:
        raise Bad('"%s" in %s is too long' % (name, where))
    return s


def _plain(o, name, most, needed, where):
    s = ascii_text(_str(o, name, most, needed, where)).replace("|", " ")
    if needed and not s:
        raise Bad('%s has no "%s"' % (where, name))
    return s


def _many(o, name, most):
    v = o.get(name)
    if v is None:
        return []
    if not isinstance(v, list):
        raise Bad('"%s" should be a list' % name)
    if len(v) > most:
        raise Bad('there can be at most %d in "%s"' % (most, name))
    return v


def _number(o, name, where):
    v = o.get(name) if isinstance(o, dict) else None
    if v is None:
        return None
    if isinstance(v, bool) or not isinstance(v, (int, float)):
        raise Bad('"%s" in %s should be a number' % (name, where))
    return v


def is_public(host):
    """Only names on the internet: never this PC, or anything else in the house."""
    return len(host) <= 100 and bool(re.fullmatch(r"([a-z0-9]([a-z0-9-]*[a-z0-9])?\.)+[a-z][a-z0-9-]*[a-z0-9]", host)) \
        and not re.search(r"\.(local|lan|home|internal|intranet|private|corp|localhost|localdomain|arpa|test|invalid|onion)\Z", host)


def as_text(v):
    """A value from JSON as Windows writes it, for comparing."""
    return "True" if v is True else "False" if v is False else str(v)


class Pack:
    def __init__(self, text):
        if len(text) > MOST:
            raise Bad("it is too big")
        try:
            o = json.loads(text)
        except (ValueError, RecursionError):
            o = None
        if not isinstance(o, dict):
            raise Bad("it is not valid JSON")
        self.name, self.about = _plain(o, "name", 40, True, "the pack"), _plain(o, "about", 200, False, "the pack")
        self.sites, self.settings, self.tiles, self.lists = [], [], [], []
        self.login = None       # made when something is refused, for the cookie it gives
        for s in _many(o, "sites", 10):
            site = s.lower() if isinstance(s, str) else ""
            if not is_public(site):
                raise Bad('"sites" should be names such as api.example.com, not "%s"' % field(site, 40))
            if site not in self.sites:
                self.sites.append(site)
        for s in _many(o, "settings", 10):
            one = {"id": _str(s, "id", 30, True, "a setting"), "hint": _plain(s, "hint", 160, False, "a setting")}
            if not re.fullmatch("[a-z][a-z0-9_]*", one["id"]) or one["id"] == "text":
                raise Bad('a setting\'s "id" should be small letters, and not "text"')
            if any(x["id"] == one["id"] for x in self.settings):
                raise Bad('two settings are called "%s"' % one["id"])
            where = 'setting "%s"' % one["id"]
            one["name"], kind = _plain(s, "name", 24, True, where), _str(s, "kind", 10, False, where)
            if kind not in ("", "secret", "address"):
                raise Bad('a setting\'s "kind" is "secret", "address" or left out')
            one.update(secret=kind == "secret", address=kind == "address", optional=s.get("optional") is True)
            self.settings.append(one)
        for t in _many(o, "tiles", 40):
            self.tiles.append(self._tile(t))
        for t in _many(o, "lists", 10):
            self.lists.append(self._tile(t, True))
        if not self.tiles and not self.lists:
            raise Bad("it has no tiles")
        if o.get("login") is not None:
            self.login = self._request(o["login"], False, '"login"', {"asks": ""})
        # Everything listed is shown to the user, so it has to be true.
        for site in self.sites:
            if not any(r["site"] == site for t in self.tiles + self.lists for r in requests(t)):
                raise Bad("no tile uses the site " + site)

    def _setting(self, name):
        return next((s for s in self.settings if s["id"] == name), None)

    def _tile(self, o, listed=False):
        """listed: it is a list, which fills a page. items is where they are, key what tells one from another, and empty what to say when there are none."""
        what = "list" if listed else "tile"
        t = {"id": _str(o, "id", 30, True, "a " + what), "show": None, "tap": None, "title": "", "value": "", "detail": "", "none": "", "bar": "", "full": 100, "lit": None,
             "every": 60, "done": "", "items": "", "key": "", "empty": "", "colour": -1, "cases": []}
        where = '%s "%s"' % (what, field(t["id"], 30))
        if not re.fullmatch("[a-z0-9_-]+", t["id"]):
            raise Bad('a %s\'s "id" should be small letters and numbers' % what)
        if any(x["id"] == t["id"] for x in (self.lists if listed else self.tiles)):
            raise Bad('two %ss are called "%s"' % (what, t["id"]))
        t["name"] = _plain(o, "name", 40, True, where)
        t["label"] = _plain(o, "label", 30, False, where) or field(t["name"], 30)
        t["asks"], t["icon"] = "" if listed else _plain(o, "asks", 80, False, where), _str(o, "icon", 6, False, where)
        if t["icon"] and not re.fullmatch("[gs]:[0-9A-Fa-f]{4}", t["icon"]):
            raise Bad('the "icon" in %s should be like g:E734' % where)
        show, tap = o.get("show"), o.get("tap")
        if listed and show is None:
            raise Bad('%s has no "show"' % where)
        if show is None and tap is None:
            raise Bad('%s has neither "show" nor "tap"' % where)
        if show is not None:
            t["show"] = self._request(show, True, '"show" in ' + where, t)
            t["title"] = _str(show, "label", 200, False, where)
            for k in ("value", "detail", "bar"):
                t[k] = _str(show, k, 200, False, where)
            t["none"] = _str(show, "none", 200, False, where)
            for k in ("title", "value", "detail", "none"):
                self._marks(t[k], t, where, False)
            every, lit, full = show.get("every"), show.get("lit"), _number(show, "full", where)
            # Something of the user's own can be asked more often than a website.
            t["every"] = max(5 if listed and t["show"]["site"] is None else 10, min(86400, every)) if type(every) is int else 10 if listed else 60
            if lit is not None:
                t["lit"] = self._test(lit, '"lit" in ' + where)
            t["full"] = 100 if full is None else full       # the number that is a whole bar
            if not t["full"] > 0:
                raise Bad('"full" in %s should be more than 0' % where)
            if listed:
                if not t["title"]:
                    raise Bad('"show" in %s has no "label"' % where)
                t["items"], t["key"] = _str(show, "items", 200, False, where), _str(show, "key", 200, True, '"show" in ' + where)
                t["empty"], t["colour"] = _plain(show, "empty", 22, False, where), self._colour(show, where)
                t["cases"] = [self._case(c, '"when" in ' + where, t) for c in _many(show, "when", 20)]
        if tap is not None:
            t["tap"], t["done"] = self._request(tap, False, '"tap" in ' + where, t), _plain(tap, "done", 22, False, where)
        return t

    @staticmethod
    def _test(o, where):
        """Something in an answer to go by: that it is there, is one of these, or is over or under a number."""
        wanted = o.get("is") if isinstance(o, dict) else None
        return {"path": o if isinstance(o, str) else _str(o, "value", 200, True, where),
                "is": None if wanted is None else [as_text(w).lower() for w in (wanted if isinstance(wanted, list) else [wanted])],
                "above": _number(o, "above", where), "below": _number(o, "below", where)}

    @staticmethod
    def _colour(o, where):
        s, names = _str(o, "colour", 10, False, where).lower(), [c.lower() for c in tiles.COLOURS]
        if s and s not in names:
            raise Bad('the "colour" in %s should be one of %s' % (where, ", ".join(names)))
        return names.index(s) if s else -1

    def _case(self, o, where, t):
        """What an item of a list shows and does instead, when its test is met. None is to leave as it was."""
        test = self._test(o, where)
        shows, tap = (o.get("show"), o.get("tap")) if isinstance(o, dict) else (None, None)
        lit = shows.get("lit") if isinstance(shows, dict) else None
        if lit is not None and not isinstance(lit, bool):
            raise Bad('"lit" in %s should be true or false' % where)
        c = {"test": test, "lit": lit, "colour": self._colour(shows, where), "value": None, "detail": None, "tap": None, "done": ""}
        for k in ("value", "detail"):
            if isinstance(shows, dict) and shows.get(k) is not None:
                c[k] = _str(shows, k, 200, False, where)
                self._marks(c[k], t, where, False)
        if tap is not None:
            c["tap"], c["done"] = self._request(tap, False, '"tap" in ' + where, t), _plain(tap, "done", 22, False, where)
        return c

    def _request(self, o, show, where, t):
        r = {"url": _str(o, "url", 1000, True, where), "method": _str(o, "method", 6, False, where) or ("GET" if show else "POST"), "site": None, "body": None, "json": False, "headers": {}}
        if r["method"] not in (("GET", "POST") if show else ("GET", "POST", "PUT", "PATCH", "DELETE")):
            raise Bad('the "method" of %s cannot be %s' % (where, field(r["method"], 6)))
        site, own = re.match(r"https://([^/?#]+)([/?]|\Z)", r["url"]), re.match(r"\{\{([a-z0-9_]+)\}\}([/?]|\Z)", r["url"])
        if site:
            r["site"] = site.group(1).lower()
            if r["site"] not in self.sites:
                raise Bad('the "url" of %s goes to %s, which is not in "sites"' % (where, field(r["site"], 60)))
        elif not own or not (self._setting(own.group(1)) or {}).get("address"):
            raise Bad('the "url" of %s should begin with https:// and one of its sites, or with an address setting' % where)
        self._marks(r["url"], t, where, True)
        body = o.get("body")
        if body is not None:
            r["json"] = not isinstance(body, str)
            r["body"] = json.dumps(body, ensure_ascii=False) if r["json"] else body
            if r["method"] == "GET":
                raise Bad('%s has a "body", so its "method" cannot be GET' % where)
            if len(r["body"]) > 4000:
                raise Bad('the "body" of %s is too long' % where)
            self._marks(r["body"], t, where, True)
        headers = o.get("headers")
        for k, v in headers.items() if isinstance(headers, dict) else ():
            if not re.fullmatch("[A-Za-z][A-Za-z0-9-]{0,60}", k) or not isinstance(v, str) or len(v) > 500 or re.search("[^ -~]", v):
                raise Bad("a header of %s is not one that can be sent" % where)
            if re.fullmatch("host|connection|content-length|transfer-encoding|expect|upgrade|te|trailer|date|range|referer|if-modified-since|cookie|keep-alive|proxy-.*", k, re.I):
                raise Bad("a pack cannot set the header " + k)
            self._marks(v, t, where, True)
            r["headers"][k] = v
        return r

    def _marks(self, s, t, where, sent):
        """Every {{mark}} must be a setting, or what the tile asks for. Keys can be sent but not shown."""
        for name in re.findall(r"\{\{(.*?)\}\}", s):
            known = self._setting(name)
            if not t["asks"] if name == "text" else not known:
                raise Bad("%s uses {{%s}}, which is not a setting%s" % (where, field(name, 30), ': the tile needs "asks"' if name == "text" else ""))
            if not sent and known and known["secret"]:
                raise Bad("%s would show the secret {{%s}}" % (where, name))

    def describe(self, before=None):
        """What the user is told before they add it."""
        short = lambda names: ", ".join(names) if len(names) <= 8 else ", ".join(names[:7]) + " and %d more" % (len(names) - 7)
        parts = [self.about] if self.about else []
        if self.tiles:
            parts.append("Tiles: " + short([t["name"] for t in self.tiles]))
        if self.lists:
            parts.append("Live pages: " + short([t["name"] for t in self.lists]))
        if self.sites:
            parts.append("It connects to:\n" + "\n".join("  " + s + ("   (NEW)" if before and s not in before.sites else "") for s in self.sites))
        own, asks = [s["name"] for s in self.settings if s["address"]], [s for s in self.settings if not s["address"]]
        if own:
            parts.append("It connects to an address you type: " + ", ".join(own))
        if asks:
            parts.append("It asks you for: " + ", ".join(s["name"] + (" (NEW)" if before and not before._setting(s["id"]) else "") for s in asks) + ". These are sent to the places above.")
        acts = [t["name"] for t in self.tiles + self.lists if any(r is not t["show"] for r in requests(t))]
        if acts:
            parts.append("These send something when you tap them: " + short(acts))
        return "\n\n".join(parts) + "\n\n"

    def missing(self, values):
        """The first setting that has not been filled in, or None."""
        return next((s["name"] for s in self.settings if not s["optional"] and not values.get(s["id"])), None)


def requests(t):
    return [r for r in [t["show"], t["tap"]] + [c["tap"] for c in t["cases"]] if r]


LIST_MARK = "*"     # after the name of a list, as a tile may be called the same


# ---- A tile's setting: <pack>#<tile>|<label>|<text> ----

def _part(arg, i):
    return (arg.split("|", 2) + ["", ""])[i]


def tile_in(arg):
    return _part(arg, 0)


def text_in(arg):
    return _part(arg, 2)


def setting(pack, t, text=""):
    return "%s#%s|%s|%s" % (pack, t["id"], t["label"], text)


def typed(arg, text):
    return "%s|%s|%s" % (_part(arg, 0), _part(arg, 1), text.strip())


def default_label(arg):
    return _part(arg, 1) or "Tile pack"


_known = {}      # tiles by their full names


def icon_for(arg):
    return _known.get(tile_in(arg), {}).get("icon") or "g:EA86"


def tappable(arg):
    return bool(_known.get(tile_in(arg), {}).get("tap"))


def address(text):
    """An address the user typed, tidied, or None."""
    text = text.strip().rstrip("/")
    if "://" not in text:
        text = "http://" + text
    if not re.fullmatch(r"https?://[A-Za-z0-9.:\[\]-]+", text):
        return None
    try:
        u = urllib.parse.urlsplit(text)
        return text if u.hostname and (u.port is None or u.port) else None
    except ValueError:
        return None


# ---- Getting one ----

def locate(link):
    """(id, address), from a link to a repository, a folder in one, or the file itself; or from a file on this PC, to try one out. Or None."""
    link = link.strip().strip('"')
    m = re.fullmatch(r"(?:https?://)?(?:www\.)?github\.com/([A-Za-z0-9-]{1,40})/([A-Za-z0-9._-]{1,100}?)(?:\.git)?(?:/(?:tree|blob)/([A-Za-z0-9._-]+)((?:/[A-Za-z0-9._-]+)*))?/?", link, re.I)
    if m:
        who, repo, branch, folder = m.group(1), m.group(2), m.group(3) or "HEAD", m.group(4) or ""
        if folder.endswith("/" + FILE_NAME):
            folder = folder[:-len(FILE_NAME) - 1]
        if not repo.strip(".") or not branch.strip(".") or re.search(r"/\.+(/|\Z)", folder):
            return None
        return (who + "/" + repo + folder).lower(), "https://raw.githubusercontent.com/%s/%s/%s%s/%s" % (who, repo, branch, folder, FILE_NAME)
    path = os.path.expanduser(link)
    if os.path.isabs(path) and path.lower().endswith(".json"):
        name = os.path.basename(os.path.dirname(path)) + "-" + os.path.splitext(os.path.basename(path))[0]
        return "file/" + re.sub("[^A-Za-z0-9._-]", "-", name).lower(), path
    return None


def fetch(where):
    if where.startswith("https://"):
        return send({"method": "GET", "site": "raw.githubusercontent.com", "json": False}, where, None, {})
    if os.path.getsize(where) > MOST:
        raise Bad("it is too big")
    with open(where, encoding="utf-8-sig") as f:
        return f.read()


# ---- Asking ----

def fill(s, values, how, item=None):
    """Puts the settings into a request, and for one about an item of a list what that has. how makes each safe for where it goes.
    Both at once, so that nothing in an answer can ask for a setting."""
    def one(m):
        if m.group(1) is None:
            v = item.at(m.group(2).strip())
            return "" if v is None else how(as_text(v))
        return how(values[m.group(1)]) if m.group(1) in values else ""
    return re.sub(r"\{\{(.*?)\}\}|\[\[(.+?)\]\](?!\])" if item else r"\{\{(.*?)\}\}", one, s)


def in_url(v):
    """Safe in an address: slashes stay, for things such as owner/name, but nothing can climb out of the path."""
    return "/".join("" if not x.strip(".") else urllib.parse.quote(x, safe="") for x in v.split("/"))


def in_house(ip):
    a = ipaddress.ip_address(ip.split("%")[0])
    a = getattr(a, "ipv4_mapped", None) or a
    return not a.is_global or a.is_multicast


def refused(e):
    return isinstance(e, HTTPError) and e.code in (401, 403)


def is_form(r):
    return any(k.lower() == "content-type" and v.lower().startswith("application/x-www-form-urlencoded") for k, v in r["headers"].items())


def bytes_as(n):
    """A number of bytes as 640 KB or 1.2 GB."""
    units = ["B", "KB", "MB", "GB", "TB"]
    while n >= 999.5 and len(units) > 1:
        n, units = n / 1024, units[1:]
    return number_as(n, "0.0" if units[0] != "B" and n < 9.95 else "0") + " " + units[0]


def number_as(n, how):
    return str(Decimal(repr(float(n))).quantize(Decimal(how), ROUND_HALF_UP))      # as Windows rounds


def send(r, url, body, headers, cookie=None, cookies=None):
    """cookies, if given, collects those that come back; cookie is what to send of them."""
    u = urllib.parse.urlsplit(url)
    if u.scheme not in ("http", "https") or not u.hostname:
        raise Trouble("Bad address")
    public = r["site"] is not None
    if public and (u.scheme != "https" or u.netloc.lower() != r["site"]):
        raise Trouble("Not allowed")
    c = (http.client.HTTPSConnection if u.scheme == "https" else http.client.HTTPConnection)(u.hostname, u.port, timeout=8)
    try:
        try:
            if public and any(in_house(a[4][0]) for a in socket.getaddrinfo(u.hostname, 443, type=socket.SOCK_STREAM)):
                raise Trouble("Not allowed")
            c.connect()
        except socket.gaierror:
            raise Trouble("Offline")
        if public and in_house(c.sock.getpeername()[0]):
            raise Trouble("Not allowed")
        h = {"User-Agent": "HoboDeck", "Accept": "application/json, text/plain, */*", "Accept-Encoding": "gzip", "Connection": "close"}
        if body is not None:
            h["Content-Type"] = "application/json" if r["json"] else "text/plain; charset=utf-8"
        for k, v in headers.items():
            h = {x: y for x, y in h.items() if x.lower() != k.lower()}
            h[k] = v
        if cookie:
            h["Cookie"] = cookie
        path = (u.path or "/") + ("?" + u.query if u.query else "")
        c.request(r["method"], path, b"" if body is None and r["method"] != "GET" else None if body is None else body.encode("utf-8", "replace"), h)
        a = c.getresponse()
        if a.status >= 400:
            raise HTTPError(u.hostname, a.status, a.reason, None, None)
        if a.status >= 300:
            raise Trouble("Sent elsewhere")      # it could lead anywhere
        if cookies is not None:
            cookies += [c for c in (v.split(";")[0].strip() for v in a.headers.get_all("Set-Cookie") or []) if re.fullmatch("[!-~ ]+=[!-~ ]+", c)]
        got, end = b"", time.monotonic() + 20
        while len(got) < 1 << 20 and (more := a.read1(65536)):
            got += more
            if time.monotonic() > end:
                raise Trouble("Timeout")
        if a.getheader("Content-Encoding", "").lower() == "gzip":
            got = gzip.GzipFile(fileobj=io.BytesIO(got)).read(1 << 20)
        return got.decode("utf-8-sig", "replace")
    finally:
        c.close()


def length(seconds):
    """Seconds as 1h 20m."""
    m = int(seconds / 60 + 0.5)
    return "<1m" if m < 1 else "%dm" % m if m < 60 else "%dh %dm" % (m // 60, m % 60) if m < 1440 else "%dd %dh" % (m // 1440, m % 1440 // 60)


def ends(seconds, start):
    """The time that is that far from when the answer came."""
    t = start + timedelta(seconds=seconds)
    days = (t.date() - start.date()).days
    if days >= 7:
        return "%d %s" % (t.day, "Jan Feb Mar Apr May Jun Jul Aug Sep Oct Nov Dec".split()[t.month - 1])
    return ("Mon Tue Wed Thu Fri Sat Sun".split()[t.weekday()] + " " if days else "") + t.strftime("%H:%M")


class Session:
    """Where a pack has logged in."""
    cookie, not_before = None, 0

    def __init__(self):
        self.gate = threading.Lock()


class Shared:
    text = failed = None
    at = -99.0

    def __init__(self):
        self.gate = threading.Lock()


class Answer:
    def __init__(self, text, item=None, at=None):
        """item: one thing from a list, instead of a whole answer."""
        self.text, self.at_, self.json = text, at or datetime.now(), item
        if at:
            return
        try:
            self.json = json.loads(text)
        except (ValueError, RecursionError):
            self.json = None

    def at(self, path):
        return self.text.strip().split("\n")[0].strip() if path == "." else find(self.json, path)

    def lacks(self, s):
        """Whether something it would show is not in the answer."""
        return any(self.at(m.partition("|")[0].strip()) is None for m in re.findall(r"\[\[(.+?)\]\](?!\])", s))

    def write(self, s, values):
        """[[path]] in a piece of text is what the answer has there, and [[path|0.0]] says how to write a number.
        The settings go in first, so that nothing in an answer can ask for one."""
        def one(m):
            path, _, how = m.group(1).partition("|")
            v = self.at(path.strip())
            if v is None:
                return "--"
            if how == "words":
                return as_text(v).replace("_", " ").strip().capitalize() or "--"
            try:
                n = float(v) if how and not isinstance(v, bool) and not isinstance(v, (list, dict)) else None
            except ValueError:
                n = None
            if n is not None and how in ("duration", "ends") and 0 <= n < 1e8:
                return length(n) if how == "duration" else ends(n, self.at_)
            if n is not None and how == "k":
                for size, letter in ((1e9, "b"), (1e6, "m"), (1e4, "k")):
                    if n >= size:
                        return number(n / {"b": 1e9, "m": 1e6, "k": 1e3}[letter], 1) + letter
                return "%d" % round(n)
            if n is not None and re.fullmatch(r"0(\.0{1,4})?", how) and abs(n) < 1e15:
                return number_as(n, how)
            if n is not None and how == "percent" and abs(n) < 1e6:
                return "%d%%" % math.floor(n * 100 + 1e-6)       # 99.9% is not done yet
            if n is not None and how == "bytes" and 0 <= n < 1e18:
                return bytes_as(n)
            return shown(v)
        return re.sub(r"\[\[(.+?)\]\](?!\])", one, fill(s, values, lambda v: v))

    def bar(self, t):
        try:
            return int(max(0, min(100, float(self.at(t["bar"])) * 100 / t["full"]))) if t["bar"] else -1
        except (TypeError, ValueError):
            return -1

    def meets(self, t):
        v = self.at(t["path"]) if t and t["path"] else None
        if v is None:
            return False
        s = as_text(v)
        if t["is"] is not None:
            return s.lower() in t["is"]
        try:
            n = None if isinstance(v, bool) else float(s)
        except ValueError:
            n = None
        if t["above"] is not None or t["below"] is not None:
            return n is not None and (t["above"] is None or n > t["above"]) and (t["below"] is None or n < t["below"])
        return n != 0 if n is not None else s != "" and s.lower() != "false"


class Packs:
    def __init__(self, config):
        self.config, self.gate = config, threading.RLock()
        self.read_from, self.read, self.latest = None, {}, {}
        self.shared = {}        # tiles that ask the same thing do it once between them
        self.sessions = {}      # where a pack has logged in, by what it sent to do so
        self.all()

    def all(self):
        """The packs that have been added, by id. Read again only when the list has changed."""
        global _known
        with self.gate:
            now = self.config["Packs"]
            if now is not self.read_from:
                fresh, known = {}, {}
                for s in now:
                    try:
                        p = fresh[s["Id"]] = Pack(s["Json"])
                        known.update({s["Id"] + "#" + t["id"]: t for t in p.tiles})
                        known.update({s["Id"] + "#" + t["id"] + LIST_MARK: t for t in p.lists})
                    except Bad as e:
                        log("tile pack %s: %s" % (s["Id"], e))
                self.latest, self.read_from, self.read, _known = {}, now, fresh, known
                self.shared = {}
            return self.read

    def status(self):
        n = len(self.all())
        return "%d added" % n if n else "None"

    def find(self, arg):
        """(pack's id, pack, tile), the last two None when they are not there."""
        pack, hash_, tile = tile_in(arg).partition("#")
        p = self.all().get(pack) if hash_ else None
        if p and tile.endswith(LIST_MARK):
            return pack, p, next((t for t in p.lists if t["id"] + LIST_MARK == tile), None)
        return pack, p, next((t for t in p.tiles if t["id"] == tile), None) if p else None

    def list(self):
        """(setting, name) of each tile, for the editor."""
        return [(setting(i, t), p.name + ": " + t["name"]) for i, p in self.all().items() for t in p.tiles]

    # ---- Settings: all of them are kept with the secrets, as some are keys ----

    def settings_of(self, pack):
        try:
            got = json.loads(self.config.secret("pack-" + pack) or "{}")
            return {k: v for k, v in got.items() if isinstance(v, str)}
        except (ValueError, AttributeError):
            return {}

    def save_settings(self, pack, values):
        self.config.set_secret("pack-" + pack, json.dumps(values))
        with self.gate:
            self.latest, self.shared = {}, {}      # it may have failed for want of a setting that is there now

    def add(self, pack, source, text):
        Pack(text)
        new = {"Id": pack, "Source": source, "Json": text}
        with self.config.gate:
            now = self.config["Packs"]
            self.config.set(Packs=[new if p["Id"] == pack else p for p in now] + ([] if any(p["Id"] == pack for p in now) else [new]))

    def remove(self, pack):
        self.config.set(Packs=[p for p in self.config["Packs"] if p["Id"] != pack])
        self.config.set_secret("pack-" + pack, "")

    # ---- Tiles ----

    @staticmethod
    def _prepare(r, values, item=None):
        """Fills in a request: (address, body, headers)."""
        url, start = r["url"], ""
        if r["site"] is None:
            # The address of the user's own is the one mark that may bring a host with it, and only at the start.
            name, url = url[2:].split("}}", 1)
            start = address(values[name])
            if not start:
                raise Trouble("Bad address")
        headers = {k: fill(v, values, lambda v: re.sub("[^ -~]", "", v)) for k, v in r["headers"].items()}
        safe = (lambda v: json.dumps(v, ensure_ascii=False)[1:-1]) if r["json"] else (lambda v: urllib.parse.quote(v, safe="")) if is_form(r) else lambda v: v
        body = None if r["body"] is None else fill(r["body"], values, safe, item)
        return start + fill(url, values, in_url, item), body, headers

    def _send_in(self, pack, p, values, r, url, body, headers):
        """Sends one, logging in first where the pack says how and it is needed. The cookie only ever goes back to where it came from."""
        where = lambda u: urllib.parse.urlsplit(u)[:2]
        at, login_body, login_headers = self._prepare(p.login, values) if p.login else (None, None, None)
        if not at or where(at) != where(url):
            return send(r, url, body, headers)
        with self.gate:
            s = self.sessions.setdefault((pack, at, login_body, tuple(login_headers.values())), Session())
        used = s.cookie
        try:
            return send(r, url, body, headers, used)
        except HTTPError as e:
            if not refused(e):
                raise
        with s.gate:
            if s.cookie == used:        # nobody else has just done it
                # A wrong password is not tried again and again: qBittorrent, for one, shuts out whoever does that.
                if time.monotonic() < s.not_before:
                    raise Trouble("Login refused")
                if any(not values.get(m) for m in re.findall(r"\{\{(.*?)\}\}", " ".join([p.login["url"], p.login["body"] or "", *p.login["headers"].values()]))):
                    raise Trouble("Needs a login")
                got = []
                try:
                    send(p.login, at, login_body, login_headers, cookies=got)
                except HTTPError as e:
                    if not refused(e):
                        raise
                if not got:
                    s.not_before = time.monotonic() + 15 * 60
                    raise Trouble("Login refused")
                s.cookie = "; ".join(got)
            used = s.cookie
        return send(r, url, body, headers, used)

    def _ask(self, arg, tap, item=None, r=None):
        """item and r are for a tap on one of a list's."""
        pack, p, t = self.find(arg)
        r = r or (t and t["tap" if tap else "show"])
        if not r or not p:
            raise Trouble("Not found")
        values = self.settings_of(pack)
        if p.missing(values):
            raise Trouble("Needs its settings")
        values["text"] = text_in(arg)
        url, body, headers = self._prepare(r, values, item)
        if tap:
            with self.gate:
                self.shared.clear()
            return Answer(self._send_in(pack, p, values, r, url, body, headers))
        with self.gate:
            if len(self.shared) > 200:
                self.shared.clear()
            s = self.shared.setdefault((pack, r["method"], url, body, tuple(headers.items())), Shared())
        with s.gate:
            if time.monotonic() - s.at > 3:
                s.failed = None
                try:
                    s.text = self._send_in(pack, p, values, r, url, body, headers)
                except Exception as e:
                    s.failed = e
                s.at = time.monotonic()
            if s.failed:
                raise s.failed
            return Answer(s.text)

    def _newest(self, arg, t):
        """(the answer to a tile's or a list's request, None), or (None, why). why is None too while it is on its way."""
        key = tile_in(arg) + "|" + text_in(arg)
        with self.gate:
            if len(self.latest) > 200:
                self.latest.clear()      # a box being typed in makes one for each letter
            latest = self.latest.setdefault(key, Latest(lambda: self._ask(arg, False), t["every"], max(60, t["every"] * 3), "tile pack"))
        return latest.get()

    def _ask_again(self, arg):
        with self.gate:
            latest = self.latest.get(tile_in(arg) + "|" + text_in(arg))
        if latest:
            latest.again()

    # ---- Lists, which fill pages ----

    MOST_ITEMS = 200

    def all_lists(self):
        """Every list there is: [(how a page names it, what to call it)...]."""
        return [("%s#%s%s" % (i, t["id"], LIST_MARK), p.name + ": " + t["name"]) for i, p in self.all().items() for t in p.lists]

    def items(self, arg):
        """(what is in a list now, why there is nothing)"""
        pack, p, t = self.find(arg)
        if not t:
            return [], "Not in the pack" if p else "Pack not added"
        values = self.settings_of(pack)
        if p.missing(values):
            return [], "Needs its settings"
        a, why = self._newest(arg, t)
        if a is None:
            return [], why or "Loading"
        found = a.at(t["items"]) if t["items"] else a.json
        if isinstance(found, dict):     # some answers have their items by name instead of in a row
            found = list(found.values())
        if not isinstance(found, list):
            return [], "No list there"
        out, keys = [], set()
        for o in found:
            one = Answer(shown(o) or "", o, a.at_)
            key = one.at(t["key"])
            key = "" if key is None else as_text(key)
            if not key or key in keys:
                continue
            keys.add(key)
            c = next((c for c in t["cases"] if one.meets(c["test"])), None) or {"value": None, "detail": None, "lit": None, "colour": -1, "tap": None}
            tap, done = (c["tap"], c["done"]) if c["tap"] else (t["tap"], t["done"])
            out.append(Item(key, one.write(t["title"], values), one.write(t["value"] if c["value"] is None else c["value"], values),
                            one.write(t["detail"] if c["detail"] is None else c["detail"], values), one.bar(t), c["colour"] if c["colour"] >= 0 else t["colour"],
                            one.meets(t["lit"]) if c["lit"] is None else c["lit"], t["icon"], tap and (lambda one=one, tap=tap, done=done: self._tap_item(arg, one, tap, done))))
            if len(out) == self.MOST_ITEMS:
                break
        return out, None if out else t["empty"] or "Nothing here now"

    def _tap_item(self, arg, item, r, done):
        self._ask(arg, True, item, r)
        self._ask_again(arg)
        return done or "Sent"

    def describe(self, arg, own_label):
        if not tile_in(arg):
            return TileView(detail="Choose a tile")
        pack, p, t = self.find(arg)
        if not t:
            return TileView(detail="Not in the pack" if p else "Pack not added")
        none, values = "--" if t["value"] else "", self.settings_of(pack)
        if p.missing(values):
            return TileView(none, "Needs its settings")
        if t["asks"] and not text_in(arg):
            return TileView(none, "Fill in its box")
        if not t["show"]:
            return TileView()
        a, error = self._newest(arg, t)
        if a is None:
            return TileView(none, error or "Loading")
        values["text"] = text_in(arg)
        v = TileView(a.write(t["value"], values), a.write(t["detail"], values), a.bar(t), a.meets(t["lit"]))
        if t["none"] and a.lacks(t["value"] or t["detail"]):
            v.value, v.detail = "--" if t["value"] else "", a.write(t["none"], values)
        if own_label and t["title"]:
            title = ascii_text(a.write(t["title"], values))
            v.label = title if title not in ("", "--") else None
        return v

    def tap(self, arg):
        """Returns a short note to show for a moment, or None."""
        _, _, t = self.find(arg)
        if not t or not t["tap"]:
            return None
        if t["asks"] and not text_in(arg):
            return "Fill in its box"
        self._ask(arg, True)
        self._ask_again(arg)
        return t["done"] or "Sent"
