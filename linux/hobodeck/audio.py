"""Volumes, mutes and outputs, through pactl, which works with both PipeWire and PulseAudio."""
import json
import os
import re
import subprocess
import threading
import time

from .util import log

# Browsers and players: one of these appears by itself while it plays.
PLAYERS = ("chrome", "chromium", "msedge", "firefox", "brave", "opera", "vivaldi", "zen", "librewolf", "epiphany", "spotify", "vlc", "mpv",
           "rhythmbox", "strawberry", "clementine", "totem", "showtime", "celluloid", "audacious", "deadbeef", "elisa", "tidal-hifi", "plexamp", "decibels")
KEEP = 120   # seconds a player stays after pausing


def pactl(*args):
    p = subprocess.run(["pactl", *args], capture_output=True, text=True, timeout=5, env={**os.environ, "LC_ALL": "C.UTF-8"})
    if p.returncode:
        raise OSError(p.stderr.strip() or "pactl failed")
    return p.stdout


def listing(what):
    return json.loads(pactl("-f", "json", "list", what) or "[]")


def level(o):
    """Percent, of the loudest channel."""
    return max([int(re.sub(r"\D", "", c.get("value_percent", "0")) or 0) for c in (o.get("volume") or {}).values()] or [0])


def bare(name):
    """chrome.exe, /usr/bin/Chrome and chrome are all chrome."""
    return re.sub(r"\.exe$", "", (name or "").replace("\\", "/").rsplit("/", 1)[-1].strip().lower())


def is_volume(action):
    """+ or - for a step, m to mute, or from one of the deck's sliders the level itself, such as =45."""
    return action in ("+", "-", "m") or is_level(action)


def is_level(action):
    return re.fullmatch("=[0-9]{1,3}", action, re.ASCII) is not None


def step(volume, action, most):
    if is_level(action):
        return min(most, int(action[1:]))
    return max(0, min(most, volume + (10 if action == "+" else -10 if action == "-" else 0)))


class Audio:
    """What pactl last said, looked at once a second while a deck is connected."""

    def __init__(self):
        self.gate = threading.RLock()
        self.streams, self.apps = [], []
        self.sink = self.source = None      # the defaults: name, title, mute
        self.sinks = []
        self.player, self.played = None, 0
        self.why = None

    def poll(self):
        """True when the player on show has changed."""
        try:
            info = json.loads(pactl("-f", "json", "info"))
            sinks, sources, streams = listing("sinks"), listing("sources"), listing("sink-inputs")
            self.why = None
        except (OSError, ValueError, subprocess.SubprocessError) as e:
            if str(e) != self.why:
                self.why = str(e)
                log("sound: %s" % e)
            info, sinks, sources, streams = {}, [], [], []
        device = lambda all_, name: next(({"name": d["name"], "title": title(d), "mute": d.get("mute") is True, "volume": level(d)} for d in all_ if d["name"] == name), None)
        with self.gate:
            before = self.find("")
            self.sinks = [{"name": d["name"], "title": title(d)} for d in sinks]
            self.sink = device(sinks, info.get("default_sink_name"))
            self.source = device(sources, info.get("default_source_name"))
            if self.source and self.source["name"].endswith(".monitor"):
                self.source = None   # what is playing, not a microphone
            self.streams = [self._stream(s) for s in streams if (s.get("properties") or {}).get("application.id") != "io.github.kghunt.HoboDeck"
                            and not str((s.get("properties") or {}).get("media.name", "")).startswith("loopback")]
            self.apps = []
            for s in self.streams:
                if not s["exe"]:
                    continue
                a = next((a for a in self.apps if a["exe"] == s["exe"]), None)
                # One that is playing says more than an old silent one.
                if a is None:
                    self.apps.append(dict(s))
                elif s["active"] and not a["active"]:
                    a.update(s)
            self._choose_player(time.monotonic())
            return self.find("") != before

    @staticmethod
    def _stream(s):
        p = s.get("properties") or {}
        pid = p.get("application.process.id", "")
        exe = bare(p.get("application.process.binary") or p.get("application.name") or p.get("node.name"))
        return {"index": s["index"], "exe": exe, "name": p.get("application.name") or exe, "pid": int(pid) if str(pid).isdigit() else 0,
                "volume": level(s), "muted": s.get("mute") is True, "active": not s.get("corked")}

    def _choose_player(self, now):
        a = self.find(self.player) if self.player else None
        if not a or not a["active"]:
            other = next((x for x in self.apps if x["active"] and any(x["exe"].startswith(p) for p in PLAYERS)), None)
            a = other or (a if a and now - self.played <= KEEP else None)
        self.player = a["exe"] if a else None
        if a and a["active"]:
            self.played = now

    def find(self, exe):
        """An app by its program's name; "" for the browser or music app that is playing."""
        with self.gate:
            want = bare(exe) or self.player
            return next((a for a in self.apps if a["exe"] == want), None) if want else None

    def _change(self, streams, a, action, most=100):
        volume, mute = step(a["volume"], action, most), action == "m" and not a["muted"]
        for s in streams:
            try:
                if action != "m":
                    pactl("set-sink-input-volume", str(s["index"]), "%d%%" % volume)
                pactl("set-sink-input-mute", str(s["index"]), "1" if mute else "0")
            except OSError as e:
                log("volume: %s" % e)   # it has just stopped
        a.update(volume=volume, muted=mute)

    def apply(self, exe, action):
        with self.gate:
            a = self.find(exe)
            if a and is_volume(action):
                self._change([s for s in self.streams if s["exe"] == a["exe"]], a, action)

    def of(self, pids, names):
        """The streams of a game, by its processes, or by name for one in a sandbox."""
        with self.gate:
            return [s for s in self.streams if s["pid"] in pids] or [s for s in self.streams if s["exe"] in names or bare(s["name"]) in names]

    def muted(self, mic):
        """None when there is no such device."""
        with self.gate:
            d = self.source if mic else self.sink
            return d["mute"] if d else None

    def toggle_mute(self, mic):
        pactl("set-source-mute" if mic else "set-sink-mute", "@DEFAULT_SOURCE@" if mic else "@DEFAULT_SINK@", "toggle")
        self.poll()

    def nudge(self, by):
        self.poll()
        if self.sink:
            pactl("set-sink-volume", "@DEFAULT_SINK@", "%d%%" % max(0, min(100, self.sink["volume"] + by)))

    def output_name(self):
        with self.gate:
            return self.sink["title"] if self.sink else None

    def next_output(self, arg):
        """arg is the chosen outputs' names, one per line: moves the default to the next of them."""
        with self.gate:
            here = [s["name"] for s in self.sinks]
            chosen = [x for x in arg.split("\n") if x in here]
            if not chosen:
                return "Choose outputs"
            now = self.sink["name"] if self.sink else None
            pactl("set-default-sink", chosen[(chosen.index(now) + 1) % len(chosen)] if now in chosen else chosen[0])
        self.poll()
        return None


def title(d):
    p = d.get("properties") or {}
    return p.get("node.nick") if p.get("device.api") != "alsa" and p.get("node.nick") else d.get("description") or d["name"]


class CallAudio:
    """Mixes the microphone with the sound tiles into a microphone of its own, for call apps to use.

    PipeWire and PulseAudio can do all of it: a silent output to mix in, a loopback from the microphone into it, and a
    microphone that is the mix."""

    SINK, SOURCE = "hobodeck_mix", "hobodeck_mic"

    def __init__(self, config):
        self.config = config
        self.modules = []
        self.loop = None
        self.gate = threading.Lock()
        self.problem = None

    @property
    def on(self):
        return bool(self.modules)

    def start(self):
        with self.gate:
            if self.modules:
                return
            self.clear_old()
            try:
                load = lambda *a: self.modules.append(pactl("load-module", *a).strip()) or self.modules[-1]
                default = pactl("get-default-sink").strip()
                load("module-null-sink", "sink_name=" + self.SINK, "sink_properties=device.description=HoboDeck-mix")
                load("module-remap-source", "master=%s.monitor" % self.SINK, "source_name=" + self.SOURCE, "source_properties=device.description=HoboDeck-microphone")
                mic = self.config["CallMic"]
                self.loop = load("module-loopback", "sink=" + self.SINK, "latency_msec=30", "source_dont_move=true", *(["source=" + mic] if mic else []))
                if default and default != "@DEFAULT_SINK@":
                    pactl("set-default-sink", default)   # some set-ups move to any new output
                self.problem = None
            except (OSError, subprocess.SubprocessError) as e:
                log("call audio: %s" % e)
                self.problem = "Not available"
                self._unload()
                return
        self.set_mic()

    def clear_old(self):
        """Left behind if HoboDeck was killed."""
        try:
            for line in pactl("list", "modules", "short").split("\n"):
                f = line.split("\t")
                if len(f) > 2 and ("=" + self.SINK in f[2]):
                    pactl("unload-module", f[0])
        except OSError:
            pass

    def _unload(self):
        for m in reversed(self.modules):
            try:
                pactl("unload-module", m)
            except (OSError, subprocess.SubprocessError):
                pass
        self.modules, self.loop = [], None

    def stop(self):
        with self.gate:
            self._unload()

    def set_mic(self):
        """The microphone's level in the mix."""
        with self.gate:
            if not self.loop:
                return
            try:
                for s in listing("sink-inputs"):
                    if str(s.get("owner_module")) == self.loop or (s.get("properties") or {}).get("pulse.module.id") == self.loop:
                        pactl("set-sink-input-volume", str(s["index"]), "%d%%" % self.config["CallMicLevel"])
                        pactl("set-sink-input-mute", str(s["index"]), "1" if self.config["CallMicMuted"] else "0")
            except (OSError, ValueError) as e:
                log("call audio: %s" % e)

    def set(self, on):
        self.config.set(CallOn=on)
        self.start() if on else self.stop()

    def tap(self, mic, action):
        level_, mute = ("CallMicLevel", "CallMicMuted") if mic else ("CallSoundLevel", "CallSoundsMuted")
        self.config.set(**{level_: step(self.config[level_], action, 200 if mic else 100), mute: action == "m" and not self.config[mute]})
        if mic:
            self.set_mic()

    def sound_level(self):
        return 0 if self.config["CallSoundsMuted"] else self.config["CallSoundLevel"]
