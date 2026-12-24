"""The tray icon, with a pretend tray at the other end of a bus of its own. run.sh runs it under dbus-run-session."""
import os
import sys
import threading
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path[:0] = [os.path.dirname(HERE)]
from hobodeck import tray
from gi.repository import Gio, GLib

WATCHER = """<node><interface name="org.kde.StatusNotifierWatcher"><method name="RegisterStatusNotifierItem"><arg type="s" direction="in"/></method></interface></node>"""
ITEM, MENU = "org.kde.StatusNotifierItem", "com.canonical.dbusmenu"


class TrayIcon(unittest.TestCase):
    def setUp(self):
        self.loop = GLib.MainLoop()
        threading.Thread(target=self.loop.run, daemon=True).start()
        self.addCleanup(self.loop.quit)
        self.far = Gio.DBusConnection.new_for_address_sync(os.environ["DBUS_SESSION_BUS_ADDRESS"], Gio.DBusConnectionFlags.AUTHENTICATION_CLIENT
                                                           | Gio.DBusConnectionFlags.MESSAGE_BUS_CONNECTION, None, None)
        self.came, self.did, self.done = [], [], threading.Event()
        self.menu = [("No deck connected", None), None, ("Tiles_1...", lambda: self.do("tiles")), ("Quit", lambda: self.do("quit"))]

    def do(self, what):
        self.did.append(what)
        self.done.set()

    def watch(self):
        """The pretend tray starts."""
        got = threading.Event()

        def call(bus, sender, path, interface, method, args, c):
            c.return_value(None)
            self.came.append(args.unpack()[0])
            got.set()
        self.far.register_object("/StatusNotifierWatcher", Gio.DBusNodeInfo.new_for_xml(WATCHER).interfaces[0], call, None, None)
        self.owner = Gio.bus_own_name_on_connection(self.far, tray.WATCHER, 0, None, None)
        self.assertTrue(got.wait(5))

    def ask(self, path, interface, method, args=None):
        return self.far.call_sync(self.name, path, interface, method, args, None, 0, 3000, None).unpack()

    def test_it(self):
        t = tray.Tray("io.test", "HoboDeck", False, os.path.join(HERE, "../../companion/HoboDeck.ico"), lambda: self.menu, lambda: self.do("open"))
        self.assertFalse(t.registered)     # no tray yet, and that is fine
        self.watch()
        self.name = self.came[0]
        p = self.ask(tray.ITEM, "org.freedesktop.DBus.Properties", "GetAll", GLib.Variant("(s)", (ITEM,)))[0]
        self.assertEqual((p["Id"], p["Status"], p["Menu"], p["ToolTip"][3]), ("io.test", "Active", tray.MENU, "No deck connected"))
        w, h, data = p["IconPixmap"][0]
        self.assertEqual(len(bytes(data)), w * h * 4)
        self.assertGreater(max(bytes(data)[::4]), 200)      # there is something to see

        self.assertEqual(p["ToolTip"][1], p["IconPixmap"])
        self.assertEqual(tray.pixmap("").unpack(), [])      # as for an installed icon, which goes by its name

        first, (root, props, kids) = self.ask(tray.MENU, MENU, "GetLayout", GLib.Variant("(iias)", (0, -1, [])))
        self.assertEqual([k[1].get("label", "-") for k in kids], ["No deck connected", "-", "Tiles__1...", "Quit"])
        self.assertEqual([k[1].get("enabled") for k in kids], [False, None, True, True])
        self.assertEqual(len(self.ask(tray.MENU, MENU, "GetGroupProperties", GLib.Variant("(aias)", ([1, 4, 99], [])))[0]), 2)
        self.assertRaises(GLib.Error, self.ask, tray.MENU, MENU, "GetProperty", GLib.Variant("(is)", (99, "label")))

        for i in (1, 2, 99, 4):          # only the last can be clicked
            self.ask(tray.MENU, MENU, "Event", GLib.Variant("(isvu)", (i, "clicked", GLib.Variant("s", ""), 0)))
        self.assertTrue(self.done.wait(3))
        self.done.clear()
        self.ask(tray.ITEM, ITEM, "Activate", GLib.Variant("(ii)", (0, 0)))
        self.assertTrue(self.done.wait(3))
        self.assertEqual(self.did, ["quit", "open"])

        self.assertEqual(self.ask(tray.MENU, MENU, "AboutToShow", GLib.Variant("(i)", (0,))), (False,))
        self.menu = [("Deck on ttyUSB0", None)] + self.menu[1:]
        self.assertEqual(self.ask(tray.MENU, MENU, "AboutToShow", GLib.Variant("(i)", (0,))), (True,))
        self.assertGreater(self.ask(tray.MENU, MENU, "GetLayout", GLib.Variant("(iias)", (0, -1, [])))[0], first)


if __name__ == "__main__":
    unittest.main()
