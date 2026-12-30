"""Talks to the running Discord desktop app over its local RPC socket.
Reference: https://docs.discord.com/developers/topics/rpc"""
import json
import os
import re
import socket
import struct
import threading
import time
import urllib.error
import urllib.parse
import uuid

from .audio import is_volume, step
from .util import ascii_text, http, log, spawn

CHANNEL_EVENTS = ("VOICE_STATE_CREATE", "VOICE_STATE_UPDATE", "VOICE_STATE_DELETE", "SPEAKING_START", "SPEAKING_STOP")


NOTE_SCOPE = "rpc.notifications.read"
# TOGGLE_SCREENSHARE and TOGGLE_VIDEO are not in Discord's own documents, but in docs.discord.food's.
CALL_SCOPES = ["rpc.screenshare.read", "rpc.screenshare.write", "rpc.video.read", "rpc.video.write"]


def extra(what):
    """Does Discord have to allow this, apart from the rest?"""
    return what not in ("deafen", "leave")


class SetupError(Exception):
    """Something only the user can fix, so retrying on a timer would be pointless."""


def sockets():
    """Where Discord may be listening. Flatpak and Snap put it in folders of their own."""
    base = os.environ.get("XDG_RUNTIME_DIR") or "/run/user/%d" % os.getuid()
    for folder in ("", "app/com.discordapp.Discord", "app/com.discordapp.DiscordCanary", "app/dev.vencord.Vesktop", "snap.discord", "snap.discord-canary",
                   ".flatpak/com.discordapp.Discord/xdg-run", ".flatpak/dev.vencord.Vesktop/xdg-run"):
        for i in range(10):
            path = os.path.join(base, folder, "discord-ipc-%d" % i)
            if os.path.exists(path):
                yield path


def place(note, room=None, server=None, direct=None):
    """Says where a message was sent. Discord's own title ends with the channel, such as "Sam (#general)", which is used when
    nothing else is known. direct: to you or a group, rather than in a server."""
    m = re.fullmatch(r"(.+?) \(#(.*)\)", note["title"], re.S)
    direct = not m if direct is None else direct
    return {**note, "direct": direct, "room": room or (m[2].split(",")[0] if m and not direct else ""), "server": server or "",
            "title": m[1] if m and not direct else note["title"]}


class Discord:
    """changed and speaking_changed are set by the engine."""

    def __init__(self, config):
        self.config = config
        self.gate, self.write_gate, self.wake = threading.RLock(), threading.Lock(), threading.Event()
        self.changed = lambda: None
        self.speaking_changed = lambda person, on: None
        self.notified = lambda note: None
        # Where messages come from. Discord says only the channel's id, so its name and its server's are asked for once each.
        self.rooms, self.servers, self.waiting = {}, {}, []      # used under gate
        self.wants_notes = lambda: False      # is there an alert for messages? Discord has to allow those, apart from the rest
        self.notes_on = self.notes_refused = self.asked_notes = False
        self.wants_call = lambda: False       # is there a tile for streaming or the camera?
        self.can_stream = self.can_film = self.asked_call = False
        self.plain = False                    # ask only for the usual, as Discord turned the rest down
        self.asking, self.answered, self.awaited, self.agreed = threading.Lock(), threading.Event(), None, True
        self.opened, self.opened_channel = threading.Event(), None
        self.sock = None
        self.status = "Starting"
        self.ask_user = False           # show Discord's permission prompt on the next connection
        self.started = False
        self._clear()

    def _clear(self):
        with self.gate:
            self.people = {}            # by id: name, volume, muted, speaking, and when the deck last changed them
            self.whisper = {}           # while whispering: each quietened person's volume to put back
            self.whispering = False
            self.self_id = self.channel = self.channel_name = None
            self.mute = None            # None until Discord has said
            self.deaf = False
            self.streaming = self.filming = None    # None until Discord has said
            self.tried_refresh = False

    # ---- What the deck shows ----

    def in_order(self):
        with self.gate:
            return sorted((dict(p) for p in self.people.values()), key=lambda p: (p["name"].lower(), p["id"]))

    @property
    def self_muted(self):
        with self.gate:
            return None if self.mute is None else self.mute or self.deaf

    @property
    def self_deafened(self):
        with self.gate:
            return None if self.mute is None else bool(self.deaf)

    def allowed(self, what):
        return not extra(what) or (self.can_film if what == "camera" else self.can_stream)

    # ---- What the deck does ----

    def toggle_deafen(self):
        with self.gate:
            if self.mute is None:
                return False
            self.deaf = on = not self.deaf
        return self._try("SET_VOICE_SETTINGS", {"deaf": on})

    def toggle_stream(self, pid=0):
        """pid: the program to show, or 0 to be asked in Discord."""
        return self._ask("TOGGLE_SCREENSHARE", {"pid": pid} if pid else {})

    def toggle_camera(self):
        return self._ask("TOGGLE_VIDEO", {})

    def leave_call(self):
        return self._ask("SELECT_VOICE_CHANNEL", {"channel_id": None})

    def _ask(self, cmd, args, wait=1.5):
        """False if Discord turns it down. It may not answer until something has been chosen there, so silence is not a no."""
        with self.asking:
            self.answered.clear()
            self.agreed, self.awaited = True, cmd
            try:
                self._send(cmd, args)
                self.answered.wait(wait)
            except OSError as e:
                log("discord %s failed: %s" % (cmd, e))
                return False
            finally:
                self.awaited = None
            return self.agreed

    def toggle_self_mute(self):
        """Like the microphone button in Discord: unmuting also undeafens."""
        with self.gate:
            if self.mute is None:
                return False
            on = not (self.mute or self.deaf)
            args = {"mute": on, **({"deaf": False} if self.deaf else {})}
            self.mute, self.deaf = on, False
        return self._try("SET_VOICE_SETTINGS", args)

    def toggle_whisper(self):
        """Turns everyone in the call down to the whisper volume, or puts them back."""
        with self.gate:
            if self.whispering:
                changes = self._end_whisper()
            else:
                self.whispering, changes = bool(self.people), {}
                for p in self.people.values():
                    self._quieten(p, p["volume"], changes)
        self._set_volumes(changes)
        self.changed()

    def _quieten(self, p, restore, changes):
        self.whisper[p["id"]] = restore
        quiet = min(restore, max(0, min(200, self.config["WhisperVolume"])))
        if p["volume"] != quiet:
            changes[p["id"]] = quiet
        p.update(volume=quiet, set_at=time.monotonic())

    def _end_whisper(self):
        """The volumes to put back, for everyone whispered, here or not."""
        back = dict(self.whisper)
        for p in self.people.values():
            if p["id"] in self.whisper:
                if p["volume"] == back[p["id"]]:
                    del back[p["id"]]
                p.update(volume=self.whisper[p["id"]], set_at=time.monotonic())
        self.whisper, self.whispering = {}, False
        return back

    def _set_volumes(self, volumes):
        for person, volume in volumes.items():
            self._try("SET_USER_VOICE_SETTINGS", {"user_id": person, "volume": volume})

    def apply(self, person, action):
        with self.gate:
            p = self.people.get(person)
            if not p or not is_volume(action):
                return
            self.whisper.pop(person, None)   # changed by hand: keep what they choose now
            p.update(volume=step(p["volume"], action, 200), muted=action == "m" and not p["muted"], set_at=time.monotonic())
            args = {"user_id": person, "volume": p["volume"], "mute": p["muted"]}
        if action != "m":
            self.config.save_volume(person, args["volume"])
        self._try("SET_USER_VOICE_SETTINGS", args)

    @property
    def notes_status(self):
        return "Allowed" if self.notes_on else "Discord said no" if self.notes_refused else "Needs allowing"

    def open_channel(self, channel):
        """Shows a chat in Discord. True once Discord says that is the one it is showing."""
        self.opened_channel = None
        self.opened.clear()
        try:
            self._send("SELECT_TEXT_CHANNEL", {"channel_id": channel})
        except OSError as e:
            log("discord chat failed: %s" % e)
            return False
        return self.opened.wait(4) and self.opened_channel == channel

    # ---- The connection ----

    def start(self):
        if not self.started:
            self.started = True
            spawn(self._run, name="discord")

    def reauthorise(self):
        """After the setup window: drop the connection and authorise afresh."""
        self.ask_user, self.plain = True, False
        s = self.sock
        if s:
            try:
                s.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
        self.wake.set()
        self.start()

    def _say(self, status):
        if status != self.status:
            self.status = status
            self.changed()

    def _run(self):
        while True:
            if not self.config["ClientId"] or not (self.config.has("discord-access") or self.ask_user):
                self._say("Set up Discord in HoboDeck" if not self.config["ClientId"] else "Connect Discord in HoboDeck")
                self.wake.wait()
                self.wake.clear()
                continue
            wait = 3
            try:
                self._session()
            except SetupError as e:
                log("discord: %s" % e)
                self.ask_user, wait = False, None
                self._say(str(e))
            except Exception as e:
                if self.status != "Waiting for Discord":
                    log("discord: %s" % e)
                self._say("Waiting for Discord")
            finally:
                s, self.sock = self.sock, None
                if s:
                    s.close()
                self.notes_on = self.can_stream = self.can_film = False
                self._clear()   # Discord itself puts every volume back when the app disconnects
                self.changed()
            self.wake.wait(wait)
            self.wake.clear()

    def _session(self):
        for path in sockets():
            s = socket.socket(socket.AF_UNIX)
            try:
                s.connect(path)
                self.sock = s
                break
            except OSError:
                s.close()   # left behind by a Discord that has closed
        else:
            raise OSError("Discord is not running")
        self._write(0, {"v": 1, "client_id": self.config["ClientId"]})
        while True:
            op, size = struct.unpack("<II", self._exactly(8))
            if size > 16 << 20:
                raise OSError("not Discord")
            body = self._exactly(size)
            if op == 3:
                with self.write_gate:
                    self.sock.sendall(struct.pack("<II", 4, len(body)) + body)
                continue
            msg = json.loads(body)
            if op == 2:
                if msg.get("code") == 4000:
                    raise SetupError("Discord rejected the client ID")
                raise OSError("closed: %s" % msg.get("message"))
            if op == 1:
                self._handle(msg.get("cmd"), msg.get("evt"), msg.get("data") or {}, msg.get("nonce"))

    def _exactly(self, n):
        got = b""
        while len(got) < n:
            part = self.sock.recv(n - len(got))
            if not part:
                raise OSError("Discord closed the connection")
            got += part
        return got

    def _write(self, op, data):
        body, s = json.dumps(data).encode(), self.sock
        if not s:
            raise OSError("not connected")
        with self.write_gate:
            s.sendall(struct.pack("<II", op, len(body)) + body)

    def _send(self, cmd, args, **more):
        self._write(1, {"cmd": cmd, "args": args, "nonce": "%s %s" % (more.get("evt") or cmd, uuid.uuid4()), **more})     # it comes back with an error, which does not say what for

    def _try(self, cmd, args):
        try:
            self._send(cmd, args)
        except OSError as e:
            log("discord %s failed: %s" % (cmd, e))
            return False
        self.changed()
        return True

    def _handle(self, cmd, evt, data, nonce=None):
        if cmd and cmd == self.awaited:
            self.agreed = evt != "ERROR"
            self.answered.set()
        if evt == "ERROR":
            if cmd in ("SUBSCRIBE", "UNSUBSCRIBE"):
                log("discord refused %s" % (nonce or "").split(" ")[0])
            self._error(cmd, data)
        elif cmd == "DISPATCH":
            self._event(evt, data)
        elif cmd == "AUTHORIZE":
            self._exchange(grant_type="authorization_code", code=data["code"], redirect_uri="http://localhost")
            self.ask_user = False
            self._authenticate()
        elif cmd == "AUTHENTICATE":
            self.self_id = data["user"]["id"]
            with self.gate:
                self.rooms, self.servers = {}, {}
            self._say("Not in a voice channel")
            self._send("SUBSCRIBE", {}, evt="VOICE_CHANNEL_SELECT")
            self._send("GET_SELECTED_VOICE_CHANNEL", {})
            self._send("SUBSCRIBE", {}, evt="VOICE_SETTINGS_UPDATE")
            self._send("GET_VOICE_SETTINGS", {})
            have = data.get("scopes") or []
            self.can_stream, self.can_film = "rpc.screenshare.write" in have, "rpc.video.write" in have
            if "rpc.screenshare.read" in have:
                self._send("SUBSCRIBE", {}, evt="SCREENSHARE_STATE_UPDATE")
            if "rpc.video.read" in have:
                self._send("SUBSCRIBE", {}, evt="VIDEO_STATE_UPDATE")
            self.notes_on = NOTE_SCOPE in have
            if self.notes_on:
                self.notes_refused = False
                self._send("SUBSCRIBE", {}, evt="NOTIFICATION_CREATE")
        elif cmd == "GET_CHANNEL":
            server = data.get("guild_id")
            with self.gate:
                self.rooms[data.get("id")] = (data.get("name") or "", server)
                ask = server and server not in self.servers
            if ask:
                self._send("GET_GUILD", {"guild_id": server})
            self._tell_waiting()
        elif cmd == "GET_GUILD":
            with self.gate:
                self.servers[data.get("id")] = data.get("name") or ""
            self._tell_waiting()
        elif cmd == "SELECT_TEXT_CHANNEL":
            self.opened_channel = data.get("id")
            self.opened.set()
        elif cmd in ("GET_VOICE_SETTINGS", "SET_VOICE_SETTINGS"):
            self._voice(data)
        elif cmd == "GET_SELECTED_VOICE_CHANNEL":
            self._enter(data)

    def _error(self, cmd, data):
        log("discord %s error %s: %s" % (cmd, data.get("code"), data.get("message")))
        if cmd == "SELECT_TEXT_CHANNEL":
            self.opened.set()
            return
        if cmd in ("GET_CHANNEL", "GET_GUILD"):
            self._tell_waiting(True)
            return
        if cmd == "AUTHORIZE" and (self.asked_notes or self.asked_call):
            if self.config.has("discord-access"):
                self.notes_refused, self.ask_user = self.notes_refused or self.asked_notes, False     # carry on with what was allowed before
                raise OSError("the extra permission was not given")
            # Nothing was allowed before, so call volumes should not be lost for the sake of the rest.
            self.plain = True
            self._authorise()
            return
        if cmd == "AUTHENTICATE":
            if not self.tried_refresh and self.config.has("discord-refresh"):
                self.tried_refresh = True
                self._exchange(grant_type="refresh_token", refresh_token=self.config.secret("discord-refresh"))
                self._authenticate()
                return
            self._keep({})
            raise SetupError("Reconnect Discord in HoboDeck")
        if cmd == "SET_VOICE_SETTINGS":
            self._send("GET_VOICE_SETTINGS", {})   # show what it really is
        if cmd == "AUTHORIZE":
            raise SetupError("Discord permission was not given")

    def _event(self, evt, data):
        if evt == "READY":
            if self.ask_user or not self.config.has("discord-access"):
                self._authorise()
            else:
                self._authenticate()
        elif evt in ("SCREENSHARE_STATE_UPDATE", "VIDEO_STATE_UPDATE"):
            if isinstance(data.get("active"), bool):
                with self.gate:
                    if evt == "VIDEO_STATE_UPDATE":
                        self.filming = data["active"]
                    else:
                        self.streaming = data["active"]
                self.changed()
        elif evt == "VOICE_CHANNEL_SELECT":
            self._send("GET_SELECTED_VOICE_CHANNEL", {})
        elif evt == "NOTIFICATION_CREATE":
            note = {"channel": data.get("channel_id"), "title": data.get("title") or "", "body": data.get("body") or "", "mention": self._mentioned(data.get("message"))}
            with self.gate:
                self.waiting.append(note)
                ask = note["channel"] and note["channel"] not in self.rooms
            if ask:
                self._send("GET_CHANNEL", {"channel_id": note["channel"]})
            self._tell_waiting()
            # Not knowing where it is from should not hold it up for long.
            late = threading.Timer(2, lambda: self._tell_waiting(True, note))
            late.daemon = True
            late.start()
        elif evt == "VOICE_SETTINGS_UPDATE":
            self._voice(data)
        elif evt in ("VOICE_STATE_CREATE", "VOICE_STATE_UPDATE"):
            if self._merge(data):
                self.changed()
        elif evt == "VOICE_STATE_DELETE":
            gone = (data.get("user") or {}).get("id")
            with self.gate:
                self.people.pop(gone, None)
                was = self.whisper.pop(gone, None)
            if was is not None:   # Discord keeps a volume for later calls, so do not leave them whispered
                self._set_volumes({gone: was})
            self.changed()
        elif evt in ("SPEAKING_START", "SPEAKING_STOP"):
            person, on = data.get("user_id"), evt == "SPEAKING_START"
            with self.gate:
                if person not in self.people:
                    return
                self.people[person]["speaking"] = on
            self.speaking_changed(person, on)

    def _mentioned(self, message):
        """Who a message mentions: "you", "everyone", "a role" or nobody. Discord does not say which roles are yours."""
        message = message if isinstance(message, dict) else {}
        if any((who.get("id") if isinstance(who, dict) else who) == self.self_id for who in message.get("mentions") or []):
            return "you"
        return "everyone" if message.get("mention_everyone") is True else "a role" if message.get("mention_roles") else ""

    def _tell_waiting(self, all_=False, late=None):
        """Passes on the messages whose channel is known by now, or all of them. late: only if that one is still waiting."""
        ready = []
        with self.gate:
            if late is not None and not any(n is late for n in self.waiting):
                return
            for n in list(self.waiting):
                room, server = self.rooms.get(n["channel"], (None, None))
                known = room is not None and (not server or server in self.servers)
                if known or all_:
                    self.waiting = [x for x in self.waiting if x is not n]
                    ready.append(place(n, room, self.servers.get(server), None if room is None else not server))
        for n in ready:
            self.notified(n)

    def _authorise(self):
        self._say("Approve the request in Discord")
        self.asked_notes = not self.plain and self.wants_notes()
        self.asked_call = not self.plain and self.wants_call()
        self._send("AUTHORIZE", {"client_id": self.config["ClientId"], "scopes": ["rpc", "rpc.voice.read", "rpc.voice.write"]
                                 + [NOTE_SCOPE] * self.asked_notes + CALL_SCOPES * self.asked_call})

    def _authenticate(self):
        self._send("AUTHENTICATE", {"access_token": self.config.secret("discord-access")})

    def _keep(self, tokens):
        self.config.set_secret("discord-access", tokens.get("access_token", ""))
        self.config.set_secret("discord-refresh", tokens.get("refresh_token", ""))

    def _exchange(self, **form):
        """Trades an authorisation code or refresh token for new tokens."""
        form.update(client_id=self.config["ClientId"], client_secret=self.config.secret("discord"))
        try:
            self._keep(json.loads(http("POST", "https://discord.com/api/oauth2/token", urllib.parse.urlencode(form).encode(),
                                       {"Content-Type": "application/x-www-form-urlencoded"})))
        except urllib.error.HTTPError as e:
            if e.code >= 500 or e.code == 429:
                raise
            log("token exchange: %d" % e.code)
            if form["grant_type"] == "refresh_token":
                self._keep({})
            raise SetupError("Discord sign-in failed: check setup")

    def _voice(self, data):
        with self.gate:
            before = (self.mute, self.deaf)
            self.mute, self.deaf = data.get("mute", self.mute), data.get("deaf", self.deaf)
            same = before == (self.mute, self.deaf)
        if not same:
            self.changed()

    def _enter(self, channel):
        with self.gate:
            back = self._end_whisper() if self.whispering else {}
            old, self.channel = self.channel, channel.get("id")
            self.channel_name = (channel.get("name") or "Private call") if self.channel else None
            self.people = {}
            if not self.channel:
                self.streaming = self.filming = None    # both end with the call
        self._set_volumes(back)
        if old != self.channel:
            for where, cmd in ((old, "UNSUBSCRIBE"), (self.channel, "SUBSCRIBE")):
                for evt in CHANNEL_EVENTS if where else ():
                    self._send(cmd, {"channel_id": where}, evt=evt)
        for state in channel.get("voice_states") or []:
            self._merge(state)
        if not self.channel:
            self.status = "Not in a voice channel"
        self.changed()

    def _merge(self, state):
        """Adds or updates one person; True if anything the deck shows changed."""
        user = state.get("user") or {}
        person = user.get("id")
        if not person or person == self.self_id:
            return False
        name = next((n for n in map(ascii_text, (state.get("nick"), user.get("global_name"), user.get("username"))) if n), "User " + person[-4:])
        volume, muted = round(state.get("volume", 100)), bool(state.get("mute"))
        put = None
        with self.gate:
            p = self.people.get(person)
            if p:
                changed = p["name"] != name
                p["name"] = name
                # Ignore echoes of older values while the deck is being tapped.
                if time.monotonic() - p["set_at"] > 1.5 and (p["volume"], p["muted"]) != (volume, muted):
                    changed = True
                    # Changed in Discord itself: follow it, so it is not undone next time.
                    if p["volume"] != volume and person not in self.whisper:
                        self.config.save_volume(person, volume, only_if_saved=True)
                    p.update(volume=volume, muted=muted)
            else:
                changed = True
                # Discord reverts RPC volumes when the app disconnects, so put the saved one back.
                saved = self.config["Volumes"].get(person, volume)
                p = self.people[person] = {"id": person, "name": name, "volume": volume, "muted": muted, "speaking": False, "set_at": 0}
                if self.whispering:   # joined while whispering: quiet them too, and put them back with the rest
                    changes = {}
                    self._quieten(p, saved, changes)
                    put = p["volume"] if p["volume"] != volume else None
                elif saved != volume:
                    p.update(volume=saved, set_at=time.monotonic())
                    put = saved
        if put is not None:
            self._send("SET_USER_VOICE_SETTINGS", {"user_id": person, "volume": put})
        return changed
