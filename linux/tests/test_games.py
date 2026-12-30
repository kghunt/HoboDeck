"""Game servers, the frame rate, what games say of themselves, Epic games through Heroic, and recording keys."""
import json
import os
import socket
import struct
import subprocess
import tempfile
import threading
import time
import unittest
from unittest import mock

from test_hobodeck import T, WithDeck, page, until

from hobodeck import config, epic, extras, fps, gamedata, icons, keys, recorder, servers, steam, tiles
from hobodeck.util import Trouble


def answer(name, map_, folder, on, most):
    return b"\xff\xff\xff\xffI\x11" + b"".join(s.encode() + b"\0" for s in (name, map_, folder, "Game")) + bytes([0, 0, on, most, 0])


def server(test, reply):
    """A game server on this PC: reply(what it was sent, how many times it has been asked) gives what it says."""
    udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    udp.bind(("127.0.0.1", 0))
    test.addCleanup(udp.close)

    def run():
        n = 0
        while True:
            try:
                q, who = udp.recvfrom(999)
            except OSError:
                return
            n += 1
            got = reply(q, n)
            if got:
                udp.sendto(got, who)
    threading.Thread(target=run, daemon=True).start()
    return "127.0.0.1:%d" % udp.getsockname()[1]


class Servers(unittest.TestCase):
    def test_settings(self):
        self.assertEqual(servers.split("play.example.com"), ("play.example.com", 27015))
        for s in ("", "a b", "1.2.3.4:0", "1.2.3.4:99999", "x/y", "1.2.3.4:1|x", "-a", "steam://x"):
            self.assertIsNone(servers.split(s), s)
        self.assertEqual((servers.typed("1.1.1.1:2", "1.1.1.1:2|One"), servers.typed("1.1.1.1:3|", "1.1.1.1:2|One")), ("1.1.1.1:2|One", "1.1.1.1:3"))
        self.assertEqual([servers.default_label(a) for a in ("", "a:1", "a:1|N")], ["Game server", "a:1", "N"])
        self.assertEqual(servers.clean("\u2465\ufe31 THE CIRCLE #6\ufe31WARFARE \u2605"), "6 THE CIRCLE #6 WARFARE")

    def test_remembered(self):
        k = servers.read('"Filters"\n{\n"favorites"\n{\n"1"\n{\n"name" "One | \\"A\\" \u2605"\n"address" "1.1.1.1:2"\n"LastPlayed" "5"\n}\n}\n"history"\n{\n"1"\n{\n"name" "Two"\n"address" "2.2.2.2:2"\n'
                         '"LastPlayed" "9"\n}\n"2"\n{\n"name" "One"\n"address" "1.1.1.1:2"\n"LastPlayed" "7"\n}\n"3"\n{\n"name" "bad"\n"address" "nope!"\n}\n}\n}')
        self.assertEqual([(s["name"], s["favourite"], s["played"]) for s in k], [("Two", False, 9), ('One "A"', True, 7)])

    def test_maps(self):
        m = lambda m, f: servers.map_name({"map": m, "folder": f})
        self.assertEqual([m("chernarusplus", "dayz"), m("Kursk_N", "hlldir"), m("StMarie", "hlldir"), m("DEV_R", "hlldir"), m("workshop/123/de_dust2", "csgo"), m("CT", "hlldir")],
                         ["Chernarus", "Kursk (night)", "St Marie", "", "De dust2", ""])
        for junk in (b"", bytes(40), b"\xff\xff\xff\xffI\x01AAAAAAA"):
            self.assertIsNone(servers.parse(junk))

    def test_asking(self):
        def reply(q, n):
            return None if n == 1 else b"\xff\xff\xff\xffA\x09\x08\x07\x06" if len(q) == 25 else answer("S", "enoch", "dayz", 3, 60) if q[25:] == b"\x09\x08\x07\x06" else None
        s = servers.ask(server(self, reply), 0.4)
        self.assertEqual((s["name"], s["players"], s["max"], servers.map_name(s)), ("S", 3, 60, "Livonia"))
        with self.assertRaisesRegex(Trouble, "No answer"):
            servers.ask("127.0.0.1:9", 0.2)

    def test_the_tile(self):
        playing, opened = [None], []
        at, full = server(self, lambda q, n: answer("Mine | EU", "x", "dayz", 3, 60)), server(self, lambda q, n: answer("Full", "x", "q", 60, 60))
        s = servers.Servers(lambda: playing[0])
        look = lambda a, own=True: until(lambda: s.describe(a, own).value != "--" and s.describe(a, own))
        v = look(at)
        self.assertEqual((v.value, v.detail, v.bar, v.lit, v.label), ("3/60", "57 free", 5, True, "Mine EU"))
        self.assertEqual((look(at + "|Kept").label, look(at, False).label), (None, None))
        self.assertEqual((look(full).detail, look(full).lit), ("Full", False))
        with mock.patch.object(steam, "root", lambda: "/steam"), mock.patch.object(servers.system, "launch", opened.append), mock.patch.object(steam, "games", lambda: []):
            got = servers.ask_all([{"address": "127.0.0.1:9", "name": "gone", "played": 0, "favourite": False, "game": "", "said": None}, {"address": at, "name": at, "played": 0, "favourite": True, "game": "", "said": None}])
            self.assertEqual([servers.line(x) for x in got], ["\u2605 DayZ: Mine EU (3/60)"])
            self.assertEqual((s.tap("a", "1.2.3.4:5|X"), opened), ("Joining", [["xdg-open", "steam://connect/1.2.3.4:5"]]))
            playing[0] = {"name": "G"}
            self.assertEqual([s.tap(*x) for x in (("a", "1.2.3.4:5"), ("b", "1.2.3.4:5"), ("b", "1.2.3.4:5"), ("a", ""), ("a", "x&y"))], ["Tap again to join", "Tap again to join", "Joining", "Choose a server", "Check address"])
            self.assertEqual(len(opened), 2)


HEAD = "os,cpu,gpu,ram,kernel,driver,cpuscheduler\nArch,A CPU,A GPU,32,6.9,mesa,performance\nfps,frametime,cpu_load,elapsed\n"


class Frames(unittest.TestCase):
    def setUp(self):
        self.folder = tempfile.mkdtemp()
        self.f = fps.Fps(lambda: self.folder)

    def write(self, name, text, mode="a"):
        with open(os.path.join(self.folder, name), mode) as f:
            f.write(text)

    def look(self, arg="", playing=True):
        self.f.looked = -1000
        self.f.sample()
        v = self.f.describe(arg, playing)
        return v.value + "|" + v.detail

    def test_log(self):
        self.assertEqual((self.look(), self.look(playing=False)), ("--|Start it with MangoHud", "--|No game"))
        rows = lambda *ms: "".join("%f,%f,5,%d\n" % (1000 / m, m, 1) for m in ms)
        self.write("game_2027-01-01_10-00-00.csv", HEAD + rows(*[10] * 40) + "100.0,1")
        self.assertEqual((self.look(), self.look("low"), self.look("time")), ("100|", "--|Measuring", "10.0|ms"))
        self.write("game_2027-01-01_10-00-00.csv", "0.0,5,1\n" + rows(*([10] * 99 + [50]) * 6) + rows(9000) + rows(*[10] * 200))     # the rest of a half-written row, then a stutter in each hundred
        self.assertEqual((self.look(), self.look("low")), ("100|1% low 25", "25|of 100 fps"))
        self.write("game_2027-01-01_10-00-00_summary.csv", "0.1% Min FPS\n3\n")
        self.write("other_2027-01-01_11-00-00.csv", HEAD + rows(*[20] * 60))
        os.utime(os.path.join(self.folder, "game_2027-01-01_10-00-00.csv"), (1, 1))
        self.assertEqual(self.look(), "50|")
        os.utime(os.path.join(self.folder, "other_2027-01-01_11-00-00.csv"), (2, 2))
        self.f.grew -= 10
        self.assertEqual(self.look(playing=False), "--|No game")
        self.folder = None
        self.assertEqual(self.look(), "--|Set up MangoHud")

    def test_a_long_log(self):
        with mock.patch.object(fps, "FOLDER", self.folder):
            self.write("old.csv", "x")
            os.utime(os.path.join(self.folder, "old.csv"), (1, 1))
            self.write("long.csv", HEAD + "20.0,50.0,5,1\n" * 40000 + "200.0,5.0,5,1\n" * 400)
            self.assertEqual(self.look().split("|")[0], "200")
        self.assertEqual(os.listdir(self.folder), ["long.csv"])      # and the old one has been tidied away

    def test_setting_up(self):
        place = tempfile.mkdtemp()
        with mock.patch.object(fps, "SETTINGS", os.path.join(place, "MangoHud", "MangoHud.conf")), mock.patch.object(fps, "FOLDER", os.path.join(place, "frames")):
            self.assertEqual((fps.is_set_up(), fps.folder()), (False, None))
            fps.set_up(True)
            self.assertEqual((fps.is_set_up(), fps.folder(), "no_display" in fps._settings()), (True, os.path.join(place, "frames"), True))
            fps.set_up(False)
            self.assertFalse(os.path.exists(fps.SETTINGS))
            own = "fps\ngpu_temp"
            with open(fps.SETTINGS, "w") as f:
                f.write(own)
            fps.set_up(True)
            fps.set_up(True)
            self.assertEqual((fps._settings().count(fps.BEGIN), "no_display" in fps._settings()), (1, False))
            fps.set_up(False)
            self.assertEqual(fps._settings().strip(), own)
            with open(fps.SETTINGS, "w") as f:
                f.write("output_folder = ~/logs\n")
            self.assertRaises(Trouble, fps.set_up, True)
            self.assertEqual(fps.folder(), os.path.expanduser("~/logs"))


def put(size, **at):
    b = bytearray(size)
    for k, v in at.items():
        struct.pack_into("<f" if isinstance(v, float) else "<i", b, int(k[1:]), v)
    return b


def V(r, *what):
    return [(v.value + "/" + v.detail + ("*" if v.lit else "")) if v else None for v in map(r.all.get, what)]


class Telling(unittest.TestCase):
    def test_packets(self):
        b = put(331, _0=1, _8=8000.0, _16=7800.0, _244=50.0, _276=0.1)
        b[300], b[302], b[307] = 2, 3, 4
        self.assertEqual(V(gamedata.packet(b), "speed", "mph", "gear", "rpm", "fuel", "place"), ["180/Forza, km/h", "112/Forza, mph", "4/Forza", "7800/Forza, rpm*", "10%/Forza*", "3/Forza, Lap 3"])
        b = put(324, _0=1, _256=10.0)
        self.assertEqual(V(gamedata.packet(b), "speed", "gear", "place"), ["36/Forza, km/h", "R/Forza", "--/Forza, Not racing"])
        self.assertEqual((gamedata.packet(put(324)), gamedata.packet(bytes(50))), (None, None))
        b = put(96, _12=10.0, _16=3000.0, _28=0.5, _44=1)
        b[4:8], b[10] = b"beam", 1
        self.assertEqual(V(gamedata.packet(b), "speed", "gear", "rpm", "fuel"), ["36/BeamNG, km/h", "N/BeamNG.drive", "3000/BeamNG, rpm*", "50%/BeamNG.drive"])
        odd = put(96, _12=float("nan"), _16=float("inf"), _28=float("nan"))
        self.assertEqual(V(gamedata.packet(odd), "speed", "rpm", "fuel")[0], "--/LFS, km/h")

    def test_looked_at(self):
        b = put(1640, _40=12, _52=1, _500=45, _508=-1, _704=400.0, _740=2500.0, _948=25.0, _952=1200.0, _1000=200.0, _1060=123400.0, _1064=5400.0, _1068=22.2222)
        self.assertIsNone(gamedata.truck(b))
        b[0] = 1
        self.assertEqual(V(gamedata.truck(b), "speed", "gear", "fuel", "left", "limit", "rest"),
                         ["90/ETS2, limit 80 km/h*", "R/Euro Truck", "50%/ETS2, 200 L", "123 km/ETS2, 1h 30m", "80/ETS2, km/h*", "45m/Euro Truck*"])
        self.assertEqual(V(gamedata.truck(b), "mph", "leftmi", "limitmph"), ["56/ETS2, limit 50 mph*", "77 mi/ETS2, 1h 30m", "50/ETS2, mph*"])
        b[52] = 2
        self.assertEqual(V(gamedata.truck(b), "left", "leftmi", "limit", "limitmph"), ["77 mi/ATS, 1h 30m"] * 2 + ["50/ATS, mph*"] * 2)
        b[52], b[1060:1064], b[1068:1072] = 1, bytes(4), bytes(4)
        self.assertEqual(V(gamedata.truck(b), "leftmi", "limitmph"), ["--/ETS2, No route", "--/ETS2, None"])
        self.assertEqual(V(gamedata.assetto(put(32, _12=31.26, _16=3, _20=6100, _28=201.0)), "speed", "gear", "rpm", "fuel"),
                         ["201/Assetto Corsa, km/h", "2/Assetto Corsa", "6100/Assetto Corsa, rpm", "31.3/Assetto Corsa, litres"])
        r = gamedata.elite('{"Flags":1,"Fuel":{"FuelMain":15.51,"FuelReservoir":0.5},"Cargo":12.0,"Balance":123456789}')
        self.assertEqual(V(r, "fuel", "cargo", "credits", "gear"), ["15.5/Elite, tonnes", "12/Elite, tonnes", "123.5 m/Elite, credits", None])
        self.assertIsNone(gamedata.elite('{"Fl'))

    def test_counter_strike(self):
        place = tempfile.mkdtemp()
        os.makedirs(os.path.join(place, "game/csgo/cfg"))
        with mock.patch.object(steam, "folder", lambda g: place if g == "730" else None):
            self.assertIsNone(gamedata.token())
            gamedata.set_up_cs(True)
            word = gamedata.token()
            self.assertEqual(len(word), 32)

            def said(who, key, kills):
                return json.dumps({"provider": {"steamid": "7"}, "auth": {"token": key}, "map": {"team_ct": {"score": 3}, "team_t": {"score": 5}}, "round": {"bomb": "planted"},
                                   "player": {"steamid": who, "state": {"health": 25, "armor": 90, "helmet": True, "money": 4100}, "match_stats": {"kills": kills, "deaths": 2, "assists": 1},
                                              "weapons": {"weapon_0": {"name": "weapon_knife", "state": "holstered"}, "weapon_1": {"ammo_clip": 5, "ammo_clip_max": 30, "ammo_reserve": 60, "state": "active"}}}})
            cs = gamedata.CounterStrike()
            self.assertEqual(V(cs.read(said("7", word, 9), word), "health", "armour", "ammo", "money", "kd", "score"),
                             ["25/Counter-Strike 2*", "90/CS2, with helmet", "5/CS2, 60 more*", "$4100/Counter-Strike 2", "9/2/CS2, 1 assist", "3-5/CS2, Bomb planted*"])
            self.assertEqual(V(cs.read(said("8", word, 30), word), "kd", "health"), ["9/2/CS2, 1 assist", "25/CS2, Watching*"])
            self.assertEqual([cs.read(said("7", "x", 9), word), cs.read("junk", word), cs.read(said("7", "", 9), None)], [None] * 3)

            # And as the game itself sends it.
            with socket.socket() as s:
                s.bind(("127.0.0.1", 0))
                port = s.getsockname()[1]
            playing = [None]
            d = gamedata.GameData(lambda: playing[0], port)
            with mock.patch.object(gamedata, "SHARED", tempfile.mkdtemp()) as shm:
                self.assertEqual(d.describe("health").detail, "No game running")
                for exe, says in (("cs2", "CS2: waiting"), ("eurotrucks2", "ETS2: needs its plugin"), ("ForzaHorizon5.exe", "Forza: Data Out is off"), ("doom", "Not in Doom")):
                    playing[0] = {"exe": exe, "name": "Doom"}
                    self.assertEqual(d.silent(), says)
                import urllib.request
                urllib.request.urlopen(urllib.request.Request("http://127.0.0.1:%d/" % port, said("7", word, 9).encode()), timeout=3).read()
                self.assertEqual((d.describe("health").value, d.describe("gear").detail), ("25", "Not in CS2"))
                d.posted = None
                with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as u:
                    u.sendto(b"junk" * 23, ("127.0.0.1", port))
                    u.sendto(put(331, _0=1, _244=50.0), ("127.0.0.1", port))
                    until(lambda: d.describe("speed").value == "180")
                d.sent, d.looked = None, -1
                b = put(1640, _40=12, _52=2, _948=10.0)
                b[0] = 1
                with open(os.path.join(shm, "SCSTelemetry"), "wb") as f:
                    f.write(b)
                self.assertEqual((d.describe("mph").value, d.describe("mph").detail), ("22", "ATS, mph"))
            for s in d.sockets:
                s.close()
            gamedata.set_up_cs(False)
            self.assertIsNone(gamedata.token())


class EpicGames(WithDeck):
    def test_all(self):
        home = tempfile.mkdtemp()
        put_, game = os.path.join(home, "heroic/legendaryConfig/legendary/installed.json"), os.path.join(home, "Games", "My Game")
        os.makedirs(os.path.dirname(put_))
        os.makedirs(game)
        entry = lambda title, path, **more: {"app_name": "x", "title": title, "install_path": path, "executable": "g.exe", "is_dlc": False, **more}
        with open(put_, "w") as f:
            json.dump({"Quail": entry("My\u2122 Game, Two", game), "Wren": entry("A Game", os.path.join(home, "Games", "A")), "Dlc": entry("DLC", game, is_dlc=True), "bad id": entry("B", game), "Root": entry("Root", "/usr")}, f)
        opened = []
        with mock.patch.object(epic, "FILES", (put_,)), mock.patch.object(epic.system, "launch", opened.append), mock.patch.object(epic, "ASK_FOR", 30):
            self.assertTrue(epic.there())
            self.assertEqual([(g["id"], g["name"], bool(g["folder"])) for g in epic.read()], [("Wren", "A Game", True), ("Quail", "My Game, Two", True), ("Root", "Root", False)])
            for bad in ("/", "/home", os.path.expanduser("~"), "relative", "/usr/lib/x", None):
                self.assertIsNone(epic.game_folder(bad))
            t = T("epic", "game|Quail|My Game, Two")
            self.begin(page("One", t, T("epic", "close"), T("epic", "recent|1"), T("epic", "open|library"), T("timer")), page("Game", T("clock"), Games="My Game Two (Epic)"))
            until(lambda: self.tile(1).get("detail") == "Not running" and self.tile(2)["detail"] == "None yet")
            self.assertEqual((self.tile(0)["label"], self.tile(0)["lit"], self.tile(3)["label"]), ("My Game, Two", False, "Epic library"))
            self.deck.touch("p0s0")
            until(lambda: opened == [["xdg-open", "heroic://launch/legendary/Quail"]])
            # The game: a program that says it is in the game's folder, as one in Wine does, and takes no notice of being asked to close.
            stub = "import signal,time; signal.signal(signal.SIGTERM, signal.SIG_IGN); time.sleep(60)"
            p = subprocess.Popen(["Z:" + game.replace("/", "\\") + "\\g.exe", "-c", stub], executable="/usr/bin/python3")
            self.addCleanup(p.kill)
            until(lambda: self.tile(0)["detail"] == "Playing" and self.tile(0)["lit"])
            until(lambda: self.tile(1)["detail"] == "My Game, Two" and self.tile(2)["label"] == "My Game, Two")
            self.assertEqual((self.engine.epic.now_playing(), self.config["EpicPlayed"]), ("My Game Two (Epic)", ["Quail"]))
            self.assertEqual(self.engine.epic.tap("x", t["Arg"]), "Already playing")
            time.sleep(0.5)       # for it to have said it will take no notice
            self.deck.touch("p0s1")
            until(lambda: self.tile(1)["detail"] == "Tap again to close")
            self.assertIsNone(p.poll())
            self.deck.touch("p0s1")
            until(lambda: self.tile(1)["detail"] == "Closing")
            until(lambda: self.tile(1)["detail"] == "Tap to force it", 12)
            self.deck.touch("p0s1")
            self.assertEqual(p.wait(5), -9)
            until(lambda: self.tile(1)["detail"] in ("Closed", "Not running"))

    def test_names(self):
        self.assertEqual([tiles.label(T("epic", a)) for a in ("", "game|Quail|My Game", "close|Quail|My Game", "close", "open|store")], ["Epic game", "My Game", "Close My Game", "Close game", "Epic store"])
        self.assertIsNone(tiles.epic_id("game|a/b|x"))
        kinds = "light pack server fps gamedata epic".split()
        self.assertEqual([tiles.label(T(k)) for k in kinds], ["Light", "Tile pack", "Game server", "FPS", "Speed", "Epic game"])
        self.assertEqual([tiles.can_hold(k) and bool(T(k)["Kind"]) for k in kinds], [True] * 6)
        self.assertEqual([k in tiles.HOLD_KINDS for k in kinds], [True, True, True, False, False, True])
        self.assertEqual([icons.resolve(T(k)) for k in kinds], ["g:EA80", "g:EA86", "", "", "", "g:E7FC"])


class Recording(unittest.TestCase):
    CODES = {"Ctrl": 29, "Shift": 42, "Alt": 56, "AltGr": 100, "Win": 125, "Space": 57, "Enter": 28, "Back": 14, "F4": 62, "a": 30, "b": 48, "c": 46, "d": 32, "g": 34, "o": 24, "p": 25, "v": 47, "w": 17, "x": 45, "!": 2, "\u20ac": 5}

    def rec(self, *acts, pauses=True):
        r, now = recorder.Recorder(), 1000
        r.pauses = pauses
        for a in acts:
            if a[0] == "#":
                now += int(a[1:])
                continue
            up, down = a[0] == "-", a[0] == "+"
            n = a.lstrip("+-")
            text = n if len(n) == 1 else {"Space": " ", "Enter": "\r", "Back": "\b"}.get(n)
            if not up:
                r.key(self.CODES[n], True, now, text)
                now += 40
            if not down:
                r.key(self.CODES[n], False, now)
                now += 30
        return r.text().replace("\n", ";")

    def test_steps(self):
        for want, *acts in (("keys Ctrl+C", "+Ctrl", "c", "-Ctrl"), ("keys Ctrl+C;keys Ctrl+V", "+Ctrl", "c", "v", "-Ctrl"), ("type gg wp;keys Enter", "g", "g", "Space", "w", "p", "Enter"),
                            ("keys Space;type ab;keys Space", "Space", "a", "b", "Space"), ("keys Space;keys Space", "Space", "Space"), ("keys W", "w"), ("keys Shift+1", "+Shift", "!", "-Shift"),
                            ("type abc", "a", "b", "x", "Back", "c"), ("keys Back", "Back"), ("hold W 1250", "+w", "#1200", "-w"), ("hold W 1100", "+w", "+w", "+w", "#1000", "-w"),
                            ("keys Enter;wait 550;keys Enter", "Enter", "#500", "Enter"), ("type ab;wait 3050;type cd", "a", "b", "#3000", "c", "d"), ("keys Win", "Win"), ("keys Win+D", "+Win", "d", "-Win"),
                            ("type \u20ac", "+AltGr", "\u20ac", "-AltGr"), ("keys Alt+F4", "+Alt", "F4", "-Alt"), ("", "-Enter"), ("type a", "a", "b", "Back")):
            self.assertEqual(self.rec(*acts), want, acts)
        self.assertEqual(self.rec("Enter", "#500", "Enter", pauses=False), "keys Enter;keys Enter")
        self.assertIsNone(extras.problem(self.rec("+Ctrl", "c", "-Ctrl", "#900", "g", "o", "Enter", "+w", "#800", "-w", "Win").replace(";", "\n")))
        r = recorder.Recorder()
        r.key(29, True, 0)
        r.let_go()
        r.key(30, True, 10, "a")
        r.key(30, False, 20)
        self.assertEqual(r.text(), "keys A")

    def test_names_can_be_pressed(self):
        for code in range(1, 250):
            name = keys.name_of(code)
            if name:
                self.assertTrue(keys.parse("Ctrl+" + name), (code, name))
        self.assertEqual([keys.name_of(c) for c in (59, 88, 71, 99999)], ["F1", "F12", "Numpad7", None])


if __name__ == "__main__":
    unittest.main()
