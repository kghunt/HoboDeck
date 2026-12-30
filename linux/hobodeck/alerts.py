"""Alerts: something that needs seeing now fills the deck's screen until it is dismissed. Each can have up to three buttons,
which do what a tile can do or send a reply in Discord. Also what smart tiles that act by themselves go by.

Saved with the same names as the Windows app's: Id, Kind, Arg, Label (the user's own words), Colour, On, Sound, Flash and Buttons."""
import copy
import math
import re
import threading
import time
import uuid
from datetime import datetime

from . import tiles
from .util import ascii_text, field, log

SINCE, MOST_BUTTONS = 22, 3      # SINCE: the first firmware that can show them
SETTLE = 5                       # seconds before a change counts, as OBS and the like take a moment to be asked
KINDS = [("calendar", "A calendar event is about to start"), ("dm", "A Discord message arrives"), ("countdown", "A countdown finishes"),
         ("ctemp", "The CPU gets too hot"), ("gtemp", "The graphics card gets too hot"), ("obs", "My stream or recording is in trouble"),
         ("when", "Something else happens...")]
NAMES = dict(KINDS)
COUNTS = ("calendar", "ctemp", "gtemp")      # those that go by a number: minutes, or degrees


def new_rule(kind, arg=""):
    r = {"Id": uuid.uuid4().hex[:8], "Kind": kind, "Arg": arg or ("app|" if kind == "when" else ""), "Label": "",
         "Colour": {"dm": 0, "calendar": 0, "countdown": 2}.get(kind, 3), "On": True, "Sound": True, "Flash": True, "Buttons": []}
    if kind in COUNTS:
        r["Arg"] = str(number(r))
    return r


def normalise_button(b):
    """A button is a tile, or a reply, whose Arg is what to say. None for anything else."""
    if not isinstance(b, dict):
        return None
    if b.get("Kind") == "reply":
        text = lambda k: b.get(k) if isinstance(b.get(k), str) else ""
        return {**tiles.new_tile(), "Kind": "reply", "Arg": text("Arg"), "Label": text("Label")}
    t = tiles.normalise_tile({**b, "Hold": None, "Double": None}, True)
    return t if t["Kind"] and t["Kind"] in tiles.HOLD_KINDS else None


def normalise(r):
    """A rule safe to use, whatever was in the file, or None."""
    if not isinstance(r, dict) or r.get("Kind") not in NAMES:
        return None
    text = lambda k: r.get(k) if isinstance(r.get(k), str) else ""
    buttons = r.get("Buttons") if isinstance(r.get("Buttons"), list) else []
    return {"Id": text("Id") or uuid.uuid4().hex[:8], "Kind": r["Kind"], "Arg": text("Arg"), "Label": text("Label"),
            "Colour": r.get("Colour") if r.get("Colour") in range(6) else 3, "On": r.get("On", True) is True, "Sound": r.get("Sound", True) is True,
            "Flash": r.get("Flash", True) is True,
            "Buttons": [b for b in map(normalise_button, buttons) if b][:MOST_BUTTONS]}


def number(r):
    """Minutes before an event, or degrees."""
    minutes = r["Kind"] == "calendar"
    try:
        n = int(r["Arg"])
    except ValueError:
        n = 5 if minutes else 85 if r["Kind"] == "gtemp" else 90
    return max(1, min(120, n)) if minutes else max(40, min(110, n))


def condition(arg):
    """A smart tile's If, in words."""
    what, _, detail = arg.partition("|")
    if what in ("app", "front"):
        return (detail or "An app") + (" is open" if what == "app" else " is in front")
    if what == "time":
        return "It is " + detail
    if what == "scene":
        return "OBS is showing " + detail
    if what == "ha":
        return detail.split("|")[-1] + " is on"
    return next((name for a, name in tiles.IFS if a == arg), "Something happens")


def title(r):
    """How the window names a rule."""
    n = number(r)
    return {"calendar": "Event in %d minute%s" % (n, "" if n == 1 else "s"), "dm": "Discord message", "countdown": "Countdown finished",
            "ctemp": "CPU over %d C" % n, "gtemp": "Graphics card over %d C" % n, "obs": "Stream in trouble"}.get(r["Kind"]) or condition(r["Arg"])


# A message rule's setting: <hide, and which: mentions, dms or only>|<servers, channels or people, with commas between>
WHICH = [("", "All that Discord notifies me of"), ("mentions", "Mentions and direct messages"), ("only", "Only mentions"), ("dms", "Only direct messages")]


def which_of(arg):
    return next((w for w, _ in WHICH if w and w in arg.split("|")[0].split(" ")), "")


def hides(arg):
    return "hide" in arg.split("|")[0].split(" ")


def only_from(arg):
    return arg.partition("|")[2]


def message_setting(which, hide, names):
    return ("hide " * hide + which).strip() + ("|" + names.strip() if names.strip() else "")


def wants(arg, n):
    which = which_of(arg)
    if not {"": True, "dms": n["direct"], "only": n["mention"], "mentions": n["mention"] or n["direct"]}[which]:
        return False
    names = [x for x in (f.strip().lstrip("#@").lower() for f in only_from(arg).split(",")) if x]
    return not names or any(f in n[k].lower() for f in names for k in ("server", "room", "title"))


def button_label(b):
    return b["Label"].strip() or (b["Arg"] if b["Kind"] == "reply" else tiles.default_label(b))


def looks_at(r):
    """What a rule needs watching, as tiles.looks_at does for smart tiles."""
    return r["Arg"].split("|")[0] if r["On"] and r["Kind"] == "when" else ""


def line(a):
    r = a["rule"]
    return "\t".join(["ALERT", a["key"], str(r["Colour"]) + ("" if r["Flash"] else "s"), field(a["title"], 62) or "Alert", field(a["text"], 94)]
                     + [field(button_label(b), 19) or "OK" for b in r["Buttons"]])


class _Watch:
    def __init__(self, arg):
        self.arg, self.bad, self.last = arg, None, -math.inf
        self.told, self.born = False, None
        self.seen = set()


def _trip(w, wrong, right, seconds, rest, now):
    """True once, when something has been wrong for long enough. It has to be right again, and some time pass, to be told again."""
    if not wrong:
        w.bad = None
    elif w.bad is None:
        w.bad = now
    if right and w.told and now - w.last >= rest:
        w.told = False
    if not wrong or w.told or now - w.bad < seconds:
        return False
    w.told, w.last = True, now
    return True


class Alerts:
    """What is on the screen now, and looking for things to tell of. The engine says where each reading comes from."""

    def __init__(self, changed=lambda: None, sound=lambda: None):
        self.changed, self.sound = changed, sound
        self.gate = threading.Lock()
        self.showing, self.count = [], 0
        self.watches = {}                        # by rule id; only used by check
        self.cpu = self.gpu = lambda: None
        self.holds = lambda arg: False
        self.events = lambda: None
        self.stream = lambda: None               # None unless it is live or recording

    # ---- What is on the screen ----

    def now(self):
        """The newest. Dismissing it shows the one before."""
        with self.gate:
            t = time.monotonic()
            self._drop(lambda a: a["until"] <= t)
            return self.showing[-1] if self.showing else None

    def _drop(self, which):
        for a in [a for a in self.showing if which(a)]:
            self.showing.remove(a)
            a["ended"].set()

    def raise_(self, rule, title, text="", channel=None, stays=300):
        with self.gate:
            # Another message in the same chat takes the place of the last, and so does another from a program with the same title.
            self._drop(lambda a: (a["rule"]["Id"], a["channel"]) == (rule["Id"], channel))
            if len(self.showing) >= 5:      # programs that send a lot push out their own first
                old = next((a for a in self.showing if a["rule"]["Kind"] == "program"), self.showing[0])
                self._drop(lambda a: a is old)
            self.count += 1
            # ended and answer are for a program that waits: when it has left the screen, and the button that was tapped.
            now = {"key": "a%d" % self.count, "rule": rule, "title": rule["Label"].strip() or title, "text": text, "channel": channel,
                   "until": time.monotonic() + stays, "ended": threading.Event(), "answer": ""}
            self.showing.append(now)
        log("alert: " + (rule["Kind"] or "note"))     # never what it says
        if rule["Sound"]:
            self.sound()
        self.changed()
        return now

    def note(self, title, text, stays):
        """Something HoboDeck itself has to say."""
        self.raise_({"Id": uuid.uuid4().hex[:8], "Kind": "", "Arg": "", "Label": "", "Colour": 1, "On": True, "Sound": False, "Flash": True, "Buttons": []}, title, text, None, stays)

    def dismiss(self, key, button=-1):
        """Takes one off the screen and returns it, or None if it had already gone."""
        with self.gate:
            a = next((a for a in self.showing if a["key"] == key), None)
            if a:
                if 0 <= button < len(a["rule"]["Buttons"]):
                    a["answer"] = button_label(a["rule"]["Buttons"][button])
                self._drop(lambda x: x is a)
            return a

    # ---- Looking for things to tell of ----

    def check(self, rules, now=None, clock=None):
        """Called every second or so. now is the time of day for calendars, clock counts seconds."""
        now, clock = now or datetime.now(), time.monotonic() if clock is None else clock
        on = {r["Id"]: r for r in rules if r["On"]}
        self.watches = {i: w for i, w in self.watches.items() if i in on and on[i]["Arg"] == w.arg}
        for i, r in on.items():
            w, kind = self.watches.setdefault(i, _Watch(r["Arg"])), r["Kind"]
            if kind == "calendar":
                for e in self.events() or []:
                    wait = (e.start - now).total_seconds() / 60 if not e.all_day else 0
                    if not 0 < wait <= number(r) or (e.start, e.title) in w.seen:
                        continue
                    w.seen.add((e.start, e.title))
                    left = math.ceil(wait)
                    self.raise_(r, e.title, "Starts in %d minute%s, at %s" % (left, "" if left == 1 else "s", e.start.strftime("%H:%M")), None, (wait + 2) * 60)
            elif kind in ("ctemp", "gtemp"):
                t = self.cpu() if kind == "ctemp" else self.gpu()
                if t is not None and _trip(w, t >= number(r), t < number(r) - 5, 10, 300, clock):
                    self.raise_(r, "CPU is hot" if kind == "ctemp" else "Graphics card is hot", "%d C, and your limit is %d C" % (round(t), number(r)))
            elif kind == "obs":
                v = self.stream()
                if _trip(w, bool(v and v.lit), not (v and v.lit), 5, 60, clock):
                    self.raise_(r, "Stream: " + v.value, v.detail)
            elif kind == "when":
                yes = bool(self.holds(r["Arg"]))
                w.born = clock if w.born is None else w.born
                if clock - w.born < SETTLE:
                    w.told = yes      # it was so already
                elif _trip(w, yes, not yes, 1, 0, clock):
                    self.raise_(r, condition(r["Arg"]))

    def countdown_done(self, rules, label):
        for r in rules:
            if r["On"] and r["Kind"] == "countdown":
                self.raise_(r, label, "Time is up")

    def tell(self, r, n, stays):
        """"Sam mentioned you" over "My server #general: are you on?\""""
        where = field(n["server"], 24)
        if n["room"]:
            where = (where + (" " if n["direct"] else " #") + field(n["room"], 22)).strip()
        body = "" if hides(r["Arg"]) else n["body"]
        self.raise_(r, (n["title"] if ascii_text(n["title"]).strip() else "Discord message") + (" mentioned " + n["mention"] if n["mention"] and not n["direct"] else ""),
                    where + (": " if where and body else "") + body, n["channel"], stays)

    def message(self, rules, n):
        for r in rules:
            if r["On"] and r["Kind"] == "dm" and wants(r["Arg"], n):
                self.tell(r, n, 45)

    def show(self, r):
        """How one will look, for the window."""
        if r["Kind"] == "dm":
            which = which_of(r["Arg"])
            direct = which == "dms"
            return self.tell(copy.deepcopy(r), {"channel": None, "title": "A friend", "body": "Hello! Are you playing later?", "direct": direct, "server": "" if direct else "My server",
                                                "room": "" if direct else "general", "mention": "you" if which in ("mentions", "only") else ""}, 30)
        title_, text = {"calendar": ("Team meeting", "Starts in %d minutes" % number(r)),
                        "countdown": ("Countdown", "Time is up")}.get(r["Kind"], (title(r), "This is how it will look"))
        self.raise_(copy.deepcopy(r), title_, text, None, 30)


# ---- Smart tiles that act by themselves ----

def switches(t):
    """Has it an on and an off? A tap changes it; a smart tile acting by itself sets it."""
    kind, what = t["Kind"], t["Arg"].split("|")[0]
    if kind == "obs":
        return what in ("record", "pause", "buffer", "cam", "mute")
    if kind == "light":
        from . import lights
        return lights.action_in(t["Arg"]) == ""
    if kind == "ha":
        return t["Arg"].split(".")[0] in ("light", "switch", "fan", "input_boolean", "humidifier", "siren")
    return kind in ("mute", "mic", "dmic", "whisper", "calllive") or (kind == "dcall" and t["Arg"] == "deafen")


def alone(t):
    """May it be done with nobody tapping? Going live, showing yourself, leaving a call and closing a game always need somebody."""
    return t["Kind"] != "" and not (t["Kind"] == "dcall" and t["Arg"] != "deafen") and not (t["Kind"] == "obs" and t["Arg"] == "stream") and not (t["Kind"] in ("steam", "epic") and t["Arg"].startswith("close"))


class SelfActing:
    MOST = 6     # changes in a minute before it is taken to be going round in circles

    def __init__(self):
        self.seen = {}

    def keep(self, keys):
        """A tile that has gone, or been changed, starts afresh, so nothing happens just because it was edited."""
        self.seen = {k: v for k, v in self.seen.items() if k in keys}

    def look(self, key, holds, now):
        """(what the If has become, or None for nothing to do; whether it has just been stopped)"""
        s = self.seen.get(key)
        if not s:
            self.seen[key] = {"was": holds, "next": holds, "since": now, "born": now, "ran": [], "stopped": False}
            return None, False
        if now - s["born"] < SETTLE:
            s["was"] = s["next"] = holds
            return None, False
        if s["next"] != holds:
            s["next"], s["since"] = holds, now
        # Steady for a moment, so that passing over a window changes nothing.
        if s["stopped"] or s["was"] == holds or now - s["since"] < 1:
            return None, False
        s["was"] = holds
        s["ran"] = [t for t in s["ran"] if now - t <= 60] + [now]
        if len(s["ran"]) <= self.MOST:
            return holds, False
        s["stopped"] = True
        return None, True


# ---- Replies ----

def reply(discord, windows, keys, channel, say):
    """Discord lets nobody send messages for you, so this types it as you would: only once Discord says it is showing that chat,
    and only while it is the window in front. Then it goes back to what you were doing. Returns what went wrong, or None."""
    say = re.sub(r"\s+", " ", say).strip()
    if not say:
        return "There is nothing to send"
    if not channel:
        return "This alert is only a test, so there is no chat to reply in"
    if not discord.open_channel(channel):
        return "Discord did not open the chat"
    before, window = windows.front_window(), windows.find_window("discord", "vesktop")
    if window is None:
        return "This desktop does not let HoboDeck find Discord's window"
    if not windows.bring(window):
        return "Discord could not be brought to the front"
    time.sleep(0.35)
    if windows.front_window() != window:
        return "Another window got in the way"
    keys.type_text(say)
    time.sleep(0.15)
    if windows.front_window() != window:
        return "It was typed but not sent"
    keys.send("Enter")
    time.sleep(0.25)
    if before not in (None, window):
        windows.bring(before)
    return None
