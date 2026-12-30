"""The ready-made pages in this repository, and getting them."""
import json
import os
import sys
import unittest
from unittest import mock

sys.path[:0] = [os.path.dirname(os.path.dirname(os.path.abspath(__file__)))]

from hobodeck import gallery, icons, keys, packs, tiles

HERE = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "pages")
KNOWN = {code for code, *_ in icons.SYMBOLS}


class Gallery(unittest.TestCase):
    def setUp(self):
        p = mock.patch.object(gallery, "WHERE", HERE + os.sep)
        p.start()
        self.addCleanup(p.stop)

    def test_every_page_is_sound(self):
        with open(os.path.join(HERE, "index.json"), encoding="utf-8") as f:
            all_ = json.load(f)["Pages"]
        self.assertEqual(sorted(p["File"] for p in all_), sorted(n for n in os.listdir(HERE) if n.endswith(".hobodeck")))
        self.assertEqual([p["Name"] for p in all_], sorted(p["Name"] for p in all_))
        for entry in all_:
            self.assertTrue(entry["About"])
            pack, known = entry.get("Pack"), set()
            if pack:
                self.assertEqual(entry["On"], ["windows 2", "linux 2"])     # older versions cannot offer the pack
                i = packs.locate(pack)[0]
                with open(os.path.join(HERE, "..", "packs", i.split("/")[-1], packs.FILE_NAME), encoding="utf-8") as f:
                    known = {i + "#" + t["id"] for t in packs.Pack(f.read()).tiles}
            for p in gallery.get(entry):
                self.assertTrue(p["Games"], entry["File"])      # it comes up by itself
                with open(os.path.join(HERE, entry["File"]), encoding="utf-8") as f:
                    self.assertNotIn("HoboDeck.exe", f.read())
                for t in tiles.every_tile([p]):
                    if not t["Kind"]:
                        continue
                    if t["Kind"] == "pack":
                        self.assertIn(packs.tile_in(t["Arg"]), known)
                        continue
                    self.assertIn(t["Kind"], ("keys", "submenu", "obs", "obshealth", "appvol", "gamevol", "media", "page", "gamedata"), entry["File"])
                    self.assertLessEqual(len(t["Label"]), 22)
                    if t["Kind"] == "keys":
                        self.assertTrue(keys.parse(t["Arg"]), t["Arg"])
                    if t["Icon"].startswith("g:"):
                        self.assertIn(t["Icon"][2:], KNOWN)

    def test_the_list(self):
        self.assertEqual([p["Name"] for p in gallery.listed()], ["Euro Truck Simulator 2", "Google Chrome", "OBS Studio", "Prusa printer", "SolidCraft", "Visual Studio Code"])      # Fusion is only for Windows
        bad = [None, 5, {"Name": "x"}, {"Name": "x", "File": "../x.hobodeck"}, {"Name": "x", "File": "x.json"}, {"Name": " ", "File": "x.hobodeck"}, {"Name": "ok", "File": "ok.hobodeck"}]
        self.assertEqual(gallery.read(json.dumps({"Pages": bad})), [{"Name": "ok", "File": "ok.hobodeck", "About": "", "Pack": None}])
        for text in ("[]", "{}", "nonsense"):
            self.assertRaises(ValueError, gallery.read, text)

    def test_what_it_says_and_clashes(self):
        chrome = gallery.get({"File": "chrome.hobodeck"})
        lines = gallery.describe(chrome).split("\n")
        self.assertEqual(lines[:4], ["Back: Alt+Left", "Forward: Alt+Right", "New tab: Ctrl+T", "    held, Reopen closed tab: Ctrl+Shift+T"])
        self.assertIn("    Find: Ctrl+F", lines)
        mine = [tiles.normalise_page({"Name": "Web", "Games": "firefox, Chrome"})]
        self.assertEqual(gallery.before(mine, chrome[0])["Name"], "Web")
        self.assertIsNone(gallery.before(mine, gallery.get({"File": "obs.hobodeck"})[0]))
