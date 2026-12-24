"""Clicks and drags in the real window with a real pointer, on a GNOME of its own that nobody sees. Run it with pointer.sh."""
import os
import sys
import threading
import time
import traceback

sys.argv = sys.argv[:1]
import window as t                       # its app, not yet running
from hobodeck.ui import Gio, GLib

from gi.repository import Graphene


class Pointer:
    NAME, PATH = "org.gnome.Mutter.RemoteDesktop", "/org/gnome/Mutter/RemoteDesktop"

    def __init__(self):
        self.bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
        self.session = self.PATH
        self.session = self.call("", "CreateSession")[0]
        self.call(".Session", "Start")

    def call(self, more, method, args=None):
        return self.bus.call_sync(self.NAME, self.session, self.NAME + more, method, args, None, 0, 5000, None).unpack()

    def to(self, x, y, steps=1):
        if steps == 1:
            self.move(5000, 5000)     # from the bottom right, as the top left corner opens GNOME's overview
            self.move(x - 1279, y - 799)
        else:
            for _ in range(steps):
                self.move(x / steps, y / steps)
                time.sleep(0.02)

    def move(self, x, y):
        self.call(".Session", "NotifyPointerMotionRelative", GLib.Variant("(dd)", (x, y)))

    def button(self, down):
        self.call(".Session", "NotifyPointerButton", GLib.Variant("(ib)", (0x110, down)))
        time.sleep(0.08)

    def key(self, code):
        for down in (True, False):
            self.call(".Session", "NotifyKeyboardKeycode", GLib.Variant("(ub)", (code, down)))


def on_main(f):
    got, done = [], threading.Event()
    GLib.idle_add(lambda: (got.append(f()), done.set()) and False)
    assert done.wait(5), "the window has stopped answering"
    return got[0]


def middle(w):
    def find():
        native = w.get_native()
        _, p = w.compute_point(native, Graphene.Point().init(w.get_width() / 2, w.get_height() / 2))
        x, y = p.x, p.y
        if native is not t.app.window:      # a menu is a surface of its own
            dx, dy = native.get_surface_transform()
            s = native.get_surface()
            x, y = x + dx + s.get_position_x(), y + dy + s.get_position_y()
        return round(x), round(y), w.get_width() > 0
    # What was drawn a moment ago may not have its place yet, so wait until it has stayed in one.
    seen, end = [on_main(find)], time.monotonic() + 5
    while len(seen) < 4 or len(set(seen[-4:])) > 1 or not seen[-1][2]:
        assert time.monotonic() < end, "it never settled: %s" % seen[-4:]
        time.sleep(0.05)
        seen.append(on_main(find))
    if seen[0] != seen[-1]:
        print("moved from %s to %s" % (seen[0], seen[-1]), flush=True)
    return seen[-1][:2]


def script(p):
    w = t.app.window
    kinds = lambda i: [x["Kind"] for x in w.pages[i]["Tiles"]]

    def click(widget):
        p.to(*middle(widget))
        time.sleep(0.1)
        p.button(True)
        p.button(False)
        time.sleep(0.25)

    def drag(a, b):
        x, y = middle(a)
        x2, y2 = middle(b)
        p.to(x, y)
        time.sleep(0.1)
        p.button(True)
        p.to(x2 - x, y2 - y, 25)
        time.sleep(0.3)
        p.button(False)
        time.sleep(0.6)

    def expect(what, ok):
        print("%s: %s" % ("ok" if ok else "FAILED", what), flush=True)
        if not ok:
            t.bad.append(what)
    for i in (3, 5, 0, 1):
        click(w.squares[i])
        expect("click square %d" % (i + 1), w.slot == i)
    drag(w.squares[0], w.squares[4])
    expect("drag a square onto another swaps them", kinds(0) == ["net", "ram", "playing", "screenshot", "cpu", "mic"])
    click(w.squares[2])
    expect("click after a drag", w.slot == 2)
    drag(w.squares[5], w.page_list.get_row_at_index(1))
    expect("drag onto a page's name moves it there", kinds(0)[5] == "" and kinds(1)[5] == "mic")
    click(w.page_list.get_row_at_index(1))
    expect("click a page", w.page == 1)
    click(w.squares[0])
    edit = on_main(lambda: find_button(w.editor, "Edit..."))
    click(edit)
    start = time.monotonic()
    while not w.inside and time.monotonic() < start + 3:
        time.sleep(0.01)
    expect("edit a submenu's buttons (%.2f s late)" % (time.monotonic() - start), w.inside and w.inner == 0)
    click(w.squares[3])
    expect("click a button in the submenu", w.inner == 1)
    click(w.squares[0])
    expect("click the lit square to go back", not w.inside)
    click(w.squares[1])
    expect("click after a submenu", w.slot == 1)
    click(next(b for b in find(w.editor, t.ui.Gtk.MenuButton) if b.get_label() == "Choose"))
    time.sleep(0.7)
    click(next(find(w.editor, t.ui.Gtk.FlowBox)).get_child_at_index(9))
    expect("choose an icon", w.chosen()["Icon"] == "g:" + t.ui.icons.SYMBOLS[9][0])
    tabs = [b for b in find(w, t.ui.Gtk.ToggleButton) if "SwitcherButton" in type(b).__name__ or b.get_css_name() == "button" and b.get_ancestor(t.ui.Adw.ViewSwitcher)]
    for i, name in ((2, "connections"), (0, "tiles"), (1, "settings")):
        click(tabs[i])
        expect("click the %s tab" % name, w.stack.get_visible_child_name() == name)
    time.sleep(0.3)
    wide = on_main(lambda: next(find(w.settings_page, t.ui.Adw.PreferencesGroup)).get_width())
    expect("settings are a sensible width (%d)" % wide, wide > 500)
    expect("the deck understood everything", not t.fake.problems)


def find(w, kind):
    if isinstance(w, kind):
        yield w
    c = w.get_first_child()
    while c:
        yield from find(c, kind)
        c = c.get_next_sibling()


def find_button(w, text):
    return next(b for b in find(w, t.ui.Gtk.Button) if b.get_label() == text)


def run():
    try:
        p, end = Pointer(), time.monotonic() + 20
        while not (t.app.window and t.app.window.is_active() and t.fake.linked):
            assert time.monotonic() < end, "the window never came to the front"
            p.key(1)     # Escape, as GNOME starts in its overview
            time.sleep(0.5)
        on_main(t.app.window.fullscreen)
        time.sleep(1)
        script(p)
    except Exception:
        t.bad.append(1)
        traceback.print_exc()
    print("pointer: " + ("FAILED" if t.bad else "OK"), flush=True)
    GLib.idle_add(t.app.quit)


threading.Thread(target=run, daemon=True).start()
t.app.run(["hobodeck"])
sys.exit(bool(t.bad))
