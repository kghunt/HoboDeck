"""The icon in the system tray. GTK 4 has none of its own, so this speaks the desktops' protocol itself: StatusNotifierItem
for the icon and com.canonical.dbusmenu for its menu. Where nothing shows tray icons, such as plain GNOME, it waits in case
something starts to, and opening the app again shows the window as before."""

from gi.repository import Gio, GLib

from .util import log

WATCHER = "org.kde.StatusNotifierWatcher"
ITEM, MENU = "/StatusNotifierItem", "/StatusNotifierItem/Menu"
XML = """<node>
<interface name="org.kde.StatusNotifierItem">
 <property name="Category" type="s" access="read"/><property name="Id" type="s" access="read"/><property name="Title" type="s" access="read"/>
 <property name="Status" type="s" access="read"/><property name="WindowId" type="i" access="read"/><property name="IconName" type="s" access="read"/>
 <property name="IconThemePath" type="s" access="read"/><property name="IconPixmap" type="a(iiay)" access="read"/>
 <property name="ToolTip" type="(sa(iiay)ss)" access="read"/><property name="ItemIsMenu" type="b" access="read"/><property name="Menu" type="o" access="read"/>
 <method name="Activate"><arg type="i" direction="in"/><arg type="i" direction="in"/></method>
 <method name="SecondaryActivate"><arg type="i" direction="in"/><arg type="i" direction="in"/></method>
 <method name="ContextMenu"><arg type="i" direction="in"/><arg type="i" direction="in"/></method>
 <method name="Scroll"><arg type="i" direction="in"/><arg type="s" direction="in"/></method>
 <signal name="NewToolTip"/><signal name="NewIcon"/>
</interface>
<interface name="com.canonical.dbusmenu">
 <property name="Version" type="u" access="read"/><property name="TextDirection" type="s" access="read"/>
 <property name="Status" type="s" access="read"/><property name="IconThemePath" type="as" access="read"/>
 <method name="GetLayout"><arg type="i" direction="in"/><arg type="i" direction="in"/><arg type="as" direction="in"/><arg type="u" direction="out"/><arg type="(ia{sv}av)" direction="out"/></method>
 <method name="GetGroupProperties"><arg type="ai" direction="in"/><arg type="as" direction="in"/><arg type="a(ia{sv})" direction="out"/></method>
 <method name="GetProperty"><arg type="i" direction="in"/><arg type="s" direction="in"/><arg type="v" direction="out"/></method>
 <method name="Event"><arg type="i" direction="in"/><arg type="s" direction="in"/><arg type="v" direction="in"/><arg type="u" direction="in"/></method>
 <method name="EventGroup"><arg type="a(isvu)" direction="in"/><arg type="ai" direction="out"/></method>
 <method name="AboutToShow"><arg type="i" direction="in"/><arg type="b" direction="out"/></method>
 <method name="AboutToShowGroup"><arg type="ai" direction="in"/><arg type="ai" direction="out"/><arg type="ai" direction="out"/></method>
 <signal name="LayoutUpdated"><arg type="u"/><arg type="i"/></signal>
</interface></node>"""


def pixmap(path):
    """A picture in the protocol's format, for when the icon is not installed: ARGB, highest byte first."""
    from PIL import Image
    found = []
    try:
        with open(path, "rb") as f, Image.open(f) as im:
            r, g, b, a = im.convert("RGBA").resize((48, 48)).split()
        data = Image.merge("RGBA", (a, r, g, b)).tobytes()
        # Handed over whole, as making a value of each byte takes a tenth of a second, and trays ask often.
        whole = GLib.Variant.new_from_bytes(GLib.VariantType("ay"), GLib.Bytes.new(data), True)
        found = [GLib.Variant.new_tuple(GLib.Variant("i", 48), GLib.Variant("i", 48), whole)]
    except OSError:
        pass
    return GLib.Variant.new_array(GLib.VariantType("(iiay)"), found)


class Tray:
    """items() gives the menu: (words, what a click does), with None for a click on something only to read, and None for a line."""

    def __init__(self, app_id, title, icon_installed, picture, items, open_window):
        self.id, self.title, self.items, self.open = app_id, title, items, open_window
        self.icon = app_id if icon_installed else ""
        self.pixmap = pixmap("" if icon_installed else picture)
        self.shown, self.revision, self.tip = [], 1, ""
        self.registered = False        # something is showing it
        try:
            self.bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
            item, menu = Gio.DBusNodeInfo.new_for_xml(XML).interfaces
            self.bus.register_object(ITEM, item, self._item_call, self._item_get, None)
            self.bus.register_object(MENU, menu, self._menu_call, self._menu_get, None)
        except GLib.Error as e:
            log("tray: %s" % e.message)
            return
        self.refresh()
        # The desktop's shell can restart, or an extension be turned on, at any time.
        Gio.bus_watch_name_on_connection(self.bus, WATCHER, Gio.BusNameWatcherFlags.NONE, self._appeared, self._vanished)

    def _appeared(self, bus, name, owner):
        def done(bus, result):
            try:
                bus.call_finish(result)
                self.registered = True
            except GLib.Error as e:
                log("tray: %s" % e.message)
        bus.call(WATCHER, "/StatusNotifierWatcher", WATCHER, "RegisterStatusNotifierItem", GLib.Variant("(s)", (bus.get_unique_name(),)),
                 None, Gio.DBusCallFlags.NONE, 5000, None, done)

    def _vanished(self, bus, name):
        self.registered = False

    def refresh(self):
        """Looks at the menu again, and tells the tray if it says something new."""
        now = list(self.items())
        same = [i and i[0] for i in now] == [i and i[0] for i in self.shown]
        self.shown = now
        if same:
            return
        self.revision += 1
        self.tip = "\n".join(i[0] for i in now if i and not i[1])
        self.bus.emit_signal(None, MENU, "com.canonical.dbusmenu", "LayoutUpdated", GLib.Variant("(ui)", (self.revision, 0)))
        self.bus.emit_signal(None, ITEM, "org.kde.StatusNotifierItem", "NewToolTip", None)

    # ---- The icon ----

    def _item_get(self, bus, sender, path, interface, name):
        return {"Category": GLib.Variant("s", "Hardware"), "Id": GLib.Variant("s", self.id), "Title": GLib.Variant("s", self.title),
                "Status": GLib.Variant("s", "Active"), "WindowId": GLib.Variant("i", 0), "IconName": GLib.Variant("s", self.icon),
                "IconThemePath": GLib.Variant("s", ""), "IconPixmap": self.pixmap,
                "ToolTip": GLib.Variant.new_tuple(GLib.Variant("s", self.icon), self.pixmap, GLib.Variant("s", self.title),
                                                  GLib.Variant("s", GLib.markup_escape_text(self.tip))),
                "ItemIsMenu": GLib.Variant("b", False), "Menu": GLib.Variant("o", MENU)}[name]

    def _item_call(self, bus, sender, path, interface, method, args, call):
        call.return_value(None)
        if method in ("Activate", "SecondaryActivate"):
            self.open()

    # ---- Its menu. An item's id is its place, counted from 1; 0 is the menu itself. ----

    def _menu_get(self, bus, sender, path, interface, name):
        return {"Version": GLib.Variant("u", 3), "TextDirection": GLib.Variant("s", "ltr"), "Status": GLib.Variant("s", "normal"),
                "IconThemePath": GLib.Variant("as", [])}[name]

    def _properties(self, i):
        if i == 0:
            return {"children-display": GLib.Variant("s", "submenu")}
        if not 0 < i <= len(self.shown):
            return {}
        item = self.shown[i - 1]
        if item is None:
            return {"type": GLib.Variant("s", "separator")}
        return {"label": GLib.Variant("s", item[0].replace("_", "__")), "enabled": GLib.Variant("b", item[1] is not None)}

    def _clicked(self, i, event):
        # After replying, as opening a window or quitting can take a while.
        if event == "clicked" and 0 < i <= len(self.shown) and self.shown[i - 1] and self.shown[i - 1][1]:
            work = self.shown[i - 1][1]
            GLib.idle_add(lambda: work() and False)

    def _menu_call(self, bus, sender, path, interface, method, args, call):
        a, out = args.unpack(), None
        everything = range(len(self.shown) + 1)
        if method == "GetLayout":
            inside = [GLib.Variant("(ia{sv}av)", (i, self._properties(i), [])) for i in everything if i] if a[0] == 0 and a[1] != 0 else []
            out = GLib.Variant("(u(ia{sv}av))", (self.revision, (a[0], self._properties(a[0]), inside)))
        elif method == "GetGroupProperties":
            out = GLib.Variant("(a(ia{sv}))", ([(i, self._properties(i)) for i in a[0] or everything if i in everything],))
        elif method == "GetProperty":
            got = self._properties(a[0]).get(a[1])
            if got is None:
                call.return_dbus_error("org.freedesktop.DBus.Error.InvalidArgs", "No such property")
                return
            out = GLib.Variant("(v)", (got,))
        elif method == "Event":
            self._clicked(a[0], a[1])
        elif method == "EventGroup":
            for i, event, _, _ in a[0]:
                self._clicked(i, event)
            out = GLib.Variant("(ai)", ([i for i, *_ in a[0] if i not in everything],))
        elif method == "AboutToShow":
            old = self.revision
            self.refresh()
            out = GLib.Variant("(b)", (self.revision != old,))
        elif method == "AboutToShowGroup":
            old = self.revision
            self.refresh()
            out = GLib.Variant("(aiai)", ([0] if self.revision != old else [], []))
        call.return_value(out)
