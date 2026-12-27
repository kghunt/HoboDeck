"""Alerts, their buttons and replies, smart tiles that act by themselves, and OBS's stream health."""
import unittest
from datetime import datetime, timedelta
from types import SimpleNamespace as Thing
from unittest import mock

from test_hobodeck import T, WithDeck, page, until

from hobodeck import alerts, config, discord, engine, extras, obs, push, tiles

import io
import os
import socket
import tempfile
import threading
import time
from contextlib import redirect_stderr, redirect_stdout


def rule(kind, arg="", *buttons, **more):
    return {**alerts.new_rule(kind, arg), "Sound": False, "Buttons": list(buttons), **more}


def note(channel, title, body, mention="", **where):
    return discord.place({"channel": channel, "title": title, "body": body, "mention": mention}, **where)


def reply(say):
    return {**T(), "Kind": "reply", "Arg": say}


class Rules(unittest.TestCase):
    def setUp(self):
        self.rang = []
        self.a = alerts.Alerts(sound=lambda: self.rang.append(1))

    def top(self):
        a = self.a.now()
        return a and a["title"] + "|" + a["text"]

    def clear(self):
        while self.a.now():
            self.a.dismiss(self.a.now()["key"])

    def test_calendar(self):
        now = datetime(2027, 1, 5, 9, 0)
        event = lambda title, m, all_day=False: Thing(title=title, start=now + timedelta(minutes=m), end=now + timedelta(minutes=m + 9), all_day=all_day)
        self.a.events = lambda: [event("Stand-up", 8), event("Holiday", 2, True), event("Over", -20)]
        r = [rule("calendar", "5", Sound=True)]
        self.a.check(r, now)
        self.assertIsNone(self.top())
        self.a.check(r, now + timedelta(minutes=3.5))
        self.assertEqual(self.top(), "Stand-up|Starts in 5 minutes, at 09:08")
        self.clear()
        self.a.check(r, now + timedelta(minutes=4))
        self.assertIsNone(self.top())
        self.assertEqual(self.rang, [1])

    def test_temperature(self):
        t = [95]
        self.a.cpu = lambda: t[0]
        r = [rule("ctemp", "90", Label="Hot!")]
        at = lambda s, c: (t.__setitem__(0, c), self.a.check(r, clock=s))
        at(0, 95)
        self.assertIsNone(self.top())
        at(11, 95)
        self.assertEqual(self.top(), "Hot!|95 C, and your limit is 90 C")
        self.clear()
        for s, c in ((400, 95), (401, 88), (402, 95), (420, 95)):     # 88 is not cool enough to start again
            at(s, c)
        self.assertIsNone(self.top())
        for s, c in ((430, 60), (440, 95), (452, 95)):
            at(s, c)
        self.assertTrue(self.top())
        self.clear()
        at(900, None)
        self.assertIsNone(self.top())

    def test_when(self):
        on = [True]
        self.a.holds = lambda arg: on[0]
        r = [rule("when", "game|")]
        for s in range(8):
            self.a.check(r, clock=s)
        self.assertIsNone(self.top())
        for s, yes in ((9, False), (10, True), (12, True)):
            on[0] = yes
            self.a.check(r, clock=s)
        self.assertEqual(self.top(), "A game is being played|")

    def test_stream(self):
        v = [None]
        self.a.stream = lambda: v[0]
        r = [rule("obs")]
        self.a.check(r, clock=0)
        v[0] = extras.TileView("Dropping", "4% lost: internet", lit=True)
        self.a.check(r, clock=1)
        self.assertIsNone(self.top())
        self.a.check(r, clock=7)
        self.assertEqual(self.top(), "Stream: Dropping|4% lost: internet")

    def test_which_messages(self):
        def told(arg, n):
            self.clear()
            self.a.message([rule("dm", arg)], n)
            return self.top()
        there = {"room": "general", "server": "Team chat", "direct": False}
        plain, you, all_ = (note("9", "Sam (#general, Text)", "on?", m, **there) for m in ("", "you", "everyone"))
        direct = note("8", "Jo", "hi", room="", direct=True)
        self.assertEqual(told("", plain), "Sam|Team chat #general: on?")
        self.assertEqual(told("", you), "Sam mentioned you|Team chat #general: on?")
        self.assertEqual(told("hide", all_), "Sam mentioned everyone|Team chat #general")
        self.assertEqual(told("", note("1", "Sam (#off-topic, Text)", "x")), "Sam|#off-topic: x")
        for which, wanted in (("", "YYYY"), ("mentions", "NYYY"), ("only", "NYYN"), ("dms", "NNNY")):
            for hide in (True, False):
                arg = alerts.message_setting(which, hide, "")
                self.assertEqual("".join("Y" if told(arg, n) else "N" for n in (plain, you, all_, direct)), wanted)
                self.assertEqual((alerts.which_of(arg), alerts.hides(arg)), (which, hide))
        for names in ("team", "#General", "@sam", "x, Sam"):
            arg = alerts.message_setting("mentions", False, names)
            self.assertEqual((bool(told(arg, you)), told(arg, direct)), (True, None))

    def test_what_discord_sends(self):
        d, heard, sent = discord.Discord(config.Config(tempfile.mkdtemp())), [], []
        d.notified, d._send, d.self_id = heard.append, lambda cmd, args, **more: sent.append((cmd, args)), "99"
        said = lambda channel, **m: d._handle("DISPATCH", "NOTIFICATION_CREATE", {"channel_id": channel, "title": "Sam (#general)", "body": "on?", "message": {"mentions": [], "mention_roles": [], "mention_everyone": False, **m}})
        said("5")
        self.assertEqual((heard, sent), ([], [("GET_CHANNEL", {"channel_id": "5"})]))
        d._handle("GET_CHANNEL", None, {"id": "5", "guild_id": "7", "name": "general", "type": 0})
        self.assertEqual((heard, sent[-1]), ([], ("GET_GUILD", {"guild_id": "7"})))
        d._handle("GET_GUILD", None, {"id": "7", "name": "Team chat"})
        said("5", mentions=["98", "99"])
        said("5", mentions=[{"id": "99"}])
        said("5", mention_roles=["3"])
        self.assertEqual([(n["title"], n["server"], n["room"], n["mention"]) for n in heard], [("Sam", "Team chat", "general", m) for m in ("", "you", "you", "a role")])
        self.assertEqual(len(sent), 2)       # asked for only once
        said("6")
        d._handle("GET_CHANNEL", "ERROR", {"code": 4005, "message": "no"})
        self.assertEqual((heard[-1]["server"], heard[-1]["room"], heard[-1]["direct"]), ("", "general", False))

    def test_messages(self):
        r = [rule("dm", "", reply("gaming brb"), {**T("open", "https://example.com"), "Label": "Open\tlink"})]
        for who, title, text in (("1", "Sam", "are you on?"), ("2", "Jo", "hi"), ("1", "Sam", "hello??")):
            self.a.message(r, note(who, title, text))
        self.assertEqual(alerts.line(self.a.now()).split("\t", 2)[2], "0\tSam\thello??\tgaming brb\tOpenlink")
        self.a.dismiss(self.a.now()["key"])
        self.assertEqual(self.top(), "Jo|hi")
        self.a.dismiss(self.a.now()["key"])
        self.assertIsNone(self.top())       # Sam's second took the place of the first
        r[0]["Arg"] = "hide"
        self.a.message(r, note("1", "Sam", "secret"))
        self.assertEqual(self.top(), "Sam|")
        r[0].update(Arg="", Buttons=[reply("x" * 90)] * 3)
        self.a.message(r, note("1", "W" * 300, "w" * 300))
        self.assertLess(len(alerts.line(self.a.now())), 255)
        with mock.patch.object(alerts.time, "monotonic", return_value=time.monotonic() + 50):
            self.assertIsNone(self.a.now())     # goes by itself

    def test_settings(self):
        folder = tempfile.mkdtemp()
        c = config.Config(folder)
        c.set_alerts([rule("dm", "", reply("brb"), T("mute"), T("cpu"), {"Kind": "nonsense"}, None), {"Kind": "nonsense"}, rule("ctemp", "many", Colour=77)])
        c.flush()
        got = config.Config(folder)["Alerts"]
        self.assertEqual([(r["Kind"], [b["Kind"] for b in r["Buttons"]]) for r in got], [("dm", ["reply", "mute"]), ("ctemp", [])])
        self.assertEqual((got[0]["Buttons"][0]["Arg"], got[1]["Colour"], alerts.title(got[1])), ("brb", 3, "CPU over 90 C"))
        # As the Windows app saves them, with things this one does not have.
        r = alerts.normalise({"Id": "ab", "Kind": "calendar", "Arg": "10", "Label": None, "Colour": 2, "On": False, "Sound": True, "Buttons": None})
        self.assertEqual((alerts.title(r), r["On"], r["Colour"], r["Label"]), ("Event in 10 minutes", False, 2, ""))


class ByThemselves(unittest.TestCase):
    def test_look(self):
        s = alerts.SelfActing()
        look = lambda yes, at: s.look("a", yes, at)[0]
        self.assertEqual([look(True, 0), look(False, 2), look(False, 4.5), look(True, 4.8)], [None] * 4)    # settling
        self.assertEqual([look(False, 6), look(False, 7.1), look(False, 8)], [None, False, None])
        ran, stopped = 0, False
        for i in range(40):
            yes, stop = s.look("a", i % 4 < 2, 10 + i)
            ran += yes is not None
            stopped |= stop
        self.assertEqual((ran, stopped), (5, True))
        s.keep(set())
        self.assertIsNone(look(True, 90))

    def test_what(self):
        self.assertFalse(alerts.alone(T("obs", "stream")))
        self.assertFalse(alerts.alone(T("steam", "close|1|X")))
        self.assertTrue(alerts.alone(T("obs", "buffer")) and alerts.switches(T("obs", "buffer")))
        self.assertFalse(alerts.switches(T("obs", "replay")) or alerts.switches(T("ha", "scene.x")))
        t = tiles.normalise_tile({**T("smart", "app|x"), "Auto": True, "Sub": [T("mute"), {**T("mic"), "Flip": True}]})
        self.assertEqual((t["Auto"], t["Sub"][0]["Flip"], t["Sub"][1]["Flip"]), (True, False, True))
        self.assertFalse(tiles.normalise_tile({**t, "Kind": "cpu"})["Auto"])
        self.assertEqual(len(tiles.self_acting([tiles.normalise_page(page("A", t))])), 1)


class Health(unittest.TestCase):
    def test_judge(self):
        def sample(**more):
            return {"at": 0, "record": False, "stream": True, "reconnecting": False, "bytes": 0, "lost": 0, "sent": 0, "congestion": 0, "lagged": 0, "drawn": 0,
                    "skipped": 0, "encoded": 0, "fps": 60, "disk": 100, **more}
        last = dict(at=10, bytes=7.5e6, sent=600, drawn=600, encoded=600)
        says = lambda arg="", **more: (lambda v: (v.value, v.detail, v.lit))(obs.judge(sample(), sample(**{**last, **more}), arg))
        self.assertEqual(says(), ("Good", "6.0 Mb/s, 60 fps", False))
        self.assertEqual(says(lost=24), ("Dropping", "4% lost: internet", True))
        self.assertEqual(says(skipped=60), ("Overload", "Encoder too slow", True))
        self.assertEqual(says(lagged=60)[0], "Lagging")
        self.assertEqual(says(reconnecting=True), ("Offline", "Reconnecting", True))
        self.assertEqual(says("dropped", lost=24), ("4.0%", "24 frames lost", True))
        self.assertEqual(says("bitrate"), ("6.0", "Mb/s", False))
        self.assertEqual(says("fps", lagged=6), ("60", "1.0% missed", True))
        self.assertEqual(says("disk", disk=3.21), ("3.2 GB", "Free", True))
        self.assertEqual(says(stream=False), ("Off air", "", False))
        self.assertEqual(says(stream=False, record=True, disk=1)[0], "Disk full")


class OnTheDeck(WithDeck):
    demo = True

    def alert(self):
        a = self.deck.shown.get("alert")
        return a and a["title"]

    def test_buttons(self):
        self.config.set_alerts([rule("countdown", "", T("page", "go|B"), reply("x"), T("obs", "record"))])
        self.config.set_pages("Default", [page("A", T("cpu")), page("B", T("mic"))])
        self.begin()
        self.engine.show_page(self.deck.id, 0)
        done = lambda: self.engine.alerts.countdown_done(self.config["Alerts"], "Tea")
        done()
        until(lambda: self.alert() == "Tea")
        self.assertEqual((self.deck.shown["alert"]["text"], self.deck.shown["alert"]["buttons"]), ("Time is up", ["B", "x", "Record"]))
        self.deck.touch("alert:zz")
        self.deck.touch(self.deck.shown["alert"]["id"], "1")
        until(lambda: self.deck.shown["tab"] == "B" and not self.alert())
        done()
        until(self.alert)
        self.deck.touch(self.deck.shown["alert"]["id"], "p")
        until(lambda: not self.alert())
        done()
        until(self.alert)
        self.deck.touch(self.deck.shown["alert"]["id"], "2")
        until(lambda: self.alert() == "That did not work")
        self.assertEqual(self.deck.shown["alert"]["text"], "This alert is only a test, so there is no chat to reply in")
        self.assertEqual(self.deck.problems, [])

    def push(self, *args):
        """What a program sees: the exit code and what is printed."""
        out, err = io.StringIO(), io.StringIO()
        with redirect_stdout(out), redirect_stderr(err):
            code = push.run(["hobodeck", "--alert", *args], self.engine.pushed.where)
        return code, out.getvalue().strip(), err.getvalue().split("\n")[0]

    def test_from_a_program(self):
        folder = tempfile.mkdtemp()
        with mock.patch.dict("os.environ", XDG_RUNTIME_DIR=folder):
            self.begin(page("A", T("cpu")))
        self.engine.pushed.start()      # the demo leaves it off
        self.assertEqual(os.stat(self.engine.pushed.where).st_mode & 0o777, 0o600)
        self.assertEqual(self.push("Backup finished", "12 GB", "--colour", "Green", "--no-flash"), (0, "", ""))
        until(lambda: self.alert() == "Backup finished")
        shown = self.deck.shown["alert"]
        self.assertEqual((shown["text"], shown["colour"], shown["steady"], shown["buttons"]), ("12 GB", 2, True, []))
        self.push("Backup finished", "again")       # takes the place of the first
        self.assertEqual(len(self.engine.alerts.showing), 1)
        until(lambda: self.alert() and self.deck.shown["alert"]["text"] == "again")
        self.deck.touch(self.deck.shown["alert"]["id"], "p")
        until(lambda: not self.engine.alerts.now())
        # One that waits for an answer.
        for press, answer in (("2", "No = later"), ("p", "")):
            got = []
            t = threading.Thread(target=lambda: got.append(self.push("Restart?", "--button", "Yes", "--button", "No = later", "--wait", "--seconds", "30")))
            t.start()
            until(lambda: self.alert() == "Restart?")
            self.assertEqual((self.deck.shown["alert"]["buttons"], self.deck.shown["alert"]["steady"]), (["Yes", "No = later"], False))
            self.deck.touch(self.deck.shown["alert"]["id"], press)
            t.join(5)
            self.assertEqual(got, [(0, answer, "")])
            until(lambda: not self.alert())
        for args, words in (((), "It needs a title."), (("a", "b", "c"), "Put quotes round the title and round the text."), (("a", "--colour", "pink"), "The colours are blue, orange, green, red, purple, teal."),
                            (("a", "--run", "x"), "There is no option --run."), (("a", "--seconds"), "--seconds needs a value after it.")):
            self.assertEqual(self.push(*args), (2, "", words))
        for sent in (b"\n", b"[]\n", b'{"Title": 5}\n', b"\xff\n", b"x" * 20000):
            with socket.socket(socket.AF_UNIX) as s:
                s.settimeout(5)
                s.connect(self.engine.pushed.where)
                try:
                    s.sendall(sent)
                    self.assertTrue(s.recv(99).startswith(b"no\t"))
                except OSError:
                    pass
        odd = push.rule({"Title": "x", "Colour": True, "Buttons": [None, "a=https://example.com/?b=c", "b=file:///etc/passwd", "=https://example.com", "d"]})
        self.assertEqual([(b["Kind"], b["Label"], b["Arg"]) for b in odd["Buttons"]],
                         [("webhook", "a", "https://example.com/?b=c"), ("answer", "b=file:///etc/passwd", ""), ("answer", "=https://example.com", "")])
        self.engine.pushed.stop()
        self.assertEqual(self.push("x"), (1, "", "HoboDeck is not running."))

    def test_program_and_old_firmware(self):
        self.deck.version = 21
        with mock.patch.dict("os.environ", XDG_RUNTIME_DIR=tempfile.mkdtemp()):
            self.begin(page("A", T("cpu")))
        self.engine.pushed.start()
        self.assertEqual(self.push("x"), (1, "", "The deck needs newer firmware."))

    def test_old_firmware(self):
        self.deck.version = 21
        self.begin(page("A", T("cpu")))
        self.engine.alerts.note("Hello", "", 60)
        frames = self.deck.frames
        until(lambda: self.deck.frames > frames)
        self.assertIsNone(self.alert())

    def test_countdown_off_screen(self):
        self.config.set_alerts([rule("countdown")])
        self.begin(page("A", T("cpu")))
        self.engine.extras.tap("p9s5", T("countdown", "1", "Egg"))
        until(lambda: self.alert() == "Egg")

    def test_by_itself(self):
        smart = {**T("smart", "dmic|"), "Auto": True, "Sub": [T("page", "go|B"), T("whisper")]}
        self.config.set_pages("Default", [page("A", smart), page("B", T("cpu"))])
        self.config.set_discord_in("Default", False)
        self.engine.demo_whisper = True
        with mock.patch.object(alerts, "SETTLE", 0.5):
            self.begin()
            self.engine.show_page(self.deck.id, 0)
            time.sleep(2.5)
            self.assertEqual((self.deck.shown["tab"], self.engine.demo_whisper), ("A", True))      # nothing at the start
            self.engine.demo_muted = True
            until(lambda: self.deck.shown["tab"] == "B")
            self.engine.demo_muted = False
            until(lambda: not self.engine.demo_whisper)
            self.engine.demo_muted = True
            time.sleep(2.5)
            self.engine.demo_muted = False
            time.sleep(2.5)
            self.assertFalse(self.engine.demo_whisper)     # it was off already, so it was left


class Replies(unittest.TestCase):
    def send(self, opened=True, front=("game", "chat", "chat"), window="chat", brings=True):
        did, seen = [], list(front)
        windows = Thing(front_window=lambda: seen.pop(0), find_window=lambda *n: window, bring=lambda w: did.append("bring " + w) or brings)
        keys = Thing(type_text=lambda t: did.append("type " + t), send=lambda k: did.append(k))
        with mock.patch.object(alerts.time, "sleep"):
            return alerts.reply(Thing(open_channel=lambda c: opened), windows, keys, "5", " gaming\n brb "), did

    def test_reply(self):
        self.assertEqual(self.send(), (None, ["bring chat", "type gaming brb", "Enter", "bring game"]))
        self.assertEqual(self.send(opened=False), ("Discord did not open the chat", []))
        self.assertEqual(self.send(window=None)[1], [])
        self.assertEqual(self.send(brings=False)[1], ["bring chat"])
        self.assertEqual(self.send(front=("game", "game")), ("Another window got in the way", ["bring chat"]))
        self.assertEqual(self.send(front=("game", "chat", "game")), ("It was typed but not sent", ["bring chat", "type gaming brb"]))


if __name__ == "__main__":
    unittest.main()
