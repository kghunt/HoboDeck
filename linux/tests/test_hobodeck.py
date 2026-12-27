"""python3 -m unittest discover -s tests   (from the linux folder)"""
import http.server
import json
import os
import socket
import struct
import sys
import tempfile
import threading
import time
import unittest
from datetime import datetime
from unittest import mock

os.environ.update(HOBODECK_NO_KEYRING="1", XDG_STATE_HOME=tempfile.mkdtemp(), XDG_CONFIG_HOME=tempfile.mkdtemp())
HERE = os.path.dirname(os.path.abspath(__file__))
sys.path[:0] = [HERE, os.path.dirname(HERE)]

from dateutil import tz
from fakedeck import FakeDeck

from hobodeck import audio, config, deck, engine, extras, firmware, icons, ics, keys, obs, pictures, services, sounds, steam, system, tiles, update

T = tiles.new_tile


def until(test, seconds=6):
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        got = test()
        if got:
            return got
        time.sleep(0.02)
    raise AssertionError("never happened")


def page(name, *t, **more):
    return {"Name": name, "Tiles": list(t), **more}


class NoAudio(audio.Audio):
    """Leaves this PC's volumes alone."""

    def __init__(self):
        super().__init__()
        self.sink = {"name": "a", "title": "Speakers", "mute": False, "volume": 50}
        self.source = {"name": "m", "title": "Mic", "mute": False, "volume": 50}
        self.sinks = [{"name": "a", "title": "Speakers"}, {"name": "b", "title": "Headset"}]

    def poll(self):
        return False

    def toggle_mute(self, mic):
        d = self.source if mic else self.sink
        d["mute"] = not d["mute"]


class WithDeck(unittest.TestCase):
    demo = False

    def setUp(self):
        self.config = config.Config(tempfile.mkdtemp())
        with mock.patch.object(engine, "Audio", NoAudio):
            self.engine = engine.Engine(self.config, self.demo)
        self.deck = FakeDeck()
        env = mock.patch.dict(os.environ, HOBODECK_PORTS=self.deck.port)
        env.start()
        self.addCleanup(env.stop)

    def begin(self, *pages):
        if pages:
            self.config.set_pages("Default", list(pages))
        for work in ("_poll_sound", "_poll_apps"):
            setattr(self.engine, work, mock.Mock(__name__=work))
        self.engine.start()
        until(lambda: self.deck.linked)

    def tile(self, slot=0):
        return self.deck.shown["tiles"].get(slot, {})

    def tearDown(self):
        self.engine.stop()
        self.deck.close()
        self.config.flush()
        self.assertEqual(self.deck.problems, [])


class Linking(WithDeck):
    def test_starter_page_readings_and_icons(self):
        self.begin()
        self.assertEqual(self.deck.cfg, (1, 1, 100, 0, 0))
        self.assertEqual((self.deck.shown["title"], self.deck.shown["mode"]), ("PC", "C"))
        until(lambda: self.tile(0)["value"].endswith("%") and "GB" in self.tile(1)["detail"])
        wanted = {t["icon"] for t in self.deck.shown["tiles"].values()} - {""}
        self.assertGreaterEqual(len(wanted), 3)
        until(lambda: all(len(self.deck.icons.get(k, {}).get("pixels", b"")) == 800 for k in wanted))
        until(lambda: self.deck.pings >= 2)

    def test_pages_and_change_page_tiles(self):
        self.begin(page("One", T("page", "go|Three")), page("Two", T("clock")), page("Three", T("page", "prev")))
        self.assertEqual((self.deck.shown["tab"], self.deck.shown["back"], self.deck.shown["next"]), ("One", "Three", "Two"))
        self.deck.say("TAB")
        until(lambda: self.deck.shown["tab"] == "Two")
        self.deck.say("BACK")
        until(lambda: self.deck.shown["tab"] == "One")
        self.deck.touch("p0s0")
        until(lambda: self.deck.shown["tab"] == "Three")
        self.deck.touch("p2s0")
        until(lambda: self.deck.shown["tab"] == "Two")

    def test_submenu_opens_over_its_neighbours_and_closes(self):
        menu = T("submenu", "line|close")
        menu["Sub"] = [T("timer"), T("mic")]
        self.begin(page("One", T("clock"), menu, T("date"), T("cpu")))
        self.deck.touch("p0s1")
        until(lambda: self.tile(0)["id"] == "p0s1k0" and self.tile(2)["id"] == "p0s1k1" and self.tile(3)["id"] == "p0s3")
        self.deck.touch("p0s1k1")
        until(lambda: self.tile(0)["id"] == "p0s0")
        self.assertTrue(self.engine.audio.muted(True))

    def test_hold_does_something_else(self):
        t = T("timer")
        t["Hold"] = T("mic")
        self.begin(page("One", t))
        self.assertTrue(self.tile()["hold"])
        self.deck.touch("p0s0", "h")
        until(lambda: self.engine.audio.muted(True))
        until(lambda: self.tile()["detail"] == "Muted" and self.tile()["lit"] and self.tile()["label"] == "Mic")    # what holding it did, for a moment
        until(lambda: self.tile()["detail"] == "Tap to start")
        self.deck.touch("p0s0")
        until(lambda: self.tile()["detail"] == "Tap to pause" and self.tile()["lit"])

    def test_double_tap_does_something_else(self):
        t = T("timer")
        t["Double"] = T("mic")
        self.begin(page("One", t))
        self.assertEqual((self.tile()["hold"], self.tile()["twice"]), (False, True))
        self.deck.touch("p0s0", "d")
        until(lambda: self.engine.audio.muted(True))
        until(lambda: self.tile()["detail"] == "Muted")
        until(lambda: self.tile()["detail"] == "Tap to start")
        self.assertIsNone(tiles.normalise_tile({**t, "Double": T("cpu")})["Double"])

    def test_mute_icons_follow_what_they_mute(self):
        key = lambda code: icons.get("g:" + code).key
        own = {**T("mic"), "Icon": "g:E735"}
        self.begin(page("One", T("mute"), T("mic"), own, {**T("mute"), "Icon": ""}))
        shown = lambda: [self.tile(i)["icon"] for i in range(4)]
        self.assertEqual(shown(), [key("E767"), key("E720"), key("E735"), ""])
        self.deck.touch("p0s0")
        self.deck.touch("p0s1")
        until(lambda: shown() == [key("E74F"), key("F781"), key("E735"), ""])      # one the user chose stays, as does none
        until(lambda: len(self.deck.icons.get(key("F781"), {}).get("pixels", b"")) == 800)
        self.deck.touch("p0s0")
        self.deck.touch("p0s1")
        until(lambda: shown()[:2] == [key("E767"), key("E720")])

    def test_pictures_that_fill_a_tile(self):
        from PIL import Image
        im = Image.effect_noise((300, 200), 90).convert("RGB")
        spec = pictures.setting(im)
        t = {**T("timer", label="Mine"), "Icon": spec}
        self.deck.spoil = 1
        self.begin(page("One", t, {**T("mic"), "Icon": spec}, {**T("mic"), "Icon": "f:nonsense"}))
        key = pictures.key(spec)
        self.assertEqual([self.tile(i)["icon"] for i in range(3)], [key, key, ""])
        self.assertEqual((self.tile(0)["value"][:1], self.tile(1)["detail"], self.tile(2)["detail"]), ("0", "", "On"))
        until(lambda: key in self.deck.pictures)
        self.assertEqual(self.deck.pictures[key], pictures.made(key, 105, 102))
        frames = self.deck.frames
        until(lambda: self.deck.frames > frames)        # the page is drawn again once it is kept

    def test_an_older_deck_gets_a_small_picture(self):
        from PIL import Image
        self.deck.version = 17
        spec = pictures.setting(Image.new("RGB", (50, 50), (255, 0, 0)))
        self.begin(page("One", {**T("mic"), "Icon": spec}))
        self.assertEqual((self.tile()["icon"], self.tile()["detail"]), (icons.get(spec).key, "On"))
        until(lambda: len(self.deck.icons.get(self.tile()["icon"], {}).get("pixels", b"")) == 800)

    def test_smart_tile(self):
        smart = lambda arg, then, other, name="": tiles.normalise_tile({**T("smart", arg, name), "Sub": [then, other]})
        self.begin(page("One", smart("time|0-24", T("page", "go|Two"), T("mic")), smart("app|nosuch-thing", T("page", "go|Two"), T("mic"), "Mine")), page("Two", T("date")))
        self.assertEqual((self.tile(0)["label"], self.tile(0)["lit"]), ("Two", True))
        self.assertEqual((self.tile(1)["label"], self.tile(1)["detail"], self.tile(1)["lit"]), ("Mine", "Mic", False))
        self.deck.touch("p0s1")
        until(lambda: self.engine.audio.muted(True))
        self.deck.touch("p0s0")
        until(lambda: self.tile(0).get("label") == time.strftime("%A"))

    def test_macro_shortcut_and_missing_permission(self):
        with mock.patch.object(keys, "press") as press, mock.patch.object(keys, "prepare"):
            self.begin(page("One", T("macro", "keys Ctrl+C\nwait 10\nmic"), T("keys", "Ctrl+Nonsense")))
            self.deck.touch("p0s0")
            until(lambda: press.called and self.engine.audio.muted(True))
            press.assert_called_with([29, 46])
            self.deck.touch("p0s1")
            until(lambda: self.tile(1)["detail"] == "Not understood" and self.tile(1)["lit"])

    def test_screen_settings_and_replugging(self):
        self.begin(page("One", T("clock")), page("Two", T("date")))
        self.config.change_screen(self.deck.id, Rotation=2, Brightness=40)
        self.engine.decks.refresh()
        until(lambda: self.deck.cfg == (2, 1, 40, 0, 0))
        self.deck.say("TAB")
        until(lambda: self.deck.shown["tab"] == "Two")
        self.deck.linked = False   # it restarts, and says hello again
        until(lambda: self.deck.linked and self.deck.shown["tab"] == "Two")

    def test_page_follows_the_game(self):
        self.begin(page("One", T("clock")), page("Game", T("date"), Games="snowrunner.exe, Portal (Steam)"))
        d = self.engine.decks.now()[0]
        self.engine.follow(d, "SnowRunner.exe")
        until(lambda: self.deck.shown["tab"] == "Game")
        self.engine.follow(d, None)
        until(lambda: self.deck.shown["tab"] == "One")

    def test_firmware_update_over_usb(self):
        self.begin()
        image = os.urandom(0x10000) + os.urandom(9000)
        self.deck.damage = 2
        shown = []
        port = self.deck.port
        self.assertTrue(self.engine.decks.with_port(port, lambda: deck.update(deck.open_port(port), image, shown.append)))
        self.assertEqual(self.deck.updated, image[0x10000:])
        self.assertEqual(shown[-1], 100)
        until(lambda: self.deck.linked)

    def test_two_decks_have_pages_of_their_own(self):
        self.begin(page("One", T("clock")))
        other = FakeDeck("0000ffffffff")
        self.addCleanup(other.close)
        with mock.patch.dict(os.environ, HOBODECK_PORTS=self.deck.port + ":" + other.port):
            until(lambda: other.linked)
            self.assertEqual(other.shown["title"], "One")   # it starts with a copy
            self.config.set_pages(self.config.profile_of(other.id), [page("Mine", T("date"))])
            self.engine.pages_changed()
            until(lambda: other.shown["title"] == "Mine")
            self.assertEqual(self.deck.shown["title"], "One")


class Demo(WithDeck):
    demo = True

    def test_discord_page(self):
        self.begin()
        self.assertEqual((self.deck.shown["mode"], self.deck.shown["title"], len(self.deck.shown["people"])), ("D", "Demo channel", 6))
        self.deck.touch("1", "+")
        until(lambda: self.deck.shown["people"][0]["volume"] == 110)
        self.deck.touch("1", "m")
        until(lambda: self.deck.shown["people"][0]["muted"])
        self.deck.say("W")
        until(lambda: self.deck.shown["whisper"])

    def test_call_menu(self):
        self.begin(page("One", T("callmenu", "page")))
        self.deck.say("TAB")
        until(lambda: self.deck.shown["tab"] == "One")
        self.deck.touch("p0s0")
        until(lambda: self.tile(5).get("id") == "callmore" and self.tile(1)["volume"] == 5)
        self.deck.touch("callmore")
        until(lambda: self.tile(1)["label"] == "MusicBot" and self.tile(2)["label"] == "Page two")


# ---- Other programs, pretended ----

class FakeDiscord:
    """Enough of Discord's RPC to sign in, join a call and change volumes."""

    def __init__(self, path):
        self.server = socket.socket(socket.AF_UNIX)
        self.server.bind(path)
        self.server.listen(1)
        self.got = []
        threading.Thread(target=self._run, daemon=True).start()

    def send(self, cmd, data, evt=None):
        body = json.dumps({"cmd": cmd, "evt": evt, "data": data}).encode()
        self.conn.sendall(struct.pack("<II", 1, len(body)) + body)

    def _run(self):
        self.conn, _ = self.server.accept()
        f = self.conn.makefile("rb")
        while True:
            head = f.read(8)
            if len(head) < 8:
                return
            op, n = struct.unpack("<II", head)
            m = json.loads(f.read(n))
            self.got.append(m)
            cmd = m.get("cmd")
            if op == 0:
                self.send("DISPATCH", {"v": 1}, "READY")
            elif cmd == "AUTHENTICATE":
                self.send(cmd, {"user": {"id": "99"}})
            elif cmd == "GET_VOICE_SETTINGS":
                self.send(cmd, {"mute": False, "deaf": False})
            elif cmd == "GET_SELECTED_VOICE_CHANNEL":
                self.send(cmd, {"id": "5", "name": "Friends", "voice_states": [
                    {"nick": "Zo\u00eb", "user": {"id": "1", "username": "z"}, "volume": 100, "mute": False},
                    {"nick": None, "user": {"id": "2", "username": "bob"}, "volume": 100, "mute": False}, {"nick": "Me", "user": {"id": "99"}}]})


class WithDiscord(WithDeck):
    def test_call(self):
        run = tempfile.mkdtemp()
        os.mkdir(run + "/snap.discord")
        fake = FakeDiscord(run + "/snap.discord/discord-ipc-0")
        self.config.set(ClientId="123456789012345678", Volumes={"1": 60})
        self.config.set_secret("discord-access", "token")
        with mock.patch.dict(os.environ, XDG_RUNTIME_DIR=run):
            self.begin()
            until(lambda: len(self.deck.shown["people"]) == 2)
        people = self.deck.shown["people"]
        self.assertEqual([(p["name"], p["volume"]) for p in people], [("bob", 100), ("Zoe", 60)])
        asked = lambda: [m["args"] for m in fake.got if m.get("cmd") == "SET_USER_VOICE_SETTINGS"]
        self.assertIn({"user_id": "1", "volume": 60}, asked())   # the volume from last time
        self.deck.touch("2", "-")
        until(lambda: {"user_id": "2", "volume": 90, "mute": False} in asked())
        self.assertEqual(self.config["Volumes"]["2"], 90)
        for level in ("=500", "=5x", "=", "=140"):      # from a slider; the first is beyond the top
            self.deck.touch("2", level)
        until(lambda: {"user_id": "2", "volume": 140, "mute": False} in asked())
        self.assertEqual(self.config["Volumes"]["2"], 140)
        self.assertEqual([a["volume"] for a in asked() if a["user_id"] == "2"], [90, 200, 140])
        self.deck.touch("2", "=90")
        until(lambda: self.config["Volumes"]["2"] == 90)
        self.deck.say("W")
        until(lambda: {"user_id": "1", "volume": 10} in asked() and {"user_id": "2", "volume": 10} in asked())
        self.deck.say("W")
        until(lambda: asked().count({"user_id": "1", "volume": 60}) == 2)
        fake.send("DISPATCH", {"user_id": "2"}, "SPEAKING_START")
        until(lambda: self.deck.speaking.get("2"))
        mic = until(lambda: next((t for t in self.deck.shown["tiles"].values() if t["id"] == "dmic"), None))
        self.assertEqual(mic["detail"], "On")
        self.deck.touch("dmic")
        until(lambda: any(m.get("cmd") == "SET_VOICE_SETTINGS" and m["args"] == {"mute": True} for m in fake.got))


class Web(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        self.server.got.append((self.command, self.path, dict(self.headers), self.rfile.read(int(self.headers.get("Content-Length") or 0))))
        states = [{"entity_id": "light.desk", "state": "on", "attributes": {"friendly_name": "Desk", "brightness": 128}},
                  {"entity_id": "sensor.t", "state": "21.46", "attributes": {"unit_of_measurement": "\u00b0C"}}, {"entity_id": "zone.home", "state": "0"}]
        if self.path == "/redirect":
            self.send_response(302)
            self.send_header("Location", "/stolen")
            self.end_headers()
            return
        body = states if self.path == "/api/states" else next((s for s in states if self.path.endswith(s["entity_id"])), {"a": [{"b": 1.234}], "n": True})
        self.send_response(200 if self.path != "/missing" else 404)
        self.end_headers()
        self.wfile.write(json.dumps(body).encode())

    do_POST = do_GET

    def log_message(self, *a):
        pass


class WithWeb(WithDeck):
    def setUp(self):
        super().setUp()
        self.web = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Web)
        self.web.got = []
        self.at = "http://127.0.0.1:%d" % self.web.server_port
        threading.Thread(target=self.web.serve_forever, daemon=True).start()
        self.addCleanup(self.web.server_close)
        self.addCleanup(self.web.shutdown)

    def test_values_webhooks_and_home_assistant(self):
        self.config.set(HaHost=self.at)
        self.config.set_secret("ha", "secret")
        self.begin(page("One", T("web", self.at + "/x\na[0].b\nn"), T("webhook", "POST " + self.at + "/hook\nX-A: b\n\n{\"c\": 1}"),
                        T("webhook", "GET " + self.at + "/missing"), T("ha", "light.desk|Desk"), T("ha", "sensor.t|Temp"), T("webhook", "POST " + self.at + "/redirect\nAuthorization: x")))
        until(lambda: (self.tile(0)["value"], self.tile(0)["detail"]) == ("1.23", "Yes"))
        self.assertEqual(self.tile(1)["detail"], "POST 127.0.0.1")
        for i in (1, 2, 5):
            self.deck.touch("p0s%d" % i)
        until(lambda: self.tile(1)["detail"] == "Sent" and self.tile(2)["detail"] == "Error 404")
        hook = next(g for g in self.web.got if g[1] == "/hook")
        self.assertEqual((hook[0], hook[2]["X-A"], hook[2]["Content-Type"], hook[3]), ("POST", "b", "application/json", b'{"c": 1}'))
        until(lambda: self.tile(5)["detail"] == "Error 302")
        self.assertFalse([g for g in self.web.got if g[1] == "/stolen"])   # a token never follows a redirect
        until(lambda: self.tile(3)["detail"] == "On, 50%" and self.tile(3)["lit"] and self.tile(4)["value"] == "21.5 C")
        self.deck.touch("p0s3")
        until(lambda: any(g[1] == "/api/services/homeassistant/toggle" and json.loads(g[3]) == {"entity_id": "light.desk"} for g in self.web.got))
        until(lambda: [s for s, _ in self.engine.home.entities()] == ["light.desk|Desk", "sensor.t|sensor.t"])


class Parts(unittest.TestCase):
    def test_cutting_sounds(self):
        for arg, want in (("/a.wav", ("/a.wav", 100, "", 0, 0)), ("/a.wav\n60\nloop", ("/a.wav", 60, "loop", 0, 0)), ("/a.wav\n60\n\n0.5\n2.25", ("/a.wav", 60, "", 0.5, 2.25)),
                          ("/a.wav\n60\n\n1.5\n0", ("/a.wav", 60, "", 1.5, 0)), ("/a.wav\n60\n\n3\n2", ("/a.wav", 60, "", 0, 0)), ("/a.wav\n60\n\nnan\n-4", ("/a.wav", 60, "", 0, 0)), ("/a.wav\n60\n\ninf\nx", ("/a.wav", 60, "", 0, 0))):
            self.assertEqual(sounds.parse(arg), want)
        self.assertEqual(sounds.setting("/a.wav", 60, "loop"), "/a.wav\n60\nloop")
        self.assertEqual(sounds.setting("/a.wav", 60, "", 0.5, 2.25), "/a.wav\n60\n\n0.5\n2.25")
        self.assertEqual(sounds.setting("/a.wav", 60, "", 123.456), "/a.wav\n60\n\n123.46\n0")

    def test_looking_for_a_new_version(self):
        def answer(tag, *names, page=update.PAGES + "tag/x"):
            return mock.patch.object(update.util, "http", return_value=json.dumps({"tag_name": tag, "html_url": page, "assets": [{"name": n} for n in names]}).encode())
        self.assertTrue(update.parse(update.VERSION))
        with mock.patch.object(update, "VERSION", "1.24"):
            for tag, names in (("v1.24", ["a.deb"]), ("v1.24.0", ["a.deb"]), ("v1.9", ["a.deb"]), ("v1.25", ["HoboDeck.zip"]), ("v1.25-test", ["a.deb"]), (None, ["a.deb"])):
                with answer(tag, *names):
                    self.assertIsNone(update.look(), tag)
            with answer("v1.100", "HoboDeck.zip", "a.rpm"):
                self.assertEqual(update.look(), ("v1.100", update.PAGES + "tag/x"))
            with answer("v2", "a.deb", page="https://elsewhere.test/"):
                self.assertEqual(update.look(), ("v2", update.PAGES + "latest"))

    def test_pages_survive_anything(self):
        for bad in (None, 3, {}, {"Tiles": 7}, {"Tiles": [None, 3, {"Kind": "future"}, {"Kind": [], "Colour": "x", "Hold": 9}]}):
            p = tiles.normalise_page(bad)
            self.assertEqual(len(p["Tiles"]), 6)
            self.assertEqual({t["Kind"] for t in p["Tiles"]}, {""})
        nested = tiles.normalise_tile({"Kind": "submenu", "Sub": [{"Kind": "submenu"}, {"Kind": "cpu"}]})
        self.assertEqual([t["Kind"] for t in nested["Sub"]], ["", "cpu", "", "", ""])

    def test_page_files_and_name_clashes(self):
        p = tiles.normalise_page(page("PC", T("page", "go|PC"), T("webhook", "POST https://x/secret")))
        kept = tiles.read_page_file(json.loads(json.dumps(tiles.page_file([p], True))))
        self.assertEqual(kept[0]["Tiles"][1]["Arg"], "")
        both = tiles.add_pages([p], [p])
        self.assertEqual((both[1]["Name"], both[1]["Tiles"][0]["Arg"]), ("PC 2", "go|PC 2"))
        self.assertRaises(ValueError, tiles.read_page_file, {"Pages": []})

    def test_submenu_squares(self):
        self.assertEqual(tiles.submenu_slots(1, "line", False), [0, 2])
        self.assertEqual(tiles.submenu_slots(2, "2x2", False), [1, 4, 5])
        self.assertEqual(tiles.submenu_slots(3, "line", True), [1, 5])
        self.assertEqual(tiles.submenu_slots(5, "page", True), [0, 1, 2, 3, 4])

    def test_labels(self):
        for kind, arg, want in (("open", "https://www.youtube.com/", "youtube.com"), ("open", "obs --startreplaybuffer", "obs"), ("open", '"/opt/a b/game.x86" -w', "game"),
                                ("open", "org.gnome.Calculator.desktop", "Calculator"), ("steam", "game|620|Portal 2", "Portal 2"), ("steam", "recent|1", "Last game"),
                                ("steam", "close|620|Portal 2", "Close Portal 2"), ("page", "go|Games", "Games"), ("sound", "/a/Tada.wav\n50", "Tada"), ("obs", "scene|Live", "Live"),
                                ("ha", "light.x|Desk", "Desk"), ("twitch", "say|hi all", "hi all"), ("open", "", "Open"), ("steam", "", "Steam")):
            self.assertEqual(tiles.default_label(T(kind, arg)), want, (kind, arg))

    def test_every_kind_has_a_label_and_can_be_drawn(self):
        c = config.Config(tempfile.mkdtemp())
        with mock.patch.object(engine, "Audio", NoAudio):
            e = engine.Engine(c)
        view = deck.View(None)
        with mock.patch.object(engine, "log") as log:
            for kind in tiles.NAMES:
                line = e._tile_line(view, "p0s0", 0, tiles.normalise_tile(T(kind)))
                self.assertEqual(line.count("\t"), 12)
                self.assertLess(len(line), 250)
        self.assertEqual(log.call_args_list, [])

    def test_settings_are_kept_private_and_never_lost(self):
        d = tempfile.mkdtemp()
        c = config.Config(d)
        c.set(WhisperVolume=25)
        c.set_secret("ha", "hush")
        c.flush()
        self.assertEqual(os.stat(c.path).st_mode & 0o777, 0o600)
        self.assertEqual(os.stat(d + "/secrets.json").st_mode & 0o777, 0o600)
        self.assertNotIn("hush", open(c.path).read())
        again = config.Config(d)
        self.assertEqual((again["WhisperVolume"], again.secret("ha")), (25, "hush"))
        again.set_secret("ha", "")
        self.assertEqual((again.secret("ha"), again.has("ha")), ("", False))
        with open(c.path, "w") as f:
            f.write("{broken")
        config.Config(d)
        self.assertEqual(open(c.path + ".unreadable").read(), "{broken")

    def test_icons(self):
        from PIL import Image
        im = Image.new("RGBA", (80, 40), (0, 0, 0, 0))
        im.paste((255, 0, 0, 255), (0, 0, 40, 40))
        d = icons.colours(im)
        self.assertEqual((d.mask, d.pixels[0], d.palette[0]), (False, 0, 0))       # see-through above it
        at = 20 * 40 + 5
        self.assertEqual(d.palette[d.pixels[at // 2] >> 4], 0xF800)
        self.assertTrue(all(len(x) < 256 for x in d.lines()))
        self.assertEqual(len(d.key), 8)
        for code, name, _ in icons.SYMBOLS:
            self.assertTrue(any(icons.get("g:" + code).pixels), name)

    def test_full_pictures(self):
        from PIL import Image
        for size in ((4000, 300), (300, 4000), (20, 20), (400, 300), (1, 1)):
            im = Image.effect_noise(size, 100).convert("RGB")
            spec = pictures.setting(im)
            self.assertLess(len(spec), 20000)               # the most a tile's setting may be
            self.assertEqual(tiles.normalise_tile({**T("mic"), "Icon": spec})["Icon"], spec)
            for w, h in ((105, 102), (118, 94)):
                data = pictures.made(pictures.key(spec), w, h)
                self.assertEqual(len(data), 512 + w * h)
        half = Image.new("RGBA", (200, 200), (0, 0, 0, 0))
        half.paste((0, 0, 255, 255), (0, 100, 200, 200))
        k = pictures.key(pictures.setting(half))
        data = pictures.made(k, 105, 102)
        colour = lambda x, y: struct.unpack_from("<H", data, 2 * data[512 + y * 105 + x])[0]
        self.assertGreater(colour(50, 90) & 31, 28)         # blue below, the tile's own grey where it is see-through
        self.assertLess(colour(50, 10) & 31, 10)
        lines = pictures.answer(["PIC", k, "105", "102", "1500"])
        self.assertTrue(all(len(x) < 256 for x in lines))
        self.assertEqual(len(lines), 11)
        for bad in (["PIC", "pnothing", "105", "102", "0"], ["PIC", k, "9999", "102", "0"], ["PIC", k, "x", "102", "0"], ["PIC", k, "105", "102", "99999"]):
            self.assertIsNone(pictures.answer(bad))

    def test_a_page_goes_to_another_deck(self):
        c = config.Config(tempfile.mkdtemp())
        for i in ("aaaa", "bbbb"):
            c.use_deck(["CYDDECK", "18", i, "1", "1", "100", "0"])
        a, b = c.profile_of("aaaa"), c.profile_of("bbbb")
        if a == b:
            self.skipTest("these decks share their pages")
        c.set_pages(a, [page("One", T("clock"))])
        c.set_pages(b, [page("One", T("date"))])
        now = c.send_page(c.pages_copy(a)[0], "bbbb")
        self.assertNotEqual(now, "One")
        self.assertEqual([p["Tiles"][0]["Kind"] for p in c.pages_copy(b)], ["date", "clock"])
        self.assertEqual(len(c.pages_copy(a)), 1)

    def test_times(self):
        self.assertEqual([extras.duration(x) for x in ("5:00", "1:30:00", "90", "10m", "1.5h", "nope", "")], [300, 5400, 90, 600, 5400, 300, 300])
        self.assertEqual([extras.clock(x) for x in (0, 61, 3661)], ["0:00", "1:01", "1:01:01"])

    def test_smart_settings(self):
        self.assertEqual(tiles.times("9-17:30"), (540, 1050))
        for bad in ("", "18", "x-y", "25-26", "18:60-19", "24:30-1", "1-2-3"):
            self.assertIsNone(tiles.times(bad), bad)
        self.assertEqual([tiles.between("22-6:30", m) for m in (23 * 60, 389, 390, 1200)], [True, True, False, False])
        t = tiles.normalise_tile({"Kind": "smart", "Arg": "scene|Live", "Sub": [{"Kind": "obs", "Arg": "replay"}, {"Kind": "cpu"}]})
        self.assertEqual([x["Kind"] for x in t["Sub"]], ["obs", ""])   # a reading does nothing when tapped
        self.assertEqual((tiles.label(t), tiles.looks_at(t)), ("Save replay", "scene"))
        self.assertEqual(len(tiles.normalise_tile(T("smart"))["Sub"]), 2)
        self.assertEqual([k for k, _, _ in tiles.KINDS][0], "")
        names = [n.lower() for _, n, _ in tiles.KINDS[1:]]
        self.assertEqual(names, sorted(names))
        self.assertTrue(system.running(os.path.basename(sys.executable)) or system.running("python3"))
        self.assertFalse(system.running("nosuch-thing") or system.running(""))

    def test_holding_a_key(self):
        self.assertIsNone(extras.problem("hold W 800"))
        for bad in ("hold W", "hold W 0", "hold W 99999", "hold 500", "hold Nonsense 500"):
            self.assertEqual(extras.problem(bad), bad)

    def test_macros(self):
        self.assertIsNone(extras.problem("keys Ctrl+C\nwait 500\ntype hi\nopen x\nmedia Next\nmute\n---\nmic"))
        self.assertEqual(extras.problem("mute\nmedia Sideways"), "media Sideways")
        self.assertEqual(extras.halves("a\n---\nb"), ["a\n", "\nb"])
        self.assertEqual(extras.halves("a"), ["a", "a"])

    def test_keys(self):
        self.assertEqual(keys.parse("Alt+F4"), [56, 62])
        self.assertEqual(keys.parse("Win+Shift+Right"), [125, 42, 106])
        self.assertIsNone(keys.parse("Ctrl+"))
        self.assertIsNone(keys.parse("Hyper+X"))
        gb, us, de = (keys.characters(x) for x in ("gb", "us", "de"))
        self.assertEqual((gb['"'], us['"'], us["a"]), ((3, [42]), (40, [42]), (30, [])))
        self.assertEqual((de["z"], de["@"]), ((21, []), (16, [100])))

    def test_firmware_comes_out_of_the_release(self):
        import zipfile
        with zipfile.ZipFile(os.path.join(HERE, "../../release/HoboDeck.zip")) as z:
            image = firmware.extract(z.read("HoboDeck.exe"))
        self.assertEqual((image[0x1000], image[0x10000]), (0xE9, 0xE9))
        self.assertRaises(ValueError, firmware.extract, b"\0" * 100000)

    def test_steam(self):
        root = tempfile.mkdtemp()
        other = tempfile.mkdtemp()
        os.makedirs(root + "/steamapps")
        os.makedirs(other + "/steamapps")
        acf = '"AppState"\n{\n\t"appid"\t\t"%s"\n\t"name"\t\t"%s"\n\t"StateFlags"\t\t"%d"\n\t"LastPlayed"\t\t"%d"\n}\n'
        open(root + "/steamapps/libraryfolders.vdf", "w").write('"libraryfolders"\n{\n"0"\n{\n"path"\t"%s"\n}\n"1"\n{\n"path"\t"%s"\n}\n}' % (root, other))
        open(root + "/steamapps/appmanifest_620.acf", "w").write(acf % (620, "Portal\u2122 2", 4, 100))
        open(root + "/steamapps/appmanifest_9.acf", "w").write(acf % (9, "Proton 9.0", 4, 0))
        open(other + "/steamapps/appmanifest_70.acf", "w").write(acf % (70, "Half-Life", 6, 200))
        self.assertEqual([(g["id"], g["name"]) for g in steam.games(root)], [("70", "Half-Life"), ("620", "Portal 2")])
        on = [None]
        s = steam.Steam(lambda: on[0])
        with mock.patch.object(steam, "root", lambda: root), mock.patch.object(system, "launch") as launch, mock.patch.object(system, "close_game", return_value={30, 40}) as close, \
                mock.patch.object(system, "game_has", return_value=False) as still:
            until(s.list)
            self.assertEqual(s.describe("recent|1", True).label, "Half-Life")
            self.assertEqual(s.describe("updates", True).value, "1")
            self.assertEqual(s.tap("t", "game|620|Portal 2"), "Starting")
            launch.assert_called_with(["xdg-open", "steam://rungameid/620"])
            self.assertEqual(s.tap("t", "game|620;rm|x"), "Choose a game")
            on[0] = "620"
            self.assertEqual(s.tap("t", "close"), "Tap again to close")
            self.assertEqual(s.tap("t", "close"), "Closing")
            close.assert_called_with(False)
            self.assertFalse(s.asks("t", "close", True))
            self.assertEqual(s.tap("t", "close", True), "Closing")   # one hold is enough
            close.assert_called_with(False)
            still.return_value = True
            self.assertEqual(s.tap("t", "close", True), "Closing")   # and the next forces it
            close.assert_called_with(True)
            self.assertEqual(s.tap("t", "close|70|Half-Life", True), "Not running")

    def test_closing_a_real_program(self):
        """Stand-ins for a game: one that stops when asked, and one that has to be made to."""
        import subprocess
        for stubborn in (False, True):
            code = "import signal, time\n%sprint('up', flush=True)\ntime.sleep(60)" % ("signal.signal(signal.SIGTERM, signal.SIG_IGN)\n" if stubborn else "")
            p = subprocess.Popen([sys.executable, "-c", code], stdout=subprocess.PIPE)
            self.addCleanup(p.stdout.close)
            self.addCleanup(p.kill)
            p.stdout.readline()
            game = lambda procs: ("620", {p.pid}) if p.poll() is None else None
            s = steam.Steam(lambda: "620")
            with mock.patch.object(steam, "root", lambda: "/"), mock.patch.object(system, "steam_game", game):
                self.assertEqual(s.tap("t", "close", True), "Closing")
                if stubborn:
                    time.sleep(0.5)
                    self.assertTrue(s.still_open())
                    self.assertEqual(s.tap("t", "close", True), "Closing")
                p.wait(5)
                self.assertFalse(s.still_open())

    def test_the_game_steam_is_running(self):
        procs = {10: (1, ["steam"]), 20: (10, ["/x/reaper", "SteamLaunch", "AppId=620", "--", "x"]), 30: (20, ["proton"]),
                 40: (30, ["Z:\\games\\portal2.exe"]), 50: (1, ["firefox"])}
        self.assertEqual(system.steam_game(procs), ("620", {30, 40}))
        self.assertIsNone(system.steam_game({10: (1, ["steam"]), 11: (1, ["grep", "SteamLaunch"])}))
        a = NoAudio()
        a.streams = [{"index": 1, "exe": "wine64-preloader", "name": "portal2.exe", "pid": 40, "volume": 70, "muted": False, "active": True}]
        g = system.Games({"Games": [], "NotGames": []}, a, lambda i: "Portal 2")
        with mock.patch.object(system, "processes", lambda: procs):
            self.assertTrue(g.poll())
            self.assertFalse(g.poll())
        self.assertEqual(g.current, {"name": "Portal 2", "exe": "portal2.exe", "volume": 70, "muted": False})

    def test_calendar(self):
        text = "\r\n".join(["BEGIN:VCALENDAR", "BEGIN:VTIMEZONE", "TZID:Odd", "BEGIN:STANDARD", "DTSTART:20200101T000000", "TZOFFSETFROM:+0200", "TZOFFSETTO:+0200", "END:STANDARD", "END:VTIMEZONE",
            "BEGIN:VEVENT", "UID:a", "SUMMARY:Stand", " up\\, daily", "DTSTART;TZID=Odd:20260105T100000", "DTEND;TZID=Odd:20260105T101500", "RRULE:FREQ=WEEKLY;BYDAY=MO,TU,WE;UNTIL=20260114T235900Z",
            "EXDATE;TZID=Odd:20260106T100000", "BEGIN:VALARM", "DTSTART:20000101T000000", "END:VALARM", "END:VEVENT",
            "BEGIN:VEVENT", "UID:a", "RECURRENCE-ID;TZID=Odd:20260107T100000", "SUMMARY:Moved", "DTSTART;TZID=Odd:20260107T150000", "DTEND;TZID=Odd:20260107T160000", "END:VEVENT",
            "BEGIN:VEVENT", "UID:b", "SUMMARY:Holiday", "DTSTART;VALUE=DATE:20260106", "END:VEVENT", "BEGIN:VEVENT", "DTSTART:rubbish", "END:VEVENT", "END:VCALENDAR"])
        found = ics.read(text, datetime(2026, 1, 5), datetime(2026, 1, 31), tz.UTC)
        self.assertEqual(sorted((e.start, e.title) for e in found), [
            (datetime(2026, 1, 5, 8), "Standup, daily"), (datetime(2026, 1, 6), "Holiday"), (datetime(2026, 1, 7, 13), "Moved"),
            (datetime(2026, 1, 12, 8), "Standup, daily"), (datetime(2026, 1, 13, 8), "Standup, daily"), (datetime(2026, 1, 14, 8), "Standup, daily")])
        v = services.show_event(found, "", True, datetime(2026, 1, 5, 7, 50))
        self.assertEqual((v.label, v.value, v.detail), ("Standup, daily", "08:00", "In 10 min"))
        self.assertEqual(services.show_event(found, "timed", True, datetime(2026, 1, 6, 9)).label, "Moved")

    def test_obs_password(self):
        # The worked example from the obs-websocket documentation.
        self.assertEqual(obs.answer("supersecretpassword", "lM1GncleQOaCu9lT1yeUZhFYnqhsLLP1G5lAGo3ixaI=", "+IxH4CnCiqpX1rM9scsNynZzbOe4KhDeYcTNS3PDaeY="),
                         "1Ct943GAT+6YQUUX47Ia/ncufilbe6+oD6lY+5kaCu4=")

    def test_addresses(self):
        self.assertEqual([services.ha_address(x) for x in ("homeassistant.local", "https://ha.example.com/", "http://10.0.0.2:80", "ftp://x", "", "http://a:b")],
                         ["http://homeassistant.local:8123", "https://ha.example.com", "http://10.0.0.2:80", None, None, None])
        self.assertEqual(system.Pinger().latest("-f x")[1], "Bad address")

    def test_audio_from_pactl(self):
        streams = [{"index": 7, "corked": False, "mute": False, "volume": {"mono": {"value_percent": "45%"}},
                    "properties": {"application.name": "Google Chrome", "application.process.binary": "chrome", "application.process.id": "9"}}]
        device = [{"name": "s", "description": "Speakers", "mute": True, "volume": {}}]
        a = audio.Audio()
        with mock.patch.object(audio, "listing", lambda w: streams if w == "sink-inputs" else device), \
             mock.patch.object(audio, "pactl", return_value='{"default_sink_name": "s", "default_source_name": "s"}') as pactl:
            self.assertTrue(a.poll())
            self.assertEqual((a.find("")["volume"], a.find("chrome.exe")["name"], a.muted(False)), (45, "Google Chrome", True))
            a.apply("", "+")
            pactl.assert_any_call("set-sink-input-volume", "7", "55%")


class ObsServer(unittest.TestCase):
    def test_session(self):
        """Against a small WebSocket server that answers as OBS does."""
        import base64
        import hashlib
        server = socket.socket()
        server.bind(("127.0.0.1", 0))
        server.listen(1)
        asked = []

        def run():
            c, _ = server.accept()
            f = c.makefile("rb")
            key = None
            while (line := f.readline().strip()):
                if line.lower().startswith(b"sec-websocket-key:"):
                    key = line.split(b":")[1].strip()
            c.sendall(b"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: "
                      + base64.b64encode(hashlib.sha1(key + b"258EAFA5-E914-47DA-95CA-C5AB0DC85B11").digest()) + b"\r\n\r\n")

            def send(op, d):
                b = json.dumps({"op": op, "d": d}).encode()
                c.sendall(bytes([0x81, 126]) + struct.pack(">H", len(b)) + b)
            send(0, {"rpcVersion": 1, "authentication": {"salt": "s", "challenge": "c"}})
            while True:
                head = f.read(2)
                if len(head) < 2 or head[0] & 15 == 8:
                    return
                n = head[1] & 127
                n = struct.unpack(">H", f.read(2))[0] if n == 126 else n
                mask, data = f.read(4), f.read(n)
                m = json.loads(bytes(b ^ mask[i % 4] for i, b in enumerate(data)))
                if m["op"] == 1:
                    assert m["d"]["authentication"] == obs.answer("pw", "s", "c")
                    send(2, {})
                    continue
                q = m["d"]
                asked.append((q["requestType"], q["requestData"]))
                good = q["requestType"] != "GetReplayBufferStatus"
                send(7, {"requestId": q["requestId"], "requestStatus": {"result": good, "code": 100 if good else 604}, "responseData": {
                    "GetStreamStatus": {"outputActive": False, "outputDuration": 0}, "GetRecordStatus": {"outputActive": True, "outputPaused": False, "outputDuration": 65000},
                    "GetVirtualCamStatus": {"outputActive": False}, "GetCurrentProgramScene": {"currentProgramSceneName": "Live"},
                    "GetSceneList": {"scenes": [{"sceneName": "B"}, {"sceneName": "Live"}]}, "GetInputList": {"inputs": [{"inputName": "Mic"}]}, "GetInputMute": {"inputMuted": True}}.get(q["requestType"])})
        threading.Thread(target=run, daemon=True).start()
        c = config.Config(tempfile.mkdtemp())
        c.set(ObsHost="127.0.0.1:%d" % server.getsockname()[1])
        c.set_secret("obs", "pw")
        c.set_pages("Default", [page("One", T("obs", "mute|Mic"))])
        o = obs.Obs(c)
        o.start()
        until(lambda: o.status == "Connected" and o.inputs)
        self.assertEqual((o.scenes, o.inputs), (["Live", "B"], ["Mic"]))
        self.assertEqual([o.describe(a) for a in ("record", "scene|Live", "mute|Mic", "replay", "stream")],
                         [("REC 0:01:05", True), ("Showing", True), ("Muted", True), ("Buffer is off", False), ("Off air", False)])
        self.assertEqual(icons.muted("obs", True).key, icons.get("g:E74F").key)
        self.assertEqual(o.tap("t", "stream"), "Tap again to go live")
        self.assertNotIn(("ToggleStream", {}), asked)
        self.assertIsNone(o.tap("t", "stream"))
        self.assertIn(("ToggleStream", {}), asked)


if __name__ == "__main__":
    unittest.main()
