"""Live pages: pages whose empty squares fill themselves from a list that comes and goes, such as downloads. The list is one from a
tile pack, the Claude Code sessions on this PC, or whatever scripts send for that page. Tiles of the user's own keep their squares."""
import glob
import hashlib
import json
import os
import re
import time

from . import icons
from .util import Latest, field

CLAUDE, SCRIPT, MORE = "claude", "script", "livemore"
PACK_MARK, ID_MARK = "pack:", "live:"


class Item:
    """One thing in a list, as a tile. tap returns a short note to show for a moment, or None; or there is nothing to tap."""

    def __init__(self, key, label, value="", detail="", bar=-1, colour=-1, lit=False, icon="", tap=None):
        self.key, self.label, self.value, self.detail, self.bar, self.colour, self.lit, self.icon, self.tap = key, label, value, detail, bar, colour, lit, icon, tap


def is_live(tile):
    return tile.startswith(ID_MARK) or tile == MORE


def id_of(source, key):
    """The deck has room for 23 letters. Going by the item rather than its place, a tap is never for the one that has just moved there."""
    return ID_MARK + hashlib.md5((source + "\n" + key).encode("utf-8", "replace")).hexdigest()[:16]


def turn(items, squares, at):
    """(the first to show, how many, which turn that is, of how many). The last square turns to the rest when they do not all fit."""
    each = squares if items <= squares or squares < 2 else squares - 1
    turns = 1 if squares < 2 else max(1, -(-items // each))
    return at % turns * each, each, at % turns, turns


class Live:
    def __init__(self, packs, scripts, sessions=None):
        self.packs, self.scripts, self.sessions = packs, scripts, sessions or Sessions()

    def sources(self):
        """What a page can be filled with: [(how the page names it, what to call it)...]."""
        return [("", "Nothing"), (CLAUDE, "Claude Code sessions")] + [(PACK_MARK + k, n) for k, n in self.packs.all_lists()] + [(SCRIPT, "Tiles from scripts")]

    def name_of(self, source):
        return dict(self.sources()).get(source, "A tile pack that is not added")

    def items(self, page):
        """(what there is now, why there is nothing)"""
        source = page["Live"]
        if source == CLAUDE:
            return self.sessions.items()
        if source == SCRIPT:
            return self.scripts.items(page["Name"])
        if source.startswith(PACK_MARK):
            return self.packs.items(source[len(PACK_MARK):])
        return [], "Not in this version"

    def lines(self, page, at, covered, note):
        """The deck's lines for a page's empty squares. covered are those under an open submenu, which keep their place. note(tile) is what a tap has just done."""
        free = [s for s in range(6) if not page["Tiles"][s]["Kind"]]
        if not page["Live"] or not free:
            return []
        items, why = self.items(page)
        if not items:
            return [] if free[0] in covered else [_line(free[0], ID_MARK, Item("", page["Name"], detail=why or "Nothing here now"), None)]
        first, each, at, turns = turn(len(items), len(free), at)
        out = []
        for s, i in zip(free[:each], items[first:first + each]):
            if s not in covered:
                tile = id_of(page["Live"], i.key)
                out.append(_line(s, tile, i, note(tile)))
        if turns > 1 and free[-1] not in covered:
            out.append(_line(free[-1], MORE, Item("", "More", detail="%d of %d" % (at + 1, turns), colour=5), None))
        return out

    def find(self, page, tile):
        """The item a tap was for, or None when it has gone."""
        return next((i for i in self.items(page)[0] if id_of(page["Live"], i.key) == tile), None) if page["Live"] else None


def _line(slot, tile, i, note):
    picture = icons.get(i.icon) if i.icon else None
    return "\t".join(str(x) for x in ("K", slot, tile, field(i.label, 30) or "(no name)", field(i.value, 14), field(i.detail if note is None else note, 22), i.bar,
                                      max(0, i.colour), int(i.lit or note is not None), 0, picture.key if picture else "", 0, 0))


# ---- Claude Code: what its sessions on this PC are doing ----

def _running(pid):
    try:
        os.kill(pid, 0)
        return True
    except ProcessLookupError:
        return False
    except OSError:
        return True


def _show():
    from . import system
    window = system.find_window("claude")
    return "No Claude window" if not window else None if system.bring(window) else "Could not show it"


def ago(since):
    m = time.time() / 60 - since / 60000
    return "" if since <= 0 or m < 1 else "%dm" % m if m < 60 else "%dh %dm" % (m // 60, m % 60) if m < 1440 else "%dd" % (m // 1440)


class Sessions:
    """Claude Code keeps a small file for each session that is running, with its name and whether it is busy, waiting or idle. These are the
    same as "claude agents --json" says, but there without starting it every few seconds, or it having to be on the path. How far a session
    has got is counted from its own list of steps, in its transcript. Only the steps' names and numbers are kept, and nothing is sent anywhere but to the deck."""

    def __init__(self, home=None, running=_running, show=_show):
        self.home, self.running, self.show = home or os.environ.get("CLAUDE_CONFIG_DIR") or os.path.expanduser("~/.claude"), running, show
        self.transcripts, self.latest = {}, Latest(self._read, 1.5, 10, "claude")

    def _read(self):
        now = {}
        for path in glob.glob(os.path.join(glob.escape(self.home), "sessions", "*.json")):
            pid = os.path.basename(path)[:-5]
            if not (pid.isascii() and pid.isdecimal()) or not self.running(int(pid)):
                continue
            try:
                with open(path, encoding="utf-8") as f:
                    o = json.load(f)
            except (OSError, ValueError, RecursionError):
                continue        # it is just being written, or has just gone
            if not isinstance(o, dict):
                continue
            text = lambda k: o[k] if isinstance(o.get(k), str) else ""
            number = lambda k: o[k] if type(o.get(k)) in (int, float) else 0
            s = {"id": text("sessionId"), "name": text("name") or re.split(r"[/\\]", text("cwd").rstrip("/\\"))[-1], "status": text("status"), "for": text("waitingFor"),
                 "since": number("statusUpdatedAt"), "started": number("startedAt"), "steps": []}
            if s["id"] and s["status"] and s["id"] not in now:
                if s["status"] != "idle":
                    s["steps"] = self._steps(s["id"])
                now[s["id"]] = s
        self.transcripts = {k: t for k, t in self.transcripts.items() if k in now}
        # Those that need somebody come first. The rest stay in one order, so that they are easy to find again.
        return sorted(now.values(), key=lambda s: (s["status"] != "waiting", s["started"], s["id"]))

    def _steps(self, session):
        t = self.transcripts.get(session)
        if not t:
            if not re.fullmatch("[A-Za-z0-9-]{8,64}", session):
                return []
            path = next(iter(glob.glob(os.path.join(glob.escape(self.home), "projects", "*", session + ".jsonl"))), None)
            if not path:
                return []
            t = self.transcripts[session] = Transcript(path)
        try:
            t.read()
        except OSError:
            pass
        return [dict(s) for s in t.steps]

    def items(self):
        now, why = self.latest.get()
        if now is None:
            return [], why or "Loading"
        out = []
        for s in now:
            since, steps, done = ago(s["since"]), s["steps"], sum(x["state"] == "completed" for x in s["steps"])
            i = Item(s["id"], s["name"] or "Claude", bar=done * 100 // len(steps) if steps else -1, tap=self.show)
            if s["status"] == "waiting":
                i.value, i.detail, i.lit, i.colour = "Needs you", s["for"][:1].upper() + s["for"][1:] or since, True, 1
            elif s["status"] == "busy":
                i.colour = 0
                i.value, i.detail = ("%d/%d" % (done, len(steps)), next((x["name"] for x in steps if x["state"] == "in_progress"), "Working")) if steps else ("Working", since)
            else:
                i.value, i.detail, i.colour = "Ready", since and "for " + since, 2
            out.append(i)
        return out, None if out else "No Claude sessions"


class Transcript:
    """The steps a session has set itself, followed as its transcript grows."""
    MOST = 8 << 20      # how far back to look at first

    def __init__(self, path):
        self.path, self.at, self.steps = path, -1, []
        self.made = 0           # tasks so far, as they are numbered in the order they are made
        self.turn, self.lasting = None, False      # tasks stay from one request to the next; the app's own list is for one

    def read(self):
        with open(self.path, "rb") as f:
            size = f.seek(0, os.SEEK_END)
            if self.at < 0 or size < self.at:
                self.at, self.steps, self.made = max(0, size - self.MOST), [], 0
            if size == self.at:
                return
            f.seek(self.at)
            fresh = f.read(self.MOST)
        whole = fresh.rfind(b"\n") + 1
        if not whole:       # the line is not finished yet, or is far too long to be one of these
            self.at += len(fresh) if len(fresh) == self.MOST else 0
            return
        self.at += whole
        for line in fresh[:whole].split(b"\n"):
            self.take(line)

    def take(self, line):
        # Most lines are long and about something else, so only these are looked into.
        asked = b'"type":"user"' in line and b'"tool_result"' not in line
        steps = b'"tool_use"' in line and any(n in line for n in (b'__update_plan"', b'__wrap_up"', b'"TodoWrite"', b'"TaskCreate"', b'"TaskUpdate"'))
        if not (asked or steps) or len(line) > 1 << 20:
            return
        try:
            o = json.loads(line)
        except (ValueError, RecursionError):
            return
        if not isinstance(o, dict) or o.get("isSidechain") is True:      # an agent's own
            return
        content = o["message"].get("content") if isinstance(o.get("message"), dict) else None
        if o.get("type") == "user":
            its = o.get("promptId")
            if its and its != self.turn:
                self.turn = its
                if not self.lasting or all(s["state"] == "completed" for s in self.steps):
                    self.steps = []
        elif o.get("type") == "assistant" and isinstance(content, list):
            for part in content:
                if isinstance(part, dict) and part.get("type") == "tool_use" and isinstance(part.get("input"), dict):
                    self._use(str(part.get("name")), part["input"])

    def _use(self, tool, o):
        if tool.endswith("__wrap_up"):
            self.steps = self.steps if self.lasting else []
        elif tool == "TodoWrite":
            self.lasting = True
            self._replace(o.get("todos"))
        elif tool == "TaskCreate":
            self.lasting, self.made = True, self.made + 1
            self.steps.append({"id": str(self.made), "name": str(o.get("subject") or ""), "state": "pending"})
        elif tool == "TaskUpdate":
            i = next((s for s in self.steps if s["id"] == str(o.get("taskId"))), None)
            if i and o.get("status") == "deleted":
                self.steps.remove(i)
            elif i and isinstance(o.get("status"), str):
                i["state"] = o["status"]
        elif tool.endswith("__update_plan"):
            self.lasting = False
            if o.get("items") is not None:
                self._replace(o["items"])
                return
            for n in o["done"] if isinstance(o.get("done"), list) else ():
                self._set(n, "completed")
            self._set(o.get("start"), "in_progress")
            if o.get("advance") is True:
                for s in self.steps:
                    if s["state"] == "in_progress":
                        s["state"] = "completed"
                following = next((s for s in self.steps if s["state"] == "pending"), None)
                if following:
                    following["state"] = "in_progress"

    def _set(self, number, state):
        if type(number) in (int, float) and 1 <= number <= len(self.steps):
            self.steps[int(number) - 1]["state"] = state

    def _replace(self, items):
        if isinstance(items, list):
            self.steps = [{"id": "", "name": str(x.get("content") or ""), "state": str(x.get("status") or "")} for x in items if isinstance(x, dict)]
