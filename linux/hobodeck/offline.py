"""What a deck does while there is no PC: tells the time, and runs the tiles that need nothing but the home network.
Offline.h in the sketch is the other end, and explains the lines."""
import base64
import re
import time
import urllib.parse

from . import icons, lights, pictures, tiles
from .extras import parse_webhook
from .util import field

SINCE = 25            # the first firmware that can
CLOCK = "clock"       # in place of a page: only the time and date
MOST = 250            # letters in one line, which is all the deck has room for


def plain(arg):
    """(method, address, path, body) of a webhook simple enough for the deck to send by itself, or None: not encrypted, and
    with no headers of its own, as those are often keys."""
    r = parse_webhook(arg)
    if not r:
        return None
    method, url, headers, body = r
    usual = "application/json" if body[:1] in ("{", "[") else "text/plain"
    if any(k.lower() != "content-type" or not v.lower().startswith(usual) for k, v in headers.items()):
        return None
    try:
        u = urllib.parse.urlsplit(url)
        port = u.port
    except ValueError:
        return None
    if u.scheme.lower() != "http" or "@" in u.netloc or ":" in u.hostname or not re.fullmatch("[A-Z]{3,7}", method):
        return None
    path = urllib.parse.quote(u.path or "/", safe="/%:@!$&'()*+,;=~") + ("?" + urllib.parse.quote(u.query, safe="/%:@!$&'()*+,;=~?") if u.query else "")
    return method, u.hostname + (":%d" % port if port and port != 80 else ""), path, "" if method == "GET" else body


def line(slot, t, find):
    """The line for a tile that the deck can run by itself, or None. find gives a light's box by its id."""
    kind, arg, action, address, path, body = t["Kind"], t["Arg"], "", "", "", ""
    if kind == "clock":
        does, action = "c", "12h" if arg == "12h" else ""
    elif kind == "date":
        does = "d"
    elif kind == "light":
        # Hue would need its key to be kept on the deck, and Govee speaks another way.
        b = find(lights.lamp_in(arg).rpartition("/")[0])
        if not b or b["Kind"] not in ("wled", "elgato"):
            return None
        does, action, address = b["Kind"][0], lights.action_in(arg), b["Address"]
    elif kind == "webhook":
        parts = plain(arg)
        if not parts:
            return None
        does = "r"
        action, address, path, body = parts
    else:
        return None
    body = body.encode()
    if len(address) > 63 or len(path) > 127 or len(action) > 7 or len(body) > 127:
        return None
    icon = icons.resolve(t)
    picture = None if pictures.full(icon) else icons.get(icon)
    key = pictures.key(icon) if pictures.full(icon) else picture.key if picture else ""
    text = "\t".join(("OFFT", str(slot), does, field(tiles.label(t), 30), str(t["Colour"] % 6), key, action, address, path, base64.b64encode(body).decode()))
    return None if len(text) > MOST or re.search("[^\t -~]", text) else text


def lines(page, find):
    """All that a deck is told, but for the first line, which has the time. page is None for only a clock."""
    return [x for x in (line(i, t, find) for i, t in enumerate(page["Tiles"][:6]) if t["Kind"]) if x] if page else []


def _ahead(t):
    return time.localtime(t).tm_gmtoff


def zone(now, ahead=_ahead):
    """Seconds ahead of UTC now, when that next changes for summer time (0 for not within the year), and what it is then."""
    first = ahead(now)
    for d in range(1, 367):
        before, after = now + (d - 1) * 86400, now + d * 86400
        if ahead(after) != first:
            while after - before > 1:
                mid = (before + after) // 2
                before, after = (mid, after) if ahead(mid) == first else (before, mid)
            return first, after, ahead(after)
    return first, 0, first


def head(on, stay, now=None):
    now = int(time.time() if now is None else now)
    return "\t".join(map(str, ("OFF", 1, int(bool(stay)), now, *zone(now)))) if on else "OFF\t0"


def page_of(config, deck):
    """The page a deck shows without a PC, or None for only a clock."""
    choice = config.screen(deck)["Offline"]
    return next((p for _, p in config.pages_of(deck) if not p["Discord"] and "go|" + p["Name"] == choice), None)


def tell(config, deck, view, find):
    """What the deck should do without this PC, when that has changed. Also now and then for the time, as its own clock drifts."""
    s = config.screen(view.id)
    on = bool(s["Offline"])
    out = (lines(page_of(config, view.id), find) if on else []) + ["OFFE"]
    told, now = (on, s["OfflineStay"], out), time.time()
    if told == deck.offline_told and (not on or abs(now - deck.offline_at) < 1800):
        return []
    deck.offline_told, deck.offline_at = told, now
    return [head(on, s["OfflineStay"])] + out


def says(choice, version, on_wifi, page, find):
    """What the Settings page says of the choice."""
    if version < SINCE:
        return "Needs firmware %d on the deck." % SINCE
    if not choice:
        return "The deck shows its logo for a minute, then turns its screen off."
    if choice == CLOCK or not page:
        return "The time and date. The deck still needs power, such as from a USB charger."
    every, work = sum(bool(t["Kind"]) for t in page["Tiles"]), lines(page, find)
    if not work:
        return "None of that page's tiles work without the PC, so it shows a clock. Clock, date, WLED and Elgato light tiles do, and simple webhooks."
    net = any(x.split("\t")[2] in "wer" for x in work)
    return "%d of %d tile%s on that page work%s without the PC.%s" % (len(work), every, "" if every == 1 else "s", "s" if every == 1 else "",
                                                                     " Lights and webhooks need the deck to be set up for Wi-Fi." if net and not on_wifi else "")
