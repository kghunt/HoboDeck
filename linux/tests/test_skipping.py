"""Pages that turning the page skips while their apps are closed."""
import os
import sys
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
from test_hobodeck import T, WithDeck, page, until

from hobodeck import system, tiles


def only(name, games):
    return page(name, T("clock"), Games=games, OnlyOpen=True)


class Skipping(WithDeck):
    def names(self):
        s = self.deck.shown
        return s["back"], s["tab"], s["next"]

    def shows(self, *names):
        self.engine.decks.refresh()
        try:
            until(lambda: self.names() == names, 3)
        except AssertionError:
            self.assertEqual(self.names(), names)

    def turn(self, *way):
        self.deck.say("TAB", *way)

    def start(self, *pages):
        self.begin(*pages)
        self.d = self.engine.decks.now()[0]

    def test_turning(self):
        self.start(page("Home", T("clock")), only("Truck", "eurotrucks2.exe, Truck (Steam)"), only("Photo", "gimp"), page("Web", T("clock"), Games="chrome"), only("Blank", ""))
        self.shows("Blank", "Home", "Truck")             # before the first look nothing is skipped
        self.engine.open_apps = set()
        self.shows("Blank", "Home", "Web")
        self.turn()
        self.shows("Home", "Web", "Blank")
        self.engine.open_apps = {"eurotrucks2"}
        self.shows("Truck", "Web", "Blank")
        self.engine.open_apps = {"Truck (Steam)"}
        self.shows("Truck", "Web", "Blank")

    def test_leaving(self):
        self.start(page("Home", T("clock")), only("Truck", "truck"), only("Photo", "gimp"), page("Web", T("clock")))
        e, d = self.engine, self.d
        d.view.tab, e.open_apps = 3, {"gimp"}
        e.follow(d, "gimp")
        self.shows("Home", "Photo", "Web")
        e.leave_closed(d)
        self.shows("Home", "Photo", "Web")
        e.open_apps = set()
        e.follow(d, None)
        e.leave_closed(d)
        self.shows("Home", "Web", "Home")                # back where it was
        d.view.tab, e.open_apps = 1, {"truck"}
        self.shows("Home", "Truck", "Web")
        e.open_apps = set()
        e.leave_closed(d)
        self.shows("Web", "Home", "Web")
        e._go(d.view, "go|Truck")                        # asked for, so it stays until the page is turned
        e.leave_closed(d)
        self.shows("Home", "Truck", "Web")
        e._go(d.view, "")
        e._go(d.view, "prev")
        self.shows("Web", "Home", "Web")

    def test_starting(self):
        self.start(page("Home", T("clock")), only("Photo", "gimp"), page("Web", T("clock")))
        self.config.change_screen(self.deck.id, Start="go|Photo")
        self.engine.open_apps = set()
        self.assertEqual(self.engine.first_tab(self.deck.id), 2)
        self.engine.open_apps = {"gimp"}
        self.assertEqual(self.engine.first_tab(self.deck.id), 1)

    def test_one_or_none_left(self):
        self.start(page("Home", T("clock")), only("Truck", "truck"))
        self.engine.open_apps = set()
        self.shows("", "", "")
        self.assertEqual(self.deck.shown["title"], "Home")
        self.config.set_pages("Default", [only("Truck", "a"), only("Photo", "b")])
        self.shows("Photo", "Truck", "Photo")            # all closed, so all show
        self.engine.leave_closed(self.d)
        self.turn()
        until(lambda: self.names()[1] in ("Truck", "Photo"))

    def test_seeing_what_runs(self):
        self.assertTrue(any(n.startswith("python") for n in system.open_apps()))
        self.start(page("Home", T("clock")), only("Me", "python3, " + os.path.basename(sys.executable)))
        self.engine.look_open()
        self.shows("Me", "Home", "Me")
        self.config.set_pages("Default", [page("Home", T("clock"))])
        self.engine.look_open()
        self.assertIsNone(self.engine.open_apps)

    def test_page_files(self):
        self.assertTrue(tiles.normalise_page(only("A", "a"))["OnlyOpen"])
        self.assertFalse(tiles.normalise_page({"Name": "A", "OnlyOpen": "yes"})["OnlyOpen"])


if __name__ == "__main__":
    unittest.main()
