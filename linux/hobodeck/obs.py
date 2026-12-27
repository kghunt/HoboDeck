"""Controls OBS Studio through its built-in WebSocket server (OBS 28 and later).
Protocol: https://github.com/obsproject/obs-websocket/blob/master/docs/generated/protocol.md"""
import base64
import hashlib
import json
import threading
import time

from . import alerts, tiles
from .extras import TileView
from .util import log, spawn


class Refused(Exception):
    def __init__(self, code, comment):
        super().__init__("%s %s" % (code, comment))
        self.code = code


class WrongPassword(Exception):
    pass


def answer(password, salt, challenge):
    b64 = lambda text: base64.b64encode(hashlib.sha256(text.encode()).digest()).decode()
    return b64(b64(password + salt) + challenge)


def sample(stream, record, stats):
    n = lambda d, k: d.get(k) or 0
    return {"at": time.monotonic(), "record": record, "stream": bool(stream.get("outputActive")), "reconnecting": bool(stream.get("outputReconnecting")),
            "bytes": n(stream, "outputBytes"), "lost": n(stream, "outputSkippedFrames"), "sent": n(stream, "outputTotalFrames"), "congestion": n(stream, "outputCongestion"),
            "lagged": n(stats, "renderSkippedFrames"), "drawn": n(stats, "renderTotalFrames"), "skipped": n(stats, "outputSkippedFrames"), "encoded": n(stats, "outputTotalFrames"),
            "fps": n(stats, "activeFps"), "disk": n(stats, "availableDiskSpace") / 1024}


def judge(a, z, arg):
    """The stream's health now, from the first and last of the recent samples."""
    share = lambda part, whole: 100 * part / whole if whole > 0 else 0
    since = lambda part, whole: share(z[part] - a[part], z[whole] - a[whole])
    seconds = z["at"] - a["at"]
    lost, lagged, skipped = since("lost", "sent"), since("lagged", "drawn"), since("skipped", "encoded")
    mbps = (z["bytes"] - a["bytes"]) * 8 / 1e6 / seconds if seconds > 0 else 0
    rate, fps = "%.*f" % (1 if mbps < 100 else 0, mbps), "%d" % round(z["fps"])
    if arg == "dropped":
        return TileView("%.1f%%" % share(z["lost"], z["sent"]), "%d frames lost" % z["lost"], lit=lost >= 1) if z["stream"] else TileView("--", "Off air")
    if arg == "bitrate":
        return TileView(rate if z["stream"] and seconds > 0 else "--", "Off air" if not z["stream"] else "Reconnecting" if z["reconnecting"] else "Mb/s",
                        lit=z["stream"] and z["reconnecting"])
    if arg == "fps":
        return TileView(fps, "%.1f%% missed" % (lagged + skipped) if lagged + skipped >= 0.1 else "None missed", lit=lagged >= 1 or skipped >= 1)
    if arg == "disk":
        return TileView("%.*f GB" % (1 if z["disk"] < 10 else 0, z["disk"]), "Free", lit=z["disk"] < 5)
    if not z["stream"] and not z["record"]:
        return TileView("Off air")
    if z["stream"] and z["reconnecting"]:
        return TileView("Offline", "Reconnecting", lit=True)
    if z["stream"] and lost >= 1:
        return TileView("Dropping", "%.0f%% lost: internet" % lost, lit=True)
    if skipped >= 1:
        return TileView("Overload", "Encoder too slow", lit=True)
    if lagged >= 1:
        return TileView("Lagging", "Graphics card busy", lit=True)
    if z["record"] and z["disk"] < 2:
        return TileView("Disk full", "Under 2 GB left", lit=True)
    if z["stream"] and z["congestion"] >= 0.8:
        return TileView("Strained", "Internet is slow", lit=True)
    return TileView("Good", (rate + " Mb/s, " if z["stream"] else "Recording, ") + fps + " fps")


class Obs:
    """What a tile does is stream, record, pause, replay, buffer, cam, scene|<name> or mute|<audio source>."""

    def __init__(self, config):
        self.config = config
        self.wanted = False          # its settings are open
        self.gate = threading.RLock()
        self.wake = threading.Event()
        self.socket = None
        self.state = None            # OBS at the last look, about a second ago. Replaced whole; None while not connected
        self.status = "Not connected"
        self.scenes, self.inputs = [], []
        self.last_id = 0
        self.confirm = (None, 0)
        self.samples = []            # how the stream did over the last 10 seconds, oldest first
        self.samples_gate = threading.Lock()

    def start(self):
        spawn(self._run, name="obs")

    def needed(self):
        return self.wanted or any(r["On"] and r["Kind"] == "obs" or alerts.looks_at(r) in ("obs", "scene") for r in self.config["Alerts"]) \
            or any(t["Kind"] in ("obs", "obshealth") or tiles.looks_at(t) in ("obs", "scene") for t in tiles.every_tile(self.config["Pages"]))

    def reconnect(self):
        """The settings changed: connect again with the new ones."""
        self.status = "Connecting..."
        s = self.socket
        if s:
            try:
                s.close(timeout=1)
            except Exception:
                pass
        self.wake.set()

    def _run(self):
        said = None
        while True:
            if not self.needed():
                self.status = "Not connected"
                time.sleep(1)
                continue
            wait = 4
            try:
                self._session()
            except WrongPassword as e:
                self.status, wait = str(e), 30
            except ImportError:
                self.status, wait = "Needs python3-websocket", 60
            except Exception as e:
                self.status = "OBS not open"   # usually just that OBS is closed, so only say so once
                if str(e) != said:
                    said = str(e)
                    log("obs: %s" % e)
            finally:
                self.state = None
                with self.gate:
                    if self.socket:
                        self.socket.close(timeout=1)
                    self.socket = None
            self.wake.wait(wait)
            self.wake.clear()

    def _session(self):
        import websocket
        with self.gate:
            self.socket = websocket.create_connection("ws://" + self.config["ObsHost"], timeout=5, http_no_proxy=["*"])
            auth = self._read()["d"].get("authentication")
            identify = {"rpcVersion": 1, "eventSubscriptions": 0}   # no events: everything shown is asked for, once a second
            if auth:
                password = self.config.secret("obs")
                if not password:
                    raise WrongPassword("Password needed")
                identify["authentication"] = answer(password, auth["salt"], auth["challenge"])
            self.socket.send(json.dumps({"op": 1, "d": identify}))
            if self._read()["op"] != 2:
                raise OSError("unexpected answer")
        self._look()
        self.status = "Connected"
        log("obs connected")
        listed = 0
        while self.needed():
            if time.monotonic() - listed > 15:
                self._list()
                listed = time.monotonic()
            time.sleep(1)
            self._look()

    def _read(self):
        op, data = self.socket.recv_data()
        if op == 8:
            if int.from_bytes(data[:2], "big") == 4009:
                raise WrongPassword("Wrong password")
            raise OSError("OBS closed the connection")
        return json.loads(data)

    def ask(self, what, **data):
        """Sends one request and waits for its answer."""
        with self.gate:
            if not self.socket:
                raise OSError("not connected")
            self.last_id += 1
            me = str(self.last_id)
            self.socket.send(json.dumps({"op": 6, "d": {"requestType": what, "requestId": me, "requestData": data}}))
            while True:
                m = self._read()
                if m["op"] == 7 and m["d"]["requestId"] == me:
                    s = m["d"]["requestStatus"]
                    if not s["result"]:
                        raise Refused(s["code"], s.get("comment", ""))
                    return m["d"].get("responseData") or {}

    def _maybe(self, what, field, **data):
        """OBS refuses to answer about a feature that is not set up."""
        try:
            return self.ask(what, **data).get(field)
        except Refused:
            return None

    def _look(self):
        stream, record = self.ask("GetStreamStatus"), self.ask("GetRecordStatus")
        names = {t["Arg"][5:] for t in tiles.every_tile(self.config["Pages"]) if t["Kind"] == "obs" and t["Arg"].startswith("mute|")}
        self.state = {
            "stream": stream["outputActive"], "stream_ms": stream["outputDuration"], "record": record["outputActive"], "paused": record["outputPaused"],
            "record_ms": record["outputDuration"], "buffer": bool(self._maybe("GetReplayBufferStatus", "outputActive")),
            "cam": bool(self._maybe("GetVirtualCamStatus", "outputActive")), "scene": self.ask("GetCurrentProgramScene").get("currentProgramSceneName"),
            "mutes": {n: self._maybe("GetInputMute", "inputMuted", inputName=n) for n in names}}
        if any(t["Kind"] == "obshealth" for t in tiles.every_tile(self.config["Pages"])) or any(r["On"] and r["Kind"] == "obs" for r in self.config["Alerts"]):
            self.add(sample(stream, record["outputActive"], self.ask("GetStats")))

    # ---- How the stream is doing ----

    def add(self, s):
        with self.samples_gate:
            last = self.samples[-1] if self.samples else None
            # A new stream starts counting again.
            if last and (s["stream"] != last["stream"] or any(s[k] < last[k] for k in ("bytes", "sent", "lost", "drawn", "lagged", "encoded", "skipped"))):
                self.samples = []
            self.samples = [x for x in self.samples if s["at"] - x["at"] <= 10] + [s]

    def health(self, arg):
        if self.state is None:
            return TileView("--", self._short())
        with self.samples_gate:
            return judge(self.samples[0], self.samples[-1], arg) if self.samples else TileView("--")

    def live(self):
        """How a stream or recording is doing, or None with neither."""
        s = self.state
        return self.health("") if s and (s["stream"] or s["record"]) else None

    def _list(self):
        """Scenes and audio sources, for the editor to offer."""
        self.scenes = [s["sceneName"] for s in reversed(self.ask("GetSceneList")["scenes"])]   # OBS lists them bottom first
        names = [i["inputName"] for i in self.ask("GetInputList")["inputs"]]
        self.inputs = [n for n in names if self._maybe("GetInputMute", "inputMuted", inputName=n) is not None]   # a picture has no sound

    def _short(self):
        return "OBS not open" if self.status in ("Not connected", "Connecting...") else "" if self.status == "Connected" else self.status

    def asks(self, tile, arg):
        """Would this tap only ask for a second one?"""
        return arg == "stream" and self.state is not None and (self.confirm[0] != tile or time.monotonic() > self.confirm[1])

    def tap(self, tile, arg):
        s = self.state
        if s is None:
            return self._short()
        kind, _, name = arg.partition("|")
        simple = {"stream": "ToggleStream", "record": "ToggleRecord", "pause": "ToggleRecordPause", "replay": "SaveReplayBuffer",
                  "buffer": "ToggleReplayBuffer", "cam": "ToggleVirtualCam"}
        if self.asks(tile, arg):   # a stray tap should not put anyone on air, or take them off it
            self.confirm = (tile, time.monotonic() + 3)
            return "Tap again to stop" if s["stream"] else "Tap again to go live"
        self.confirm = (None, 0)
        if kind == "pause" and not s["record"]:
            return "Not recording"
        if kind == "replay" and not s["buffer"]:
            return "Replay buffer is off"
        try:
            if kind in simple:
                self.ask(simple[kind])
            elif kind == "scene":
                self.ask("SetCurrentProgramScene", sceneName=name)
            elif kind == "mute":
                self.ask("ToggleInputMute", inputName=name)
            if kind == "replay":
                return "Saved"
            time.sleep(0.1)
            self._look()
        except Refused as e:
            log("obs refused %s: %s" % (kind, e))
            return {600: "Not found in OBS", 604: "Set it up in OBS"}.get(e.code, "OBS refused")
        return None

    def holds(self, arg):
        """For smart tiles: obs|open, obs|stream and so on, or scene|<name>."""
        s, (kind, _, name) = self.state, arg.partition("|")
        return s is not None and (s["scene"] == name if kind == "scene" else name == "open" or bool(s.get(name)))

    def describe(self, arg):
        """(detail, lit)"""
        s = self.state
        if s is None:
            return self._short(), False
        kind, _, name = arg.partition("|")
        long_clock = lambda ms: "%d:%02d:%02d" % (ms // 3600000, ms // 60000 % 60, ms // 1000 % 60)
        if kind == "stream":
            return "LIVE " + long_clock(s["stream_ms"]) if s["stream"] else "Off air", s["stream"]
        if kind == "record":
            return ("Paused " if s["paused"] else "REC ") + long_clock(s["record_ms"]) if s["record"] else "Off", s["record"]
        if kind == "pause":
            return "Paused" if s["paused"] else "Recording" if s["record"] else "Not recording", s["paused"]
        if kind == "replay":
            return "Ready" if s["buffer"] else "Buffer is off", False
        if kind in ("buffer", "cam"):
            return "On" if s[kind] else "Off", s[kind]
        if kind == "scene":
            return "Showing" if s["scene"] == name else "", s["scene"] == name
        if kind == "mute":
            m = s["mutes"].get(name)
            return "Not found in OBS" if m is None else "Muted" if m else "On", bool(m)
        return "Choose an action", False
