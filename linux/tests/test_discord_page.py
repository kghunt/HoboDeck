"""The Discord page as a page of its own: kept, hidden, trimmed, and with one square of the user's."""
import json
import os
import sys
import tempfile
import time
import unittest
from unittest import mock

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
from test_hobodeck import FakeDiscord, T, WithDeck, page, until

from hobodeck import alerts, config, deck, engine, icons, tiles

SCOPES = ["rpc", "rpc.voice.read", "rpc.voice.write"]


class Kept(unittest.TestCase):
    def setUp(self):
        self.folder = tempfile.mkdtemp()
        self.c = config.Config(self.folder)
        self.c.set_pages("Default", [page("A", T("clock")), page("B")])

    def names(self, c=None):
        return [p["Name"] for p in (c or self.c).pages_copy("Default")]

    def test_it_comes_with_discord_and_stays(self):
        self.assertEqual(self.names(), ["A", "B"])
        self.c.set(ClientId="1")
        self.assertEqual((self.names(), self.c.discord_in("Default")), (["Discord", "A", "B"], True))
        self.c.set(ClientId="2")
        self.assertEqual(self.names(), ["Discord", "A", "B"])
        self.c.set_pages("Default", [p for p in self.c.pages_copy("Default") if not p["Discord"]])
        self.assertEqual(self.names(), ["Discord", "A", "B"])
        self.c.set_pages("Default", self.c.pages_copy("Default") + [tiles.discord_page()])
        self.assertEqual(self.names(), ["Discord", "A", "B"])

    def test_what_is_kept(self):
        self.c.set(ClientId="1")
        d, a, b = self.c.pages_copy("Default")
        tiles.show(d, "mic", False)
        tiles.show(d, "music", False)
        d["Name"], d["Tiles"][0], d["Tiles"][5] = "Other", T("cpu"), T("clock")
        self.c.set_pages("Default", [a, d, b])
        self.c.flush()
        c = config.Config(self.folder)
        d = c.pages_copy("Default")[1]
        self.assertEqual((self.names(c), d["Without"], tiles.shows(d, "mic"), tiles.shows(d, "whisper")), (["A", "Discord", "B"], "mic,music", False, True))
        self.assertEqual([t["Kind"] for t in d["Tiles"]], [""] * 5 + ["clock"])
        c.set_discord_in("Default", False)
        self.assertEqual(([p["Name"] for _, p in c.pages_of(None)], self.names(c), c.discord_in("Default")), (["A", "B"], ["A", "Discord", "B"], False))
        self.assertEqual((c.place_of("Default", 2), c.place_of("Default", 3)), (2, None))

    def test_from_the_version_before(self):
        for on in (True, False):
            with open(os.path.join(self.folder, "hobodeck.json"), "w", encoding="utf-8") as f:
                json.dump({"ClientId": "1", "Profiles": [{"Name": "Default", "Discord": on}], "Pages": [{"Name": "Old", "Profile": "Default", "Tiles": [{"Kind": "clock"}]}]}, f)
            c = config.Config(self.folder)
            self.assertEqual((self.names(c), c.discord_in("Default")), (["Discord", "Old"], on))

    def test_another_deck(self):
        self.c.set(ClientId="1")
        for deck in ("one", "two"):
            self.c.use_deck(["CYDDECK", "25", deck, "1", "1", "100", "0"])
        self.assertEqual([p["Name"] for _, p in self.c.pages_of("two")], ["Discord", "A", "B"])
        d = self.c.pages_copy(self.c.profile_of("one"))[0]
        d["Tiles"][5] = T("cpu")
        self.assertEqual(self.c.send_page(d, "two"), "Discord")
        self.assertEqual([p["Tiles"][5]["Kind"] for _, p in self.c.pages_of("two")], ["cpu", "", ""])

    def test_squares(self):
        b = engine.call_buttons
        self.assertEqual(b(1, True, True, True, True), (4, 3, 2, None))
        self.assertEqual(b(1, False, True, True, True), (5, 4, 3, None))
        self.assertEqual(b(1, False, True, True, True, True), (4, 3, 2, None))
        self.assertEqual(b(1, True, True, True, True, True), (3, 2, 1, 4))
        self.assertEqual(b(4, True, True, True, True, True), (None, None, None, 4))
        self.assertEqual(b(5, True, True, True, True, True), (None,) * 4)

    def test_the_tile(self):
        t = T("dcall", "leave")
        self.assertEqual((tiles.label(t), icons.usual(t), T("dcall")["Arg"]), ("Leave call", "g:E711", "stream"))
        self.assertEqual([alerts.alone(T("dcall", a)) for a, _, _ in tiles.DCALL], [False, False, False, True, False])


class Pretend(WithDeck):
    demo = True

    def test_submenu(self):
        self.config.set(ClientId="1")
        d = self.config.pages_copy("Default")[0]
        d["Tiles"][5] = {**T("submenu", "page"), "Sub": tiles.call_tiles()}
        self.config.set_pages("Default", [d])
        self.begin()
        until(lambda: self.deck.shown["mode"] == "D" and self.tile(5).get("id") == "p0s5")
        self.deck.touch("p0s5")
        until(lambda: self.deck.shown["mode"] == "C" and self.tile(2).get("label") == "Stream")
        self.assertEqual([self.tile(s)["label"] for s in range(5)], ["Mic", "Whisper", "Stream", "Deafen", "Leave call"])
        self.deck.touch("p0s5k2")
        until(lambda: self.tile(2)["detail"] == "On")
        self.deck.touch("p0s5")
        until(lambda: self.deck.shown["mode"] == "D")


    def test_it_is_not_redrawn_for_nothing(self):
        self.config.set(ClientId="1")
        d = self.config.pages_copy("Default")[0]
        d["Tiles"][5] = {**T("submenu", "page"), "Sub": tiles.call_tiles()}
        self.config.set_pages("Default", [d])
        self.begin()
        until(lambda: self.deck.shown["mode"] == "D")
        time.sleep(1.5)
        was = self.deck.frames
        time.sleep(3.5)
        self.assertEqual(self.deck.frames, was)
        self.deck.touch("p0s5")     # but a touch is always answered
        until(lambda: self.deck.shown["mode"] == "C")

    def test_when_it_is_sent(self):
        d = deck.Deck(None, "x")
        page_ = lambda speaking, detail, *more: ["CFG", "BEGIN\tCall\t\t0\tDiscord\tD\t\t", "U\t1\tBob\t50\t0\t%d" % speaking, "K\t5\tp0s5\t" + detail, "END", *more]
        self.assertEqual(d.due(page_(0, "a"), True, 100), page_(0, "a"))
        self.assertEqual(d.due(page_(1, "a"), True, 200), [])
        self.assertEqual(d.due(page_(0, "a", "OFF"), True, 200), ["OFF"])
        self.assertEqual(d.due(page_(0, "b"), True, 200), page_(0, "b"))
        self.assertEqual(d.due(page_(0, "c"), True, 202), [])          # a reading that is always changing
        self.assertEqual(d.due(page_(0, "c"), True, 206), page_(0, "c"))
        self.assertEqual(d.due(page_(0, "c"), False, 206), page_(0, "c"))


class CallDiscord(FakeDiscord):
    """Also signs in with the wider permission, and answers the stream and camera."""
    wide = True

    def send(self, cmd, data, evt=None):
        if cmd == "AUTHENTICATE":
            data = {**data, "scopes": SCOPES + (["rpc.screenshare.read", "rpc.screenshare.write", "rpc.video.read", "rpc.video.write"] if self.wide else [])}
        super().send(cmd, data, evt)

    def says(self, cmd):
        return [m["args"] for m in self.got if m.get("cmd") == cmd]


class Real(WithDeck):
    def join(self, wide):
        run = tempfile.mkdtemp()
        os.mkdir(run + "/snap.discord")
        CallDiscord.wide = wide
        fake = CallDiscord(run + "/snap.discord/discord-ipc-0")
        self.config.set(ClientId="123456789012345678")
        d = self.config.pages_copy("Default")[0]
        d["Tiles"][5] = T("dcall", "stream")
        self.config.set_pages("Default", [d])
        self.config.set_secret("discord-access", "token")
        env = mock.patch.dict(os.environ, XDG_RUNTIME_DIR=run)
        env.start()
        self.addCleanup(env.stop)
        self.begin()
        until(lambda: len(self.deck.shown["people"]) == 2)
        return fake

    def test_stream_deafen_and_leave(self):
        fake = self.join(True)
        until(lambda: self.tile(5).get("detail") == "Off")
        self.deck.touch("p0s5")
        until(lambda: fake.says("TOGGLE_SCREENSHARE") == [{}])
        fake.send("DISPATCH", {"active": True}, "SCREENSHARE_STATE_UPDATE")
        until(lambda: self.tile(5)["detail"] == "On")
        self.assertTrue(any(m.get("cmd") == "SUBSCRIBE" and m.get("evt") == "VIDEO_STATE_UPDATE" for m in fake.got))
        fake.send("DISPATCH", {"active": True}, "VIDEO_STATE_UPDATE")
        until(lambda: self.engine._call_on("camera"))
        self.engine._tap_call("deafen")
        until(lambda: {"deaf": True} in fake.says("SET_VOICE_SETTINGS"))
        self.assertEqual(self.engine._tap_call("game"), None)     # one is going, so it stops that
        self.engine._tap_call("leave")
        until(lambda: fake.says("SELECT_VOICE_CHANNEL") == [{"channel_id": None}])

    def test_the_game_goes_first(self):
        fake = self.join(True)
        self.assertEqual(self.engine._tap_call("game"), "No game")
        g = self.engine.games
        g.current, g.streams = {"name": "G", "exe": "g", "volume": 50, "muted": False}, [{"pid": 4321}]
        self.assertIsNone(self.engine._tap_call("stream"))
        until(lambda: fake.says("TOGGLE_SCREENSHARE") == [{"pid": 4321}])
        self.engine.discord.streaming = True
        self.engine._tap_call("stream")
        until(lambda: fake.says("TOGGLE_SCREENSHARE")[1:] == [{}])

    def test_being_turned_down(self):
        fake = self.join(True)
        d = self.engine.discord
        with mock.patch.object(d, "_send", lambda cmd, args, **more: d._handle(cmd, "ERROR", {"code": 4006, "message": "no"})):
            self.assertEqual(self.engine._tap_call("camera"), "Discord said no")
        self.assertEqual(fake.says("TOGGLE_VIDEO"), [])

    def test_it_asks_first(self):
        fake = self.join(False)
        until(lambda: self.tile(5).get("detail") == "Tap to allow")
        with mock.patch.object(self.engine.discord, "reauthorise") as ask, mock.patch.object(self.engine, "_show_discord"):
            self.assertEqual(self.engine._tap_call("stream"), "Allow in Discord")
        ask.assert_called_once()
        self.assertEqual(fake.says("TOGGLE_SCREENSHARE"), [])
        self.assertTrue(self.engine.discord.wants_call())


if __name__ == "__main__":
    unittest.main()
