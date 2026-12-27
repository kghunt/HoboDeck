"""Tiles that show and control other things: the song playing, weather, calendars, Home Assistant and Twitch."""
import io
import json
import re
import threading
import time
import urllib.error
import urllib.parse
from datetime import datetime, timedelta, timezone

from gi.repository import Gio, GLib
from PIL import Image

from . import icons, ics
from .extras import TileView
from .util import Latest, Trouble, ascii_text, http, log, number


# ---- The song or video playing, from MPRIS, which most players and browsers offer ----

class NowPlaying:
    def __init__(self):
        self.latest = Latest(self._read, 1, 5, "now playing")
        self.last = {}

    @staticmethod
    def _call(name, path, interface, method, args=None, reply=None):
        bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
        r = bus.call_sync(name, path, interface, method, args, None, Gio.DBusCallFlags.NO_AUTO_START, 1500, None)
        return r.unpack() if r else None

    def _players(self):
        """(name, its properties), with any that is playing first."""
        found = []
        for name in self._call("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "ListNames")[0]:
            if name.startswith("org.mpris.MediaPlayer2.") and not name.endswith(".playerctld"):
                try:
                    p = self._call(name, "/org/mpris/MediaPlayer2", "org.freedesktop.DBus.Properties", "GetAll",
                                   GLib.Variant("(s)", ("org.mpris.MediaPlayer2.Player",)))[0]
                    found.append((name, p))
                except GLib.Error:
                    pass
        rank = {"Playing": 0, "Paused": 1}
        return sorted(found, key=lambda f: (rank.get(f[1].get("PlaybackStatus"), 2), f[0] != self.last.get("player")))

    def on(self):
        got = self.latest.get()[0]
        return bool(got) and bool(got.get("playing"))

    def _read(self):
        all_ = self._players()
        if not all_:
            self.last = {}
            return {}
        name, p = all_[0]
        m = p.get("Metadata") or {}
        artist = m.get("xesam:artist") or []
        song = {"player": name, "title": str(m.get("xesam:title") or "").strip(), "artist": ", ".join(artist) if isinstance(artist, list) else str(artist),
                "playing": p.get("PlaybackStatus") == "Playing", "url": str(m.get("mpris:artUrl") or ""), "art": None}
        if song["url"] and song["url"] == self.last.get("url"):
            song["art"] = self.last["art"]
        elif song["url"]:
            try:
                song["art"] = self._art(song["url"])
            except Exception as e:
                log("album art: %s" % type(e).__name__)
        self.last = song
        return song

    @staticmethod
    def _art(url):
        if url.startswith("file:"):
            with open(GLib.filename_from_uri(url)[0], "rb") as f:
                data = f.read(20 << 20)
        else:
            data = http("GET", url, limit=20 << 20)
        im = Image.open(io.BytesIO(data))
        side = min(im.size)   # the middle square, as video pictures are wide
        x, y = (im.width - side) // 2, (im.height - side) // 2
        return icons.remember(icons.colours(im.convert("RGBA").crop((x, y, x + side, y + side))))

    def describe(self):
        s, error = self.latest.get()
        if not s or not s["title"]:
            return TileView(detail=error or "Nothing playing")
        return TileView(label=s["title"] if ascii_text(s["title"]) else "Playing", detail=s["artist"] if s["playing"] else "Paused", icon=s["art"])

    def control(self, action):
        """PlayPause, Next, Previous or Stop, for whichever player is playing."""
        for name, p in self._players():
            try:
                self._call(name, "/org/mpris/MediaPlayer2", "org.mpris.MediaPlayer2.Player", action)
                self.latest.again()
                return None
            except GLib.Error as e:
                log("media: %s" % e.message)
        return "Nothing playing"


# ---- Weather from Open-Meteo, which needs no account ----

def find_places(name):
    """Places with this name: what to show, and the setting for a tile."""
    r = json.loads(http("GET", "https://geocoding-api.open-meteo.com/v1/search?count=8&language=en&format=json&name=" + urllib.parse.quote(name)))
    return [(", ".join(dict.fromkeys(p[k] for k in ("name", "admin1", "country") if p.get(k))),
             "%s|%.2f|%.2f" % (p["name"].replace("|", " "), p["latitude"], p["longitude"])) for p in r.get("results") or []]


def weather_words(code, day):
    """What the World Meteorological Organization's codes mean, and an icon."""
    if code <= 1:
        return ("Sunny", "s:2600") if day else ("Clear", "s:1F319")
    if code <= 3:
        return "Cloudy", "s:2601"
    if code <= 48:
        return "Foggy", "s:1F32B"
    if code >= 95:
        return "Thunder", "s:26A1"
    if 71 <= code <= 77 or code in (85, 86):
        return "Snow", "s:2744"
    return "Drizzle" if code <= 57 else "Showers" if code >= 80 else "Rain", "s:1F327"


class Weather:
    def __init__(self):
        self.places, self.gate = {}, threading.Lock()

    def describe(self, arg):
        """The setting is name|latitude|longitude, then |f for Fahrenheit."""
        p = arg.split("|")
        try:
            lat, lon, f = float(p[1]), float(p[2]), p[3:] == ["f"]
        except (IndexError, ValueError):
            return TileView("--", "Choose a place")

        def ask():
            return json.loads(http("GET", "https://api.open-meteo.com/v1/forecast?latitude=%.2f&longitude=%.2f&current=temperature_2m,weather_code,is_day"
                                   "&daily=temperature_2m_max,temperature_2m_min&forecast_days=1&timezone=auto%s" % (lat, lon, "&temperature_unit=fahrenheit" if f else "")))
        with self.gate:
            latest = self.places.setdefault(arg, Latest(ask, 600, 7200, "weather"))
        w, error = latest.get()
        if not w:
            return TileView("--", error or "Loading")
        words, icon = weather_words(w["current"]["weather_code"], w["current"]["is_day"] == 1)
        r = lambda t: "%d" % int(t + (0.5 if t >= 0 else -0.5))
        return TileView(r(w["current"]["temperature_2m"]) + (" F" if f else " C"),
                        "%s %s/%s" % (words, r(w["daily"]["temperature_2m_max"][0]), r(w["daily"]["temperature_2m_min"][0])), icon=icons.get(icon))


# ---- Calendars that give out an iCalendar address ----

class Calendar:
    def __init__(self, config):
        self.config = config
        self.latest = Latest(self._fetch, 300, 6 * 3600, "calendar")

    def _fetch(self):
        found, today = [], datetime.now().replace(hour=0, minute=0, second=0, microsecond=0)
        for a in self.config.secret("calendar").split():
            text = http("GET", re.sub("^webcal://", "https://", a, flags=re.I)).decode("utf-8", "replace")
            if "BEGIN:VCALENDAR" not in text.upper():
                raise Trouble("Not a calendar")
            found += ics.read(text, today - timedelta(days=1), today + timedelta(days=31))
        return (found,)

    def coming(self):
        """Every event of the next month, or None while that is not known."""
        got = self.latest.get()[0] if self.config.has("calendar") else None
        return got and got[0]

    def status(self):
        if not self.config.has("calendar"):
            return "Not set up"
        got, error = self.latest.get()
        return "Connected, %d events in the next month" % len(got[0]) if got else error or "Connecting..."

    def describe(self, arg, own_label, now=None):
        if not self.config.has("calendar"):
            return TileView("--", "Not set up")
        got, error = self.latest.get()
        return show_event(got[0], arg, own_label, now or datetime.now()) if got else TileView("--", error or "Loading")


def show_event(events, arg, own_label, now):
    """arg is empty for the next event, 2 for the one after, or timed to leave out all-day ones."""
    # An all-day event waits its turn at the end of its first day, so it does not hide the day's meetings.
    turn = lambda e: e.start if not e.all_day else datetime.combine(max(e.start, now).date(), datetime.max.time())
    coming = sorted((e for e in events if e.end > now and not (arg == "timed" and e.all_day)), key=turn)[1 if arg == "2" else 0:]
    if not coming:
        return TileView("--", "Nothing soon")
    e = coming[0]
    days = (e.start.date() - now.date()).days
    day = "Today" if days <= 0 else "Tomorrow" if days == 1 else "%s %d %s" % (e.start.strftime("%a"), e.start.day, e.start.strftime("%b"))
    v = TileView("All day", day, label=e.title if own_label else None)
    if not e.all_day:
        wait = (e.start - now).total_seconds() / 60
        v.value = e.start.strftime("%H:%M")
        v.detail = "Until " + e.end.strftime("%H:%M") if wait <= 0 else "In %d min" % -(-wait // 1) if wait < 60 else day
        v.lit = -5 < wait <= 5
    return v


# ---- Home Assistant, over its REST API ----

DOMAINS = {"light": "Light", "switch": "Switch", "scene": "Scene", "script": "Script", "fan": "Fan", "cover": "Cover", "media_player": "Player",
           "input_boolean": "Switch", "button": "Button", "input_button": "Button", "automation": "Automation", "lock": "Lock", "climate": "Heating",
           "sensor": "Sensor", "binary_sensor": "Sensor"}


def ha_address(typed):
    """http://homeassistant.local:8123, from whatever was typed; None if it is no address."""
    typed = typed.strip().rstrip("/")
    try:
        u = urllib.parse.urlsplit(typed if "://" in typed else "http://" + typed)
        port = u.port or (8123 if u.scheme == "http" else None)
    except ValueError:
        return None
    if u.scheme not in ("http", "https") or not u.hostname:
        return None
    return "%s://%s%s" % (u.scheme, "[%s]" % u.hostname if ":" in u.hostname else u.hostname, ":%d" % port if port else "")


def _entity(arg):
    e = arg.split("|")[0]
    return e if re.fullmatch(r"[a-z_]+\.[a-z0-9_]+", e) else None   # it goes into an address


def _capital(s):
    s = s.replace("_", " ")
    return s[:1].upper() + s[1:]


class HomeAssistant:
    def __init__(self, config):
        self.config = config
        self.all = Latest(self._list, 30, 300, "home assistant")
        self.states, self.gate = {}, threading.Lock()

    @property
    def ready(self):
        return bool(self.config["HaHost"]) and self.config.has("ha")

    def forget(self):
        self.all.forget()
        with self.gate:
            self.states.clear()

    def _send(self, method, path, body=None):
        if not self.ready:
            raise Trouble("Not set up")
        return json.loads(http(method, self.config["HaHost"] + path, body, {"Authorization": "Bearer " + self.config.secret("ha"), "Content-Type": "application/json"}) or b"null")

    def _list(self):
        found = [(s["entity_id"], (s.get("attributes") or {}).get("friendly_name") or s["entity_id"]) for s in self._send("GET", "/api/states")]
        order = list(DOMAINS)
        found = [(i, n.replace("|", " ")) for i, n in found if i.split(".")[0] in DOMAINS]
        return (sorted(found, key=lambda e: (order.index(e[0].split(".")[0]), e[1].lower())),)

    def entities(self):
        """(setting, "Light: Desk") for each thing that can be put on a tile. Empty until connected."""
        got = self.all.get()[0] if self.ready else None
        return [("%s|%s" % e, "%s: %s" % (DOMAINS[e[0].split(".")[0]], e[1])) for e in got[0]] if got else []

    def status(self):
        if not self.ready:
            return "Not set up"
        got, error = self.all.get()
        return "Connected, %d things to choose from" % len(got[0]) if got else "The token was not accepted" if error == "Not allowed" else error or "Connecting..."

    def _state(self, entity):
        with self.gate:
            return self.states.setdefault(entity, Latest(lambda: self._send("GET", "/api/states/" + entity), 2, 10, "home assistant"))

    @staticmethod
    def tappable(arg):
        e = _entity(arg)
        return e is not None and e.split(".")[0] not in ("sensor", "binary_sensor", "climate")

    def describe(self, arg):
        entity = _entity(arg)
        if not entity:
            return TileView(detail="Choose something")
        if not self.ready:
            return TileView(detail="Not set up")
        s, error = self._state(entity).get()
        domain = entity.split(".")[0]
        reading = domain in ("sensor", "climate")
        if s is None:
            return TileView("--" if reading else "", error or "Loading")
        state, a = str(s.get("state")), s.get("attributes") or {}
        unit = str(a.get("unit_of_measurement") or "")
        if state in ("unavailable", "unknown"):   # a button that has never been pressed is unknown too
            return TileView("--" if reading else "", "Unavailable" if state == "unavailable" else "")
        if domain == "climate" and a.get("current_temperature") is not None:
            unit, state = state, str(a["current_temperature"])
        if reading:
            try:
                value = number(float(state), 0 if abs(float(state)) >= 100 else 1)
            except ValueError:
                value = _capital(state)
            if domain == "climate":
                return TileView(value + " C", _capital(unit))
            return TileView(value + ("%" if unit == "%" else " " + unit)) if len(ascii_text(unit)) <= 2 else TileView(value, unit)
        if domain in ("scene", "script", "button", "input_button"):
            on = domain == "script" and state == "on"
            return TileView(detail="Running" if on else "", lit=on)
        bright = a.get("brightness")
        return TileView(detail=_capital(state) + (", %d%%" % max(1, round(bright / 2.55)) if state == "on" and bright is not None else ""),
                        lit=state in ("on", "open", "opening", "unlocked", "playing"))

    def on(self, arg):
        """True or False, or None while that is not known."""
        entity = _entity(arg)
        s = self._state(entity).get()[0] if entity and self.ready else None
        return {"on": True, "off": False}.get(str(s.get("state"))) if s else None

    def tap(self, arg):
        entity = _entity(arg)
        domain = entity.split(".")[0]
        # Never unlocks: a deck is too easy to brush against.
        service = {"scene": "scene/turn_on", "script": "script/turn_on", "button": "button/press", "input_button": "input_button/press",
                   "automation": "automation/trigger", "media_player": "media_player/media_play_pause", "cover": "cover/toggle",
                   "lock": "lock/lock"}.get(domain, "homeassistant/toggle")
        self._send("POST", "/api/services/" + service, {"entity_id": entity})
        self._state(entity).again()
        return "Done" if service.endswith(("turn_on", "press", "trigger")) else None


# ---- Twitch ----

class Twitch:
    SCOPES = "clips:edit channel:manage:broadcast user:write:chat"

    def __init__(self, config):
        self.config = config
        self.tokens = threading.Lock()
        self.user = Latest(self._user, 3600, 86400, "twitch")
        self.stream = Latest(self._stream, 30, 120, "twitch")
        self.followers = Latest(lambda: (self._send("GET", "/channels/followers?first=1&broadcaster_id=" + self._me())["total"],), 60, 600, "twitch")

    @property
    def ready(self):
        return bool(self.config["TwitchId"]) and self.config.has("twitch-access")

    def forget(self):
        for x in (self.user, self.stream, self.followers):
            x.forget()

    def status(self):
        if not self.ready:
            return "Not signed in"
        u, error = self.user.get()
        return "Signed in as " + u["display_name"] if u else error or "Connecting..."

    def _user(self):
        found = self._send("GET", "/users")["data"]
        if not found:
            raise Trouble("No account")
        return found[0]

    def _stream(self):
        found = self._send("GET", "/streams?user_id=" + self._me())["data"]
        return found[0] if found else {}

    def _me(self):
        for _ in range(80):   # the account is nearly always known already
            u, error = self.user.get()
            if u:
                return u["id"]
            if error:
                raise Trouble(error)
            time.sleep(0.1)
        raise Trouble("Timeout")

    def _send(self, method, path, body=None):
        if not self.ready:
            raise Trouble("Not signed in")
        token = self.config.secret("twitch-access")
        try:
            return self._call(method, path, body, token)
        except urllib.error.HTTPError as e:
            if e.code != 401:
                raise
        self._renew(token)
        return self._call(method, path, body, self.config.secret("twitch-access"))

    def _call(self, method, path, body, token):
        return json.loads(http(method, "https://api.twitch.tv/helix" + path, None if body is None else json.dumps(body).encode(),
                               {"Client-Id": self.config["TwitchId"], "Authorization": "Bearer " + token, "Content-Type": "application/json"}) or b"null")

    def _form(self, path, **pairs):
        return json.loads(http("POST", "https://id.twitch.tv/oauth2" + path, urllib.parse.urlencode(pairs).encode(), {"Content-Type": "application/x-www-form-urlencoded"}))

    def _renew(self, old):
        """Tokens last about four hours, and each refresh token works once."""
        with self.tokens:
            if self.config.secret("twitch-access") != old:
                return   # another tile has just done it
            try:
                self._keep(self._form("/token", client_id=self.config["TwitchId"], grant_type="refresh_token", refresh_token=self.config.secret("twitch-refresh")))
            except urllib.error.HTTPError as e:
                if e.code not in (400, 401):
                    raise
                self.sign_out()
                raise Trouble("Sign in again")

    def _keep(self, got):
        self.config.set_secret("twitch-access", got["access_token"])
        self.config.set_secret("twitch-refresh", got.get("refresh_token", ""))

    def sign_out(self):
        self.config.set_secret("twitch-access", "")
        self.config.set_secret("twitch-refresh", "")
        self.forget()

    def begin(self, client):
        """Signing in without a password going anywhere near HoboDeck: Twitch gives a code to approve in a browser."""
        return self._form("/device", client_id=client, scopes=self.SCOPES)

    def finish(self, client, code):
        """True once it has been approved, False while waiting."""
        try:
            got = self._form("/token", client_id=client, scopes=self.SCOPES, device_code=code["device_code"], grant_type="urn:ietf:params:oauth:grant-type:device_code")
        except urllib.error.HTTPError as e:
            if e.code != 400:
                raise
            said = e.read().decode("utf-8", "replace")
            if "authorization_pending" in said:
                return False
            raise Trouble("The code ran out. Try again." if "invalid device code" in said else "Twitch did not accept that.")
        self.config.set(TwitchId=client)
        self._keep(got)
        self.forget()
        return True

    @staticmethod
    def tappable(arg):
        return arg in ("clip", "marker") or arg.startswith("say|")

    def describe(self, arg):
        value = "--" if arg in ("viewers", "followers") else ""
        if not self.ready:
            return TileView(value, "Not signed in")
        if arg == "followers":
            n, error = self.followers.get()
            return TileView(_short(n[0])) if n else TileView("--", error or "Loading")
        if arg.startswith("say|"):
            return TileView()
        s, error = self.stream.get()
        if s is None:
            return TileView(value, error or "Loading")
        if arg != "viewers" or not s:
            return TileView(value, "" if s else "Offline")
        up = (datetime.now(timezone.utc) - datetime.fromisoformat(s["started_at"].replace("Z", "+00:00"))).total_seconds()
        return TileView(_short(s["viewer_count"]), "Live %d:%02d" % (up // 3600, up // 60 % 60), lit=True)

    def tap(self, arg):
        me = self._me()
        try:
            if arg == "clip":
                self._send("POST", "/clips?broadcaster_id=" + me)
                return "Clip made"
            if arg == "marker":
                self._send("POST", "/streams/markers", {"user_id": me, "description": "HoboDeck"})
                return "Marked"
        except urllib.error.HTTPError as e:
            if e.code == 404:
                return "Offline"   # both need a live stream
            raise
        say = arg[4:].strip()
        if not say:
            return "Nothing to say"
        sent = self._send("POST", "/chat/messages", {"broadcaster_id": me, "sender_id": me, "message": say[:500]})["data"]
        return "Sent" if sent and sent[0].get("is_sent") else "Not sent"


def _short(n):
    return str(n) if n < 100000 else "%dk" % (n // 1000) if n < 1000000 else "%.1fM" % (n / 1e6)
