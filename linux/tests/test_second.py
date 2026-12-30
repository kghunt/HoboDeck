"""Second screen tiles: the list, which comes next, and what each desktop is asked to do."""
import json
import os
import sys
import tempfile
import time
import unittest
from unittest import mock

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
from hobodeck import extras, second, system, tiles

XRANDR = "Screen 0: minimum 8\nHDMI-1 connected 1920x1080+2560+0 (normal) 5mm\n   1920x1080 60\nDP-1 connected primary 2560x1440+0+0 (normal)\nDP-2 disconnected (normal)\n"


def desk(**env):
    return mock.patch.dict(os.environ, {**{k: "" for k in ("HYPRLAND_INSTANCE_SIGNATURE", "SWAYSOCK", "WAYLAND_DISPLAY", "DISPLAY")}, **env})


class Lists(unittest.TestCase):
    def test_reading(self):
        t = second.Things("discord\r\n\nControls = ~/a/my keys.png\nhttps://www.example.com/a?b=c\nscreen 3\norg.gnome.Calculator.desktop\nBACK")
        self.assertEqual([n for n, _ in t.items], ["discord", "Controls", "example.com", "Calculator"])
        self.assertEqual((t.back, t.screen, t.items[2][1]), (True, 3, "https://www.example.com/a?b=c"))
        self.assertEqual(second.Things("").items, [])

    def test_stepping(self):
        s = second.SecondScreen()
        go = lambda arg: (s.step(second.Things(arg))[0] or ["-"])[0]
        self.assertEqual((go("back"), s.detail("back"), s.detail(""), s.detail("a\nb")), ("-", "", "Nothing listed", "2 things"))
        self.assertEqual("".join(go("a\nb\nc") for _ in range(4)) + go("back") + go("back") + go("back\na\nb\nc"), "abcacba")
        self.assertEqual(s.detail("a\nb\nc") + s.detail("back"), "aa")
        self.assertEqual((go("back\nx\ny"), s.detail("a\nb\nc"), go("a\nb\nc")), ("y", "3 things", "b"))

    def test_which_screen(self):
        main, other = ("a", True), ("b", False)
        self.assertEqual([second.pick(*x) for x in (([main, other], 0), ([other, main], 0), ([other, other], 0), ([main], 0), ([main, other], 1), ([main, other], 3))], [1, 0, 1, None, 0, None])

    def test_app_names(self):
        self.assertEqual(second.app_names("/usr/bin/discord --x"), {"discord"})
        self.assertIn("calculator", second.app_names("org.gnome.Calculator.desktop"))
        self.assertEqual([second.app_names(x) for x in ("https://a.b/", "spotify:", tempfile.gettempdir())], [set()] * 3)

    def test_as_a_tile(self):
        t = tiles.normalise_tile({**tiles.new_tile("mute"), "Double": tiles.new_tile("monitor", "a\nb"), "Hold": tiles.new_tile("monitor", "back")})
        self.assertEqual((tiles.label(t["Double"]), tiles.label(t["Hold"])), ("2nd screen", "Screen back"))
        page = [tiles.normalise_page({"Tiles": [t]})]
        self.assertEqual((len(tiles.acting_tiles(page)), len(tiles.private_tiles(page))), (2, 2))
        self.assertIn("monitor", extras.TAPPABLE)


class Showing(unittest.TestCase):
    def setUp(self):
        self.s, self.pictures = second.SecondScreen(), []
        self.s.picture = lambda path, screen: self.pictures.append((path and os.path.basename(path), screen))

    def test_picture(self):
        with tempfile.TemporaryDirectory() as d, desk():
            f = os.path.join(d, "keys one.png")
            open(f, "w").close()
            self.assertIsNone(self.s.tap("screen 1\nKeys = " + f))
            self.assertEqual(self.pictures, [("keys one.png", 1)])
            self.assertEqual((self.s.tap(d + "/no.png"), self.s.tap("discord"), self.s.tap("")), ("Picture not found", "Pictures only here", "Nothing listed"))

    def test_open_app_on_x11(self):
        asked = []
        info = "  Absolute upper-left X:  100\n  Absolute upper-left Y:  50\n  Width: 800\n  Height: 600\n"
        run = lambda *c: {"xrandr": XRANDR, "xwininfo": info}.get(c[0], "")
        with desk(DISPLAY=":0"), mock.patch.object(system, "_run", run), mock.patch.object(second.shutil, "which", lambda n: n), mock.patch.object(system, "x_ask", lambda w, *m: asked.append((w, m))), \
                mock.patch.object(system, "_windows", lambda: iter([(5, "game", True), (7, "discord", False)])):
            self.assertEqual([m[0] for m in second.monitors()], ["DP-1", "HDMI-1"])
            self.assertIsNone(self.s.tap("discord"))
            self.assertEqual([m[0] for w, ms in asked for m in ms], ["_NET_WM_STATE", "_NET_MOVERESIZE_WINDOW", "_NET_WM_STATE", "_NET_RESTACK_WINDOW"])
            self.assertEqual((asked[0][0], asked[0][1][1][1][1:]), (7, [2560, 0, 1920, 1080]))
            self.assertEqual(self.pictures, [(None, 0)])
            del asked[:]
            info = info.replace("X:  100", "X:  2600")      # already there, so it keeps its size
            self.s.tap("discord")
            self.assertEqual([m[0] for w, ms in asked for m in ms], ["_NET_RESTACK_WINDOW"])
            self.assertEqual(self.s.tap("screen 4\ndiscord"), "No screen 4")

    def test_app_to_open_on_sway(self):
        windows, asked, front = [(5, "game", True)], [], []
        outputs = json.dumps([{"name": n, "active": True, "rect": {"x": x, "y": 0, "width": 10, "height": 10}} for n, x in (("B", 10), ("A", 0))])

        def run(*c):
            asked.append(" ".join(c[1:]))
            return outputs if "get_outputs" in c else ""

        def bring(w):
            front.append(w)
            windows[:] = [(x, n, x == w) for x, n, _ in windows]
        with desk(SWAYSOCK="x"), mock.patch.object(system, "_run", run), mock.patch.object(system, "_windows", lambda: iter(list(windows))), mock.patch.object(system, "bring", bring), \
                mock.patch.object(system, "open_it", lambda t: windows.append((9, "discord", False)) if t == "discord" else "Not found"):
            self.assertEqual(self.s.tap("discord"), "Opening")
            end = time.monotonic() + 5
            while front != [9, 5] and time.monotonic() < end:
                time.sleep(0.05)
            self.assertEqual(front, [9, 5])     # over the others, then the focus back to the game
            self.assertIn('[con_id=9] move container to output "B"', asked)
            self.assertEqual(self.s.tap("nosuch"), "Not found")

    def test_hyprland(self):
        asked = []
        two = json.dumps([{"name": n, "x": x, "y": 0, "width": 10, "height": 10, "activeWorkspace": {"id": i}} for n, x, i in (("A", 0, 1), ("B", 10, 4))])
        with desk(HYPRLAND_INSTANCE_SIGNATURE="x"), mock.patch.object(system, "_run", lambda *c: asked.append(c[2:]) or (two if "monitors" in c else "")), \
                mock.patch.object(system, "_windows", lambda: iter([("0xa", "org.gnome.calculator", False)])):
            self.assertIsNone(self.s.tap("calculator"))
        self.assertEqual(asked[-2:], [("movetoworkspacesilent", "4,address:0xa"), ("alterzorder", "top,address:0xa")])


if __name__ == "__main__":
    unittest.main()
