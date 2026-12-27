"""What a deck is told to do while there is no PC."""
import base64
import datetime
import os
import sys
import time
import unittest
import zoneinfo

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
from test_hobodeck import T, WithDeck, page, until

from hobodeck import offline

BOXES = [{"Kind": "wled", "Id": "wled:1", "Name": "Shelf", "Address": "192.168.1.50", "Cert": ""}, {"Kind": "elgato", "Id": "elgato:2", "Name": "Key", "Address": "192.168.1.51:9123", "Cert": ""},
         {"Kind": "hue", "Id": "hue:3", "Name": "Hue", "Address": "192.168.1.52", "Cert": ""}]


def find(i):
    return next((b for b in BOXES if b["Id"] == i), None)


def L(kind, arg="", label=""):
    return (offline.line(2, {**T(kind, arg), "Label": label, "Icon": "", "Colour": 0}, find) or "no").replace("\t", "|")


class Lines(unittest.TestCase):
    def test_tiles(self):
        self.assertEqual(L("clock"), "OFFT|2|c|Time|0|||||")
        self.assertEqual(L("clock", "12h", "Now"), "OFFT|2|c|Now|0||12h|||")
        self.assertEqual(L("date", "", "Day"), "OFFT|2|d|Day|0|||||")
        self.assertEqual(L("light", "wled:1/0|level|Shelf"), "OFFT|2|w|Shelf|0||level|192.168.1.50||")
        self.assertEqual(L("light", "elgato:2/0|50|Key"), "OFFT|2|e|Key 50%|0||50|192.168.1.51:9123||")
        self.assertEqual([L("light", "hue:3/g1||Room"), L("light", "wled:9/0||Gone"), L("cpu"), L("web", "http://x/y")], ["no"] * 4)

    def test_webhooks(self):
        body = '{"a": "\u00e9"}'
        self.assertEqual(L("webhook", "POST http://homeassistant.local:8123/api/webhook/abc?x=1\n\n" + body, "Go"),
                         "OFFT|2|r|Go|0||POST|homeassistant.local:8123|/api/webhook/abc?x=1|" + base64.b64encode(body.encode()).decode())
        self.assertEqual(L("webhook", "GET http://10.0.0.2/on\n\nbody", "Go"), "OFFT|2|r|Go|0||GET|10.0.0.2|/on|")
        self.assertEqual(L("webhook", "http://h/x\nContent-Type: application/json\n\n{}", "Go"), "OFFT|2|r|Go|0||POST|h|/x|e30=")
        for no in ("https://h/x", "http://h/x\nAuthorization: Bearer secret", "http://h/x\nContent-Type: text/xml\n\n<a/>", "http://me:pw@h/x", "http://h/" + "x" * 130, "http://h/x\n\n" + "x" * 130, "",
                   "http://[::1]/x"):
            self.assertEqual(L("webhook", no, "Go"), "no", no)

    def test_summer_time(self):
        def z(name, *when):
            tz = zoneinfo.ZoneInfo(name)
            a, change, b = offline.zone(int(datetime.datetime(*when, tzinfo=datetime.timezone.utc).timestamp()), lambda t: int(datetime.datetime.fromtimestamp(t, tz).utcoffset().total_seconds()))
            return a, datetime.datetime.fromtimestamp(change, datetime.timezone.utc).strftime("%Y-%m-%d %H:%M") if change else None, b
        self.assertEqual(z("Europe/London", 2026, 12, 27, 18, 7, 13), (0, "2027-03-28 01:00", 3600))
        self.assertEqual(z("Europe/London", 2027, 7, 1), (3600, "2027-10-31 01:00", 0))
        self.assertEqual(z("America/New_York", 2026, 12, 27, 18, 7, 13), (-18000, "2027-03-14 07:00", -14400))
        self.assertEqual(z("Asia/Kolkata", 2026, 12, 27), (19800, None, 19800))
        self.assertEqual(offline.head(False, True), "OFF\t0")

    def test_says(self):
        p = {"Tiles": [T("clock"), T("cpu"), T("light", "wled:1/0||Shelf"), T()]}
        self.assertEqual(offline.says("clock", 24, True, None, find), "Needs firmware 25 on the deck.")
        self.assertEqual(offline.says("go|x", 25, False, p, find), "2 of 3 tiles on that page work without the PC. Lights and webhooks need the deck to be set up for Wi-Fi.")
        self.assertEqual(offline.says("go|x", 25, True, p, find), "2 of 3 tiles on that page work without the PC.")
        self.assertIn("None of", offline.says("go|x", 25, True, {"Tiles": [T("cpu")]}, find))


class Telling(WithDeck):
    def test_deck(self):
        self.deck.version = 25
        self.config.set(LightBoxes=BOXES[2:])
        self.begin(page("One", T("cpu")), page("Night", T("clock"), T("cpu"), T("date")))
        until(lambda: self.deck.offline is not None)
        self.assertEqual(self.deck.offline, {"head": ["0"], "tiles": []})
        self.config.change_screen(self.deck.id, Offline="go|Night")
        self.engine.decks.refresh()
        until(lambda: self.deck.offline["head"][0] == "1")
        head, tiles = self.deck.offline["head"], self.deck.offline["tiles"]
        self.assertEqual((len(head), head[1], [(t[0], t[1]) for t in tiles]), (6, "1", [("0", "c"), ("2", "d")]))
        self.assertLess(abs(int(head[2]) - time.time()), 5)
        self.assertEqual(int(head[3]), time.localtime().tm_gmtoff)
        frames, times = self.deck.frames, self.deck.offline_times
        self.engine.decks.refresh()
        until(lambda: self.deck.frames > frames)
        time.sleep(0.2)
        self.assertEqual(self.deck.offline_times, times)      # only when something has changed
        self.config.change_screen(self.deck.id, Offline="go|Gone")
        self.engine.decks.refresh()
        until(lambda: self.deck.offline["tiles"] == [] and self.deck.offline["head"][0] == "1")

    def test_older_deck(self):
        self.begin(page("One", T("clock")))
        until(lambda: self.deck.frames)
        self.assertIsNone(self.deck.offline)


if __name__ == "__main__":
    unittest.main()
