"""Controls OBS Studio through its built-in WebSocket server (OBS 28 and later).
Protocol: https://github.com/obsproject/obs-websocket/blob/master/docs/generated/protocol.md"""
import base64
import hashlib
import json
import threading
import time

from . import tiles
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

    def start(self):
        spawn(self._run, name="obs")

    def needed(self):
        return self.wanted or any(t["Kind"] == "obs" or tiles.looks_at(t) in ("obs", "scene") for t in tiles.every_tile(self.config["Pages"]))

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
