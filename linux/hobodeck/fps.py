"""The frame rate tile. Linux itself does not tell other programs a game's frame rate, so this reads the log that MangoHud, the
usual frame rate overlay here, writes while a game runs with it. Nothing is added to MangoHud: it is only asked to keep that log."""
import glob
import os
import re
import threading
import time
from collections import deque

from .extras import TileView
from .util import Trouble, log

KEEP = 30           # seconds that the 1% low looks back over
FOLDER = os.path.join(os.environ.get("XDG_CACHE_HOME") or os.path.expanduser("~/.cache"), "hobodeck", "frames")
SETTINGS = os.path.join(os.environ.get("XDG_CONFIG_HOME") or os.path.expanduser("~/.config"), "MangoHud", "MangoHud.conf")
BEGIN, END = "# HoboDeck's frame rate tile: begin", "# HoboDeck's frame rate tile: end"
ARGS = [("", "Frames per second", "FPS"), ("low", "1% low (the slowest moments)", "1% low"), ("time", "Frame time (ms)", "Frame time")]


def _settings():
    try:
        with open(SETTINGS, encoding="utf-8", errors="replace") as f:
            return f.read()
    except OSError:
        return ""


def _own(text):
    return re.sub(r"\n?%s\n.*?%s\n?" % (re.escape(BEGIN), re.escape(END)), "", text, flags=re.S)


def is_set_up():
    return BEGIN in _settings()


def set_up(on):
    """Adds the few lines to MangoHud's settings that make it keep a log, or takes them off again."""
    was = _settings()
    text = _own(was)
    if on:
        has = lambda name: re.search(r"(?m)^\s*%s\b" % name, text)
        if has("output_folder") or has("autostart_log"):
            raise Trouble("MangoHud already keeps a log of its own. HoboDeck reads that when it is written while you play.")
        lines = [BEGIN, "output_folder=" + FOLDER, "autostart_log=1"] + ([] if has("log_interval") else ["log_interval=0"])
        # Someone who has never set MangoHud up is only after the tile.
        lines += [] if was.strip() else ["no_display"]
        text = text + ("\n" if text and not text.endswith("\n") else "") + "\n".join(lines + [END]) + "\n"
        os.makedirs(FOLDER, exist_ok=True)
    if not on and not text.strip():
        if os.path.exists(SETTINGS):
            os.remove(SETTINGS)
        return
    os.makedirs(os.path.dirname(SETTINGS), exist_ok=True)
    with open(SETTINGS, "w", encoding="utf-8") as f:
        f.write(text)


def folder():
    m = re.search(r"(?m)^\s*output_folder\s*=\s*(.+?)\s*$", _settings())
    return os.path.expanduser(m.group(1)) if m else None


class Fps:
    def __init__(self, where=folder):
        self.where, self.gate = where, threading.Lock()
        self.path = None
        self.rest, self.column, self.took = b"", None, deque()     # took: how long each frame took, in ms, and when in all it came
        self.at = self.total = 0
        self.grew = self.looked = -1000
        self.missing = False

    def sample(self):
        """Called while such a tile is on show."""
        with self.gate:
            now = time.monotonic()
            if now - self.looked > 1:
                self.looked = now
                place = self.where()
                self.missing = not place
                logs = [p for p in glob.glob(os.path.join(glob.escape(place), "*.csv")) if not p.endswith("_summary.csv")] if place else []
                newest = max(logs, key=_changed, default=None)
                if newest != self.path:
                    self.path, self.rest, self.column, self.at, self.total = newest, b"", None, 0, 0
                    self.took.clear()
                if place and os.path.realpath(place) == os.path.realpath(FOLDER):
                    _tidy(newest)
            if self.path:
                try:
                    self._read(now)
                except OSError:
                    self.path = None

    def _read(self, now):
        size = os.path.getsize(self.path)
        if size <= self.at:
            return
        with open(self.path, "rb") as f:
            if self.column is None:
                head = f.read(8192).split(b"\n")
                row = next((r for r in head if r.startswith(b"fps,")), None)
                if row is None:
                    return
                self.column = row.decode("ascii", "replace").strip().split(",").index("frametime")
                self.at = max(0, size - 400000)      # what was logged long ago does not matter
                skip = self.at > 0
            else:
                skip = False
            f.seek(self.at)
            got = f.read(4 << 20)
        self.at += len(got)
        # An old log has nothing new in it.
        if time.time() - _changed(self.path) < 3:
            self.grew = now
        *rows, self.rest = (self.rest + got).split(b"\n")
        for r in rows[1:] if skip else rows:
            f = r.split(b",")
            try:
                ms = float(f[self.column])
            except (ValueError, IndexError):
                continue       # one of the lines at the top
            if ms > 0:
                self.total += ms
                self.took.append((self.total, ms))
        while self.took and self.total - self.took[0][0] > KEEP * 1000:
            self.took.popleft()

    def rate(self):
        last = [ms for at, ms in self.took if self.total - at < 1000]
        return 1000 * len(last) / sum(last) if len(last) > 1 else 0

    def low(self):
        """The frame rate of the slowest one in a hundred, which is what stutter feels like. 0 until there is enough to go on."""
        took = sorted((ms for _, ms in self.took if ms < 2000), reverse=True)       # longer is a pause, not a frame
        worst = took[:max(1, len(took) // 100)]
        return 1000 * len(worst) / sum(worst) if len(took) >= 100 else 0

    def describe(self, arg, playing):
        with self.gate:
            if self.missing:
                return TileView("--", "Set up MangoHud")
            if time.monotonic() - self.grew > 3:
                return TileView("--", "Start it with MangoHud" if playing else "No game")
            rate, low = self.rate(), self.low()
            if arg == "low":
                return TileView("%d" % round(low) if low else "--", "of %d fps" % round(rate) if low else "Measuring")
            if arg == "time":
                return TileView("%.1f" % (1000 / rate) if rate else "--", "ms")
            return TileView("%d" % round(rate) if rate else "--", "1%% low %d" % round(low) if low else "")


def _changed(path):
    try:
        return os.path.getmtime(path)
    except OSError:
        return 0


def _tidy(newest):
    """In HoboDeck's own folder only the log of the game being played is of use, and they get big."""
    for p in glob.glob(os.path.join(glob.escape(FOLDER), "*.csv")):
        if p != newest and time.time() - _changed(p) > 60:
            try:
                os.remove(p)
            except OSError as e:
                log("frames: %s" % e)
