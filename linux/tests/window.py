"""Opens the window for real, with a pretend deck, and draws the editor for every kind of tile.

    gtk4-broadwayd -a 127.0.0.1 -p 8099 :9 &
    GDK_BACKEND=broadway BROADWAY_DISPLAY=:9 python3 tests/window.py [--stay]"""
import os
import sys
import tempfile
import traceback
from unittest import mock

os.environ.update(HOBODECK_NO_KEYRING="1", XDG_STATE_HOME=tempfile.mkdtemp(), XDG_CONFIG_HOME=tempfile.mkdtemp())
HERE = os.path.dirname(os.path.abspath(__file__))
sys.path[:0] = [HERE, os.path.dirname(HERE)]
from fakedeck import FakeDeck

from hobodeck import config, tiles, ui
from hobodeck.engine import Engine
from hobodeck.ui import GLib

fake = FakeDeck()
os.environ["HOBODECK_PORTS"] = fake.port
c = config.Config(tempfile.mkdtemp())
menu = {**tiles.new_tile("submenu", "2x2|close", "Lights"), "Sub": [tiles.new_tile("ha", "light.desk|Desk"), tiles.new_tile("mic")]}
c.set_pages("Default", [tiles.starter_page(), {"Name": "Games", "Tiles": [menu, tiles.new_tile("steam", "recent|1"), tiles.new_tile("keys", "Alt+Tab"),
            tiles.new_tile("appvol"), tiles.new_tile("weather", "London|51.51|-0.13")]}])
bad = []
sys.excepthook = lambda *e: (bad.append(e), traceback.print_exception(*e))


def steps(w):
    if os.environ.get("GDK_BACKEND") == "broadway":
        ui.Gtk.Settings.get_default().set_property("gtk-xft-dpi", 96 * 1024)   # it has none of its own, and libadwaita's widths need one
    yield
    for kind in tiles.NAMES:
        for arg in {"monitor": ("", "back\na\nb"), "steam": ("", "game|620|Portal 2", "updates"), "twitch": ("", "say|hi"), "submenu": ("", "2x2|close")}.get(kind, ("",)):
            w.pages[0]["Tiles"][0] = tiles.normalise_tile({**tiles.new_tile(kind, arg), "Hold": tiles.new_tile("sound") if tiles.can_hold(kind) else None})
            w.changed()
            w._draw_editor()
            yield
    assert w.pages[0]["Tiles"][0]["Kind"] == list(tiles.NAMES)[-1]
    w._choose_page(1)
    yield
    w.inside, w.inner = True, 0
    w._draw_page()
    yield
    w._choose_square(0, None)
    assert not w.inside
    w._swap(0, 5)
    assert w.pages[1]["Tiles"][5]["Kind"] == "submenu"
    w._move_tile(5, 0)     # page one is full, so it stays
    assert w.pages[1]["Tiles"][5]["Kind"] == "submenu"
    w._swap(5, 0)
    c.change_screen(w.deck, Rotation=0)
    w._draw_squares()
    yield
    c.change_screen(w.deck, Rotation=1)
    w.pages[0]["Tiles"][0] = tiles.new_tile("cpu")
    w.changed()
    w._choose_page(0)
    app.newer = ("v9.9", ui.update.PAGES + "latest")
    w.tell_update()
    assert any(i and "v9.9" in i[0] for i in app._tray_items())
    with mock.patch.object(ui.update, "look", return_value=None):
        app.look_for_update(True)
        while app.newer:
            yield
    w.tell_update()
    for name in ("settings", "connections", "tiles"):
        w.stack.set_visible_child_name(name)
        yield
    assert c.pages_copy("Default")[0]["Tiles"][0]["Kind"] == "cpu"
    assert fake.problems == [], fake.problems


app = ui.App(Engine(c, True))


def go():
    if not fake.linked or not app.window:
        return True
    todo = steps(app.window)

    def one():
        try:
            next(todo)
            return True
        except StopIteration:
            print("window: " + ("FAILED" if bad else "OK"), flush=True)
        except Exception:
            bad.append(1)
            traceback.print_exc()
        if "--stay" not in sys.argv:
            app.quit()
        return False
    GLib.timeout_add(40, one)
    return False


if __name__ == "__main__":
    GLib.timeout_add(100, go)
    app.run(["hobodeck"])
    sys.exit(bool(bad))
