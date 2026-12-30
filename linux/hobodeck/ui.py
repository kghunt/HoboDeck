"""The window: Tiles, Alerts, Settings and Connections. Closing it leaves the deck running."""
import copy
import json
import os
import sys
import threading
import time

import gi

gi.require_version("Gtk", "4.0")
gi.require_version("Adw", "1")
from gi.repository import Adw, Gdk, Gio, GLib, GObject, Gtk, Pango

from . import alerts, audio, deck, extras, firmware, gallery, icons, keys, pictures, second, services, sounds, steam, system, tiles, tray, update
from .engine import call_buttons
from .util import Trouble, log, spawn, why

APP_ID = "io.github.kghunt.HoboDeck"
HELP = "https://github.com/kghunt/HoboDeck/blob/main/linux/README.md"
AUTOSTART = os.path.join(GLib.get_user_config_dir(), "autostart", APP_ID + ".desktop")   # so named, or the desktop does not know whose it is
OLD_AUTOSTART = os.path.join(os.path.dirname(AUTOSTART), "hobodeck.desktop")
DAY = 24 * 60 * 60
CSS = """
.second { background: black; }
.tile { border-radius: 10px; padding: 8px; background: #1b1d28; color: white; border: 2px solid transparent; min-width: 118px; min-height: 92px; }
.tile:hover { background: #262937; }
.tile.empty { background: alpha(currentColor, .06); color: alpha(currentColor, .5); border: 2px dashed alpha(currentColor, .2); }
.tile.dim { opacity: .35; }
.tile .name { font-weight: 600; }
.tile .kind { font-size: 80%; opacity: .7; }
.c0 { border-color: rgb(88,101,242); } .c1 { border-color: rgb(240,150,40); } .c2 { border-color: rgb(35,165,90); }
.c3 { border-color: rgb(225,60,65); } .c4 { border-color: rgb(160,95,225); } .c5 { border-color: rgb(30,165,175); }
.tile.chosen { outline: 3px solid @accent_color; outline-offset: 2px; }
.icons button { background: #1b1d28; color: white; min-width: 34px; min-height: 34px; padding: 4px; }
.iconback { background: #1b1d28; border-radius: 6px; padding: 5px; color: white; }
.notice { background: alpha(@warning_color, .18); padding: 8px 14px; }
.code { font-size: 200%; font-weight: 700; letter-spacing: 3px; }
"""


# ---- Small pieces ----

def in_background(work, done):
    """Runs work off the window's thread, then done(result, error) back on it."""
    def run():
        try:
            got, error = work(), None
        except Exception as e:
            log("window: %s: %s" % (type(e).__name__, e))
            got, error = None, str(e) if isinstance(e, (Trouble, OSError)) and not hasattr(e, "code") else why(e)
        GLib.idle_add(lambda: done(got, error) and False)
    spawn(run)


def label(text, *css, wrap=True, **props):
    w = Gtk.Label(label=text, xalign=0, wrap=wrap, **props)
    for c in css:
        w.add_css_class(c)
    return w


def button(text, clicked, *css, **props):
    w = Gtk.Button(valign=Gtk.Align.CENTER, **({"icon_name": text, "tooltip_text": props.pop("tip")} if "tip" in props else {"label": text}), **props)
    for c in css:
        w.add_css_class(c)
    w.connect("clicked", lambda b: clicked())
    return w


def row(title, *widgets, subtitle="", works=None):
    r = Adw.ActionRow(use_markup=False, title=title, subtitle=subtitle)
    for w in widgets:
        r.add_suffix(w)
    if works:
        r.set_activatable_widget(works)
    return r


def switch(title, on, changed, subtitle=""):
    s = Gtk.Switch(active=on, valign=Gtk.Align.CENTER)
    s.connect("notify::active", lambda *a: changed(s.get_active()))
    return row(title, s, subtitle=subtitle, works=s)


def choice(title, options, current, changed, subtitle=""):
    """options are (setting, words). One that is no longer there, such as an unplugged output, is still shown."""
    options = list(options)
    if current not in [v for v, _ in options]:
        options.insert(0, (current, (current.split("|")[-1] or "Choose...") if isinstance(current, str) else "Choose..."))
    d = Gtk.DropDown.new_from_strings([words for _, words in options])
    d.set_valign(Gtk.Align.CENTER)
    d.set_selected([v for v, _ in options].index(current))
    if len(options) > 12:
        try:
            d.set_expression(Gtk.PropertyExpression.new(Gtk.StringObject, None, "string"))
            d.set_enable_search(True)
        except TypeError:
            pass   # Debian 12's Python cannot do this, so there the list has no search box
        if hasattr(d, "set_search_match_mode"):
            d.set_search_match_mode(Gtk.StringFilterMatchMode.SUBSTRING)
    # Long names must not push the window wider.
    small = Gtk.SignalListItemFactory()
    small.connect("setup", lambda f, item: item.set_child(Gtk.Label(xalign=0, ellipsize=Pango.EllipsizeMode.END, max_width_chars=22)))
    small.connect("bind", lambda f, item: item.get_child().set_label(item.get_item().get_string()))
    d.set_factory(small)
    full = Gtk.SignalListItemFactory()
    full.connect("setup", lambda f, item: item.set_child(Gtk.Label(xalign=0)))
    full.connect("bind", lambda f, item: item.get_child().set_label(item.get_item().get_string()))
    d.set_list_factory(full)
    d.connect("notify::selected", lambda *a: changed(options[d.get_selected()][0]) if d.get_selected() < len(options) else None)
    return row(title, d, subtitle=subtitle, works=d)


def slider(title, value, low, high, changed, step=5, words="%d%%"):
    s = Gtk.Scale.new_with_range(Gtk.Orientation.HORIZONTAL, low, high, step)
    s.set_size_request(170, -1)
    s.set_draw_value(True)
    s.set_value_pos(Gtk.PositionType.RIGHT)
    s.set_format_value_func(lambda _, v: words % v)
    s.set_value(value)
    s.connect("value-changed", lambda *a: changed(int(s.get_value())))
    return row(title, s)


def number(title, value, changed, subtitle=""):
    """Seconds, to the hundredth."""
    s = Gtk.SpinButton.new_with_range(0, 600, 0.1)
    s.set_digits(2)
    s.set_valign(Gtk.Align.CENTER)
    s.set_value(value)
    s.connect("value-changed", lambda *a: changed(round(s.get_value(), 2)))
    r = row(title, s, subtitle=subtitle)
    r.spin = s
    return r


def entry(title, text, changed, secret=False):
    e = (Adw.PasswordEntryRow if secret else Adw.EntryRow)(use_markup=False, title=title, text=text)
    e.connect("changed", lambda *a: changed(e.get_text()))
    return e


def writing(text, changed, height=110):
    """A box for several lines."""
    v = Gtk.TextView(monospace=True, wrap_mode=Gtk.WrapMode.WORD_CHAR, top_margin=8, bottom_margin=8, left_margin=8, right_margin=8)
    b = v.get_buffer()
    b.set_text(text)
    b.connect("changed", lambda *a: changed(b.get_text(b.get_start_iter(), b.get_end_iter(), True)))
    s = Gtk.ScrolledWindow(child=v, min_content_height=height, has_frame=True)
    s.set_policy(Gtk.PolicyType.NEVER, Gtk.PolicyType.AUTOMATIC)
    s.view = v
    return s


def group(title="", *rows, subtitle=""):
    g = Adw.PreferencesGroup(title=GLib.markup_escape_text(title), description=GLib.markup_escape_text(subtitle))
    for r in rows:
        g.add(r)
    return g


def picture(spec):
    """An icon setting as something to show, white like on the deck."""
    from PIL import Image
    try:
        im = icons.image(spec) if spec else None
    except Exception as e:
        log("icon: %s" % e)
        im = None
    if im is None:
        return None
    if im.mode == "L":
        white = Image.new("RGBA", im.size, (255, 255, 255, 0))
        white.putalpha(im)
        im = white
    texture = Gdk.MemoryTexture.new(im.width, im.height, Gdk.MemoryFormat.R8G8B8A8, GLib.Bytes.new(im.tobytes()), im.width * 4)
    return texture


def picture_widget(spec, size):
    texture = picture(spec)
    return texture and Gtk.Image(paintable=texture, pixel_size=size)


def clear(box):
    while (c := box.get_first_child()):
        box.remove(c)


def file_filter(name, *patterns):
    f = Gtk.FileFilter(name=name)
    for p in patterns:
        f.add_pattern(p)
    return f


def conditions(engine):
    """What smart tiles and alerts can look at, as (setting, words)."""
    return tiles.IFS + [("scene|" + s, "OBS is showing: " + s) for s in engine.obs.scenes] \
        + [("ha|" + a, "On: " + n) for a, n in engine.home.entities() if a.split(".")[0] not in ("sensor", "climate", "scene", "button", "input_button")]


def launcher():
    if os.path.abspath(__file__).startswith("/usr/"):
        return "hobodeck"
    here = os.path.expanduser("~/.local/bin/hobodeck")
    return '"%s"' % here if os.path.exists(here) else 'env "PYTHONPATH=%s" "%s" -m hobodeck' % (os.path.dirname(os.path.dirname(os.path.abspath(__file__))), sys.executable)


def move_autostart():
    if os.path.exists(OLD_AUTOSTART):
        os.replace(OLD_AUTOSTART, AUTOSTART)


def set_autostart(on):
    if not on:
        if os.path.exists(AUTOSTART):
            os.remove(AUTOSTART)
        return
    os.makedirs(os.path.dirname(AUTOSTART), exist_ok=True)
    with open(AUTOSTART, "w") as f:
        f.write("[Desktop Entry]\nType=Application\nName=HoboDeck\nExec=%s --background\nIcon=%s\nX-GNOME-Autostart-enabled=true\n" % (launcher(), APP_ID))


# ---- The window ----

from . import setups
from .alerts_page import AlertsPage     # which uses the pieces above

class Window(Adw.ApplicationWindow):
    def __init__(self, app, engine):
        super().__init__(application=app, title="HoboDeck", default_width=1120, default_height=720)
        self.engine, self.config = engine, engine.config
        self.deck, self.page, self.slot, self.inner = None, 0, 0, None   # inner: the button being edited inside a submenu
        self.inside = False                                             # the squares show a submenu's buttons
        self.pages, self.waiting, self.live, self.lists = [], 0, [], None
        self.past, self.future, self.before, self.typed_at = [], [], None, (None, 0)   # for undo

        self.stack = Adw.ViewStack()
        header = Adw.HeaderBar(title_widget=Adw.ViewSwitcherTitle(stack=self.stack, title="HoboDeck"))
        menu = Gio.Menu()
        menu.append("Help", "app.help")
        menu.append("Quit (stops the deck)", "app.quit")
        header.pack_end(Gtk.MenuButton(icon_name="open-menu-symbolic", menu_model=menu, tooltip_text="Menu"))
        self.deck_box = Gtk.Box()
        header.pack_start(self.deck_box)

        self.notice = label("", "notice")
        self.notice.set_visible(False)
        self.toasts = Adw.ToastOverlay(child=self.stack, vexpand=True)
        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL)
        for w in (header, self.notice, self.toasts):
            box.append(w)
        self.set_content(box)

        self.tiles_page = Gtk.Box()
        self.settings_page = Adw.Bin()
        self.stack.add_titled_with_icon(self.tiles_page, "tiles", "Tiles", "view-grid-symbolic")
        self.alerts_page = AlertsPage(self)
        self.stack.add_titled_with_icon(self.alerts_page, "alerts", "Alerts", "preferences-system-notifications-symbolic")
        self.stack.add_titled_with_icon(self.settings_page, "settings", "Settings", "emblem-system-symbolic")
        self.stack.add_titled_with_icon(self._connections(), "connections", "Connections", "network-wired-symbolic")
        self._lay_out_tiles()
        self._decks_changed()
        self.timer = GLib.timeout_add(1000, self._tick)
        self.connect("close-request", self._closing)
        self.stack.connect("notify::visible-child-name", lambda *a: self._tick())
        press = Gtk.ShortcutController(propagation_phase=Gtk.PropagationPhase.CAPTURE)    # before a box being typed in takes them for itself
        for shortcut, work in (("<Ctrl>z", self.undo), ("<Ctrl>y", self.redo), ("<Ctrl><Shift>z", self.redo)):
            press.add_shortcut(Gtk.Shortcut.new(Gtk.ShortcutTrigger.parse_string(shortcut), Gtk.CallbackAction.new(lambda *a, w=work: self._on_tiles() and (w() or True))))
        self.add_controller(press)
        self._tick()

    def _closing(self, *a):
        self.commit()
        self.alerts_page.commit()
        GLib.source_remove(self.timer)
        self.engine.obs.wanted = False
        self.config.flush()
        return False

    def toast(self, text):
        self.toasts.add_toast(Adw.Toast(title=GLib.markup_escape_text(text)))

    def ask(self, title, text, yes, then, danger=False, extra=None, show=True):
        d = Adw.MessageDialog(transient_for=self, heading=title, body=text, extra_child=extra)
        d.add_response("no", "Cancel")
        d.add_response("yes", yes)
        d.set_response_appearance("yes", Adw.ResponseAppearance.DESTRUCTIVE if danger else Adw.ResponseAppearance.SUGGESTED)
        d.set_default_response("yes")
        d.set_close_response("no")
        d.connect("response", lambda _, r: then() if r == "yes" else None)
        if show:
            d.present()
        return d

    def ask_name(self, title, text, yes, then):
        e = Gtk.Entry(text=text, activates_default=True, max_length=22)
        self.ask(title, "", yes, lambda: e.get_text().strip() and then(e.get_text().strip()), extra=e)
        e.grab_focus()

    def choose_file(self, title, then, *filters, save=None):
        d = Gtk.FileChooserNative(title=title, transient_for=self, action=Gtk.FileChooserAction.SAVE if save else Gtk.FileChooserAction.OPEN)
        for f in filters:
            d.add_filter(f)
        if save:
            d.set_current_name(save)
        d.connect("response", lambda _, r: then(d.get_file().get_path()) if r == Gtk.ResponseType.ACCEPT and d.get_file() and d.get_file().get_path() else None)
        self.dialog = d   # it is not kept alive otherwise
        d.show()

    # ---- What changes by itself ----

    def _tick(self):
        e = self.engine
        connected = e.decks.now()
        problem = e.decks.problem if not connected else None
        if not problem and not keys.allowed() and any(t["Kind"] in ("keys", "macro", "toggle") for t in tiles.every_tile(self.config["Pages"])):
            problem = "Keyboard shortcuts have no permission to press keys. Sign out and in again. If that does not help, install HoboDeck again."
        if not problem and not connected:
            problem = "No deck is connected. Plug one in, or set up your pages now and they will be there when you do. A new board needs its firmware first: see Settings."
        self.notice.set_visible(bool(problem))
        self.notice.set_label(problem or "")
        now = (sorted(self.config["Screens"]), [d.view.id for d in connected])
        if now != self.known:
            self._decks_changed()
        for update in self.live:
            update()
        self.alerts_page.tick()
        e.obs.wanted = self.stack.get_visible_child_name() == "connections" or (self.chosen() or {}).get("Kind") == "obs"
        # Lists that come from elsewhere, such as OBS scenes, may arrive after the editor was drawn.
        if self.lists and self.stack.get_visible_child_name() == "tiles":
            get, seen = self.lists
            if get() != seen and not isinstance(self.get_focus(), (Gtk.Text, Gtk.TextView)):
                self._draw_editor()
        return True

    def _decks_changed(self):
        on = [d.view.id for d in self.engine.decks.now()]
        self.known = (sorted(self.config["Screens"]), on)
        ids = self.known[0]
        if self.deck not in ids:
            self.deck = on[0] if on else ids[0] if ids else None
        clear(self.deck_box)
        self.send_button.set_visible(len(ids) > 1)
        if len(ids) > 1:
            d = Gtk.DropDown.new_from_strings([self.deck_name(i) + ("" if i in on else " (unplugged)") for i in ids])
            d.set_selected(ids.index(self.deck))
            d.connect("notify::selected", lambda *a: self._choose_deck(ids[d.get_selected()]))
            self.deck_box.append(d)
        self._choose_deck(self.deck)

    def deck_name(self, i):
        return self.config.screen(i)["Name"] or "Deck " + i[-4:]

    def _choose_deck(self, i):
        self.commit()
        same = i == self.deck and self.pages
        self.deck = i
        self.profile = self.config.profile_of(i)
        self.pages = self.config.pages_copy(self.profile)
        if not same:
            self.past, self.future, self.before = [], [], copy.deepcopy(self.pages)     # undo is for the deck on show
            self._show_undo()
            self.page = self.slot = 0
            self.inner, self.inside = None, False
        elif len([p for p in self.before if p["Discord"]]) != len([p for p in self.pages if p["Discord"]]):
            # Discord has just been set up, which there is no undoing here.
            self.past, self.future, self.before, self.page, self.inner, self.inside = [], [], copy.deepcopy(self.pages), 0, None, False
            self._show_undo()
        self._draw_pages()
        self.settings_page.set_child(self._settings())

    # ---- Tiles ----

    def _lay_out_tiles(self):
        self.page_list = Gtk.ListBox(selection_mode=Gtk.SelectionMode.SINGLE)
        self.page_list.add_css_class("navigation-sidebar")
        self.page_list.connect("row-selected", lambda _, r: self._choose_page(r.get_index()) if r and not self.drawing else None)
        tools = Gtk.Box(spacing=2, halign=Gtk.Align.CENTER, margin_bottom=6)
        self.not_discord = []       # what cannot be done to the Discord page
        for icon, tip, work in (("list-add-symbolic", "Add a page", self._add_page), ("document-edit-symbolic", "Rename", self._rename_page),
                                ("go-up-symbolic", "Move up", lambda: self._move_page(-1)), ("go-down-symbolic", "Move down", lambda: self._move_page(1)),
                                ("user-trash-symbolic", "Delete", self._delete_page)):
            b = button(icon, work, "flat", tip=tip)
            tools.append(b)
            if work in (self._rename_page, self._delete_page):
                self.not_discord.append(b)
        ready = button("Ready-made pages...", lambda: gallery.choose(self), "flat", tooltip_text="Add a page for an app you use")
        files = Gtk.Box(spacing=6, halign=Gtk.Align.CENTER, margin_bottom=10)
        files.append(button("Open...", self._open_pages, "flat", tooltip_text="Add the pages in a .hobodeck file"))
        files.append(button("Save...", self._save_pages, "flat", tooltip_text="Save pages to a .hobodeck file"))
        self.send_button = button("send-to-symbolic", self._send_page, "flat", tip="Copy or move this page to another deck")
        tools.append(self.send_button)
        self.undo_button = button("edit-undo-symbolic", self.undo, "flat", tip="Undo (Ctrl+Z)")
        self.redo_button = button("edit-redo-symbolic", self.redo, "flat", tip="Redo (Ctrl+Y)")
        back = Gtk.Box(spacing=2, halign=Gtk.Align.END)
        back.append(self.undo_button)
        back.append(self.redo_button)
        side = Gtk.Box(orientation=Gtk.Orientation.VERTICAL)
        side.set_size_request(190, -1)
        for w in (Gtk.ScrolledWindow(child=self.page_list, vexpand=True, hscrollbar_policy=Gtk.PolicyType.NEVER), tools, ready, files):
            side.append(w)

        self.grid = Gtk.Grid(row_spacing=10, column_spacing=10, row_homogeneous=True, column_homogeneous=True, halign=Gtk.Align.CENTER)
        self._make_squares()
        self.under = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=12)
        middle = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=18, margin_top=20, margin_bottom=20, margin_start=20, margin_end=20, hexpand=True)
        middle.append(back)
        middle.append(self.no_pages)
        middle.append(self.grid)
        middle.append(self.under)
        self.editor = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=14, margin_top=20, margin_bottom=20, margin_start=16, margin_end=16)
        self.editor.set_size_request(370, -1)
        for w in (side, Gtk.Separator(), Gtk.ScrolledWindow(child=middle, hexpand=True, hscrollbar_policy=Gtk.PolicyType.NEVER), Gtk.Separator(),
                  Gtk.ScrolledWindow(child=self.editor, hscrollbar_policy=Gtk.PolicyType.NEVER)):
            self.tiles_page.append(w)

    def commit(self):
        """Saves what has been typed."""
        if self.waiting:
            GLib.source_remove(self.waiting)
            self.waiting = 0
            self._save()

    def _save(self):
        self._remember()
        self.config.set_pages(self.profile, self.pages)
        self.engine.pages_changed()

    # ---- Undo ----

    MOST_STEPS = 100

    def _on_tiles(self):
        return self.stack.get_visible_child_name() == "tiles"

    def _remember(self):
        """Called with each change. Letters typed one after another in one place are undone together."""
        if self.pages != self.before:
            place, now = (self.page, self.slot, self.inner), time.monotonic()
            typing = isinstance(self.get_focus(), (Gtk.Text, Gtk.TextView))
            if not (typing and self.past and self.typed_at[0] == place and now - self.typed_at[1] < 1.5):
                self.past = (self.past + [(self.before, self.page, self.slot)])[-self.MOST_STEPS:]
            self.typed_at = (place if typing else None, now)
            self.future = []
            self.before = copy.deepcopy(self.pages)
        self._show_undo()

    def _show_undo(self):
        self.undo_button.set_sensitive(bool(self.past))
        self.redo_button.set_sensitive(bool(self.future))

    def undo(self):
        self.commit()
        self._step(self.past, self.future)

    def redo(self):
        self.commit()
        self._step(self.future, self.past)

    def _step(self, from_, to):
        """Takes a step from one list, leaving the way back in the other."""
        if not from_:
            return
        pages, self.page, self.slot = from_.pop()
        to.append((self.pages, self.page, self.slot))
        self.pages, self.before = pages, copy.deepcopy(pages)
        self.inner, self.inside, self.typed_at = None, False, (None, 0)
        self._save()
        self._draw_pages()
        self._on_deck()

    def changed(self, typing=False, squares=True):
        """A tile was changed. While typing the deck waits for a pause, so that half an address is never fetched."""
        if self.waiting:
            GLib.source_remove(self.waiting)
            self.waiting = 0
        if typing:
            self.waiting = GLib.timeout_add(700, self._typed)
        else:
            self._save()
        if squares:
            self._draw_squares()

    def _typed(self):
        self.waiting = 0
        self._save()
        return False

    def here(self):
        return self.pages[self.page] if self.page < len(self.pages) else None

    def on_discord(self):
        """Is this the Discord page? The call fills that, but for its last square."""
        p = self.here()
        return bool(p and p["Discord"])

    def opener(self):
        p = self.here()
        return p["Tiles"][self.slot] if p else None

    def chosen(self):
        t = self.opener()
        return t if not t or self.inner is None else t["Sub"][self.inner]

    def _on_deck(self):
        if self.deck:
            self.engine.show_page(self.deck, self.page, self.slot if self.inside else None)

    def _draw_pages(self):
        self.drawing = True
        clear(self.page_list)
        self.page = min(self.page, max(0, len(self.pages) - 1))
        for i, p in enumerate(self.pages):
            r = Gtk.ListBoxRow(child=label(p["Name"] + (" (hidden)" if p["Hidden"] else "") + ("  \u2605" if p["First"] else ""), wrap=False, ellipsize=Pango.EllipsizeMode.END, margin_top=8, margin_bottom=8))
            drop = Gtk.DropTarget.new(GObject.TYPE_STRING, Gdk.DragAction.MOVE)
            drop.connect("drop", lambda _, v, x, y, to=i: self._move_tile(int(v), to))
            r.add_controller(drop)
            self.page_list.append(r)
        self.page_list.select_row(self.page_list.get_row_at_index(self.page))
        self.drawing = False
        self._draw_page()

    def _draw_page(self):
        if self.on_discord():
            self.slot = tiles.OWN
        for b in self.not_discord:
            b.set_sensitive(not self.on_discord())
        self._draw_squares()
        self._draw_under()
        self._draw_editor()

    def _choose_page(self, i):
        self.commit()
        self.page, self.slot, self.inner, self.inside = i, 0, None, False
        self._draw_page()
        self._on_deck()

    def _portrait(self):
        return self.config.screen(self.deck)["Rotation"] % 2 == 0

    def _make_squares(self):
        """The six squares stay for good and only change what they show: GTK loses track of the pointer
        when a button, or what is in it, is replaced by its own click."""
        self.squares, self.inners = [], [None] * 6
        for s in range(6):
            box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=4, valign=Gtk.Align.CENTER)
            b = Gtk.Button(child=box)
            b.image = Gtk.Image(pixel_size=32)
            b.name = Gtk.Label(ellipsize=Pango.EllipsizeMode.END, max_width_chars=13, css_classes=["name"])
            b.kind = Gtk.Label(ellipsize=Pango.EllipsizeMode.END, max_width_chars=16, css_classes=["kind"])
            for w in (b.image, b.name, b.kind):
                box.append(w)
            b.connect("clicked", lambda _, s=s: self._choose_square(s, self.inners[s]))
            drag = Gtk.DragSource(actions=Gdk.DragAction.MOVE)
            drag.set_propagation_phase(Gtk.PropagationPhase.CAPTURE)   # before the button takes the press for itself
            drag.connect("prepare", lambda _, x, y, s=s: None if self.inside or (self.on_discord() and s != tiles.OWN) else Gdk.ContentProvider.new_for_value(str(s)))
            b.add_controller(drag)
            drop = Gtk.DropTarget.new(GObject.TYPE_STRING, Gdk.DragAction.MOVE)
            drop.connect("drop", lambda _, v, x, y, s=s: not self.inside and self._swap(int(v), s))
            b.add_controller(drop)
            self.squares.append(b)
        self.no_pages = label("There are no pages. Add one with +.", "dim-label")
        self.cols = 0

    def _draw_squares(self):
        p = self.here()
        self.grid.set_visible(p is not None)
        self.no_pages.set_visible(p is None)
        if not p:
            return
        cols = 2 if self._portrait() else 3
        if cols != self.cols:
            for s, b in enumerate(self.squares):
                if self.cols:
                    self.grid.remove(b)
                self.grid.attach(b, s % cols, s // cols, 1, 1)
            self.cols = cols
        menu = tiles.submenu_slots(self.slot, self.opener()["Arg"], self._portrait()) if self.inside else []
        call = call_buttons(1, *(tiles.shows(p, e) for e in ("game", "mic", "whisper", "music")), bool(p["Tiles"][tiles.OWN]["Kind"])) if p["Discord"] else ()
        for s, b in enumerate(self.squares):
            inner = self.inners[s] = menu.index(s) if s in menu else None
            if p["Discord"] and s != tiles.OWN and inner is None:
                # What the call puts there, more or less: it depends on who is in it.
                what = dict(zip(call, ("Mic", "Whisper", "Music", "Game"))).get(s, "People in call")
                b.set_css_classes(["tile", "empty", "dim"])
                b.set_sensitive(False)
                b.image.set_visible(False)
                b.name.set_visible(True)
                b.name.set_label(what)
                b.kind.set_visible(False)
                b.set_tooltip_text("Filled by your call")
                continue
            t = p["Tiles"][s] if inner is None else self.opener()["Sub"][inner]
            filled = inner is None and p["Live"] and not t["Kind"]
            css = ["tile", "c%d" % t["Colour"] if t["Kind"] else "empty"]
            dim = self.inside and inner is None and s != self.slot
            if dim:
                css.append("dim")
            if (inner == self.inner and inner is not None) or (not self.inside and s == self.slot):
                css.append("chosen")
            b.set_css_classes(css)
            b.set_sensitive(not dim)
            self._show_face(b, t)
            b.set_tooltip_text("Back to the page" if self.inside and s == self.slot else tiles.NAMES[t["Kind"]])
            if filled:
                b.image.set_visible(False)
                b.name.set_label(self.engine.live.name_of(p["Live"]))
                b.name.set_visible(True)
                b.set_tooltip_text("Filled by %s, unless you give it a tile" % self.engine.live.name_of(p["Live"]))

    @staticmethod
    def _show_face(b, t):
        image = icons.resolve(t) if t["Kind"] and t["Kind"] not in tiles.VOLUMES else None
        texture = image and picture(image)
        if not t["Kind"]:
            b.image.set_from_icon_name("list-add-symbolic")
        elif texture:
            b.image.set_from_paintable(texture)
        fills = bool(texture) and pictures.full(image)
        b.image.set_pixel_size(80 if fills else 32)
        b.image.set_visible(bool(texture) or not t["Kind"])
        b.name.set_label(tiles.label(t) if t["Kind"] else "")
        b.name.set_visible(bool(t["Kind"]) and not fills)
        b.kind.set_label(tiles.NAMES[t["Kind"]].split(" (")[0])
        b.kind.set_visible(bool(t["Kind"]) and not texture)

    def _choose_square(self, s, inner):
        self.commit()
        if self.inside and s == self.slot:
            self.inside, self.inner = False, None
        elif self.inside:
            self.inner = inner
        else:
            self.slot = s
        self._draw_squares()
        self._draw_editor()
        self._on_deck()

    def _swap(self, a, b):
        self.commit()
        t = self.here()["Tiles"]
        if a == b or self.on_discord():
            return True
        t[a], t[b] = t[b], t[a]
        place = self.config.place_of(self.profile, self.page)
        self.engine.swap_state("p%ds%d" % (place, a), "p%ds%d" % (place, b))
        self.slot = b
        self.changed()
        self._draw_editor()
        return True

    def _move_tile(self, s, to):
        """A tile was dropped on another page's name."""
        self.commit()
        free = next((i for i, t in enumerate(self.pages[to]["Tiles"]) if not t["Kind"] and (i == tiles.OWN or not self.pages[to]["Discord"])), None)
        if to == self.page or not self.here()["Tiles"][s]["Kind"]:
            return True
        if free is None:
            self.toast("%s has no empty square" % self.pages[to]["Name"])
            return True
        self.pages[to]["Tiles"][free] = self.here()["Tiles"][s]
        self.here()["Tiles"][s] = tiles.new_tile()
        self.changed()
        self._draw_editor()
        return True

    def _draw_under(self):
        clear(self.under)
        p = self.here()
        rows = []
        if p:
            def first(on):
                for o in self.pages:
                    o["First"] = on and o is p
                self.changed(squares=False)
                GLib.idle_add(lambda: self._draw_pages() and False)

            def games(text):
                p["Games"] = text
                only.set_visible(bool(text.strip()))
                self.changed(typing=True, squares=False)

            def only_open(on):
                p["OnlyOpen"] = on
                self.changed(squares=False)
            only = switch("Skip this page unless one of them is open", p["OnlyOpen"], only_open, "Turning the page on the deck leaves it out until then.")
            only.set_visible(bool(p["Games"].strip()))
            shown = entry("Show with these apps (commas between)", p["Games"], games)

            def add_current():
                g, name = self.engine.games.current, self.engine.epic.now_playing()
                if not g and not name:
                    self.toast("No game is running")
                elif not g:
                    if not tiles.plays(p, name):
                        shown.set_text(", ".join(x for x in (shown.get_text().strip(" ,"), name) if x))
                elif not tiles.plays(p, g["name"]) and not tiles.plays(p, g["exe"]):
                    shown.set_text(", ".join(x for x in (shown.get_text().strip(" ,"), g["name"].replace(",", "")) if x))
            shown.add_suffix(button("list-add-symbolic", add_current, "flat", tip="Add the game running now"))
            start = switch("Start on this page", p["First"], first)
            sources = self.engine.live.sources()
            if p["Live"] not in dict(sources):
                sources.append((p["Live"], self.engine.live.name_of(p["Live"])))

            def fill(source):
                p["Live"] = source
                self.changed()
                self._draw_squares()
                GLib.idle_add(lambda: self._draw_under() and False)
            rows = [start, shown, only, choice("Fill empty squares", sources, p["Live"], fill)]
        if self.on_discord():
            def on_deck(on):
                p["Hidden"] = not on
                self.changed(squares=False)
                GLib.idle_add(lambda: self._draw_pages() and False)

            def extra(e):
                def change(on):
                    tiles.show(p, e, on)
                    self.changed()
                return change
            start.set_sensitive(not p["Hidden"])
            rows = [switch("Show it on the deck", not p["Hidden"], on_deck, "Your Discord tiles on other pages work either way."), start] + [
                switch(title, tiles.shows(p, e), extra(e), about) for e, title, about in (
                    ("mic", "Mic mute tile", "During a call, while there is a free square."),
                    ("whisper", "Whisper tile", "Without it, or without a free square, Whisper is in the deck's top bar."),
                    ("game", "Game volume", "The game being played, while there is one."),
                    ("music", "Music or browser volume", "Whichever is playing, while there is a free square."))] + [shown]
        self.under.append(group("Page" if p else "", *rows))
        self.under.append(label("Your call fills this page by itself, people first. The last square is yours: give it any tile, or a submenu full of them." if self.on_discord()
                                else "Your scripts fill the empty squares: hobodeck --tile \"Name\" \"Value\" --page \"%s\". Tiles you add keep theirs." % p["Name"] if p and p["Live"] == "script"
                                else "The empty squares fill themselves. Tiles you add keep their squares, and the list has the rest." if p and p["Live"] else "Drag a square onto another to swap them, or onto a page's name to move it there.", "dim-label", "caption"))

    # ---- Pages ----

    def _add_page(self):
        def add(name):
            self.commit()
            self.pages = tiles.add_pages(self.pages, [tiles.normalise_page({"Name": name})])
            self.page, self.slot, self.inner, self.inside = len(self.pages) - 1, 0, None, False
            self.changed(squares=False)
            self._draw_pages()
            self._on_deck()
        self.ask_name("New page", "Page %d" % (len(self.pages) + 1), "Add", add)

    def _rename_page(self):
        if not self.here() or self.on_discord():
            return
        old = self.here()["Name"]

        def rename(name):
            self.commit()
            if name != old and name in [p["Name"] for p in self.pages]:
                self.toast("There is already a page called " + name)
                return
            self.here()["Name"] = name
            for t in tiles.every_tile(self.pages):
                if t["Kind"] == "page" and t["Arg"] == "go|" + old:
                    t["Arg"] = "go|" + name
            if self.deck and self.config.screen(self.deck)["Start"] == "go|" + old:
                self.config.change_screen(self.deck, Start="go|" + name)
            if self.deck and self.config.screen(self.deck)["Offline"] == "go|" + old:
                self.config.change_screen(self.deck, Offline="go|" + name)
            self.changed(squares=False)
            self._draw_pages()
        self.ask_name("Rename page", old, "Rename", rename)

    def _delete_page(self):
        if not self.here() or self.on_discord():
            return

        def delete():
            self.commit()
            del self.pages[self.page]
            self.slot, self.inner, self.inside = 0, None, False
            self.changed(squares=False)
            self._draw_pages()
        self.ask("Delete %s?" % self.here()["Name"], "Its tiles go with it.", "Delete", delete, danger=True)

    def _move_page(self, by):
        to = self.page + by
        if self.here() and 0 <= to < len(self.pages):
            self.commit()
            self.pages[self.page], self.pages[to] = self.pages[to], self.pages[self.page]
            self.page = to
            self.changed(squares=False)
            self._draw_pages()
            self._on_deck()

    def _send_page(self):
        """Puts this page after another deck's own."""
        if not self.here():
            return
        others = [i for i in self.known[0] if self.config.profile_of(i) != self.profile]
        if not others:
            self.toast("The decks already share their pages")
            return
        which = Gtk.DropDown.new_from_strings([self.deck_name(i) for i in others])
        its = self.on_discord()
        move = Gtk.CheckButton(label="Remove it from this deck", visible=not its)
        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=8)
        box.append(which)
        box.append(move)

        def send():
            self.commit()
            to, name = others[which.get_selected()], self.here()["Name"]
            now = self.config.send_page(self.here(), to)
            if move.get_active() and not its:
                del self.pages[self.page]
                self.slot, self.inner, self.inside = 0, None, False
            self.changed(squares=False)
            self._draw_pages()
            self.toast("%s is on %s" % (name, self.deck_name(to)) + ("" if now == name else " as %s, as it already has a page of that name" % now))
        self.ask("Copy %s to another deck" % self.here()["Name"], "Its settings and your square go on that deck's own Discord page." if its else "It goes after the pages that deck has now.", "Copy", send, extra=box)

    def _save_pages(self):
        self.commit()
        if not self.pages:
            return
        only = Gtk.CheckButton(label="Only this page")
        private = tiles.private_tiles(self.pages)
        leave = Gtk.CheckButton(label="Leave out what web, webhook, macro and toggle tiles say", active=True, visible=bool(private))
        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=8)
        box.append(only)
        box.append(leave)

        def save():
            pages = [self.here()] if only.get_active() else self.pages

            def write(path):
                try:
                    with open(path if path.endswith(".hobodeck") else path + ".hobodeck", "w", encoding="utf-8") as f:
                        json.dump(tiles.page_file(pages, leave.get_active()), f, indent=1)
                    self.toast("Saved")
                except OSError as e:
                    self.toast(str(e))
            self.choose_file("Save pages", write, save=(self.here()["Name"] if only.get_active() else "My pages").replace("/", "-") + ".hobodeck")
        self.ask("Save pages", "To back them up, move them to another PC or share them." + (" Some tiles may hold passwords or private addresses, so think before sharing those." if private else ""),
                 "Save...", save, extra=box)

    def put_pages(self, pages, ready=True):
        """Adds pages after yours. ready: from the ready-made ones."""
        self.commit()
        its, mine = (next((p for p in all_ if p.get("Discord")), None) for all_ in (pages, self.pages))
        pages = [p for p in pages if not p.get("Discord")]
        if not pages:       # a file with only a Discord page is for the one here
            if not mine:
                self.toast("Set up Discord on the Connections page first, then open it again")
                return
            self.page = self.pages.index(mine)
            self.pages[self.page] = {**copy.deepcopy(its), "First": mine["First"]}
            self.inner, self.inside = None, False
            self.changed(squares=False)
            self._draw_pages()
            self._on_deck()
            return
        had = next((y for y in (gallery.before(self.pages, p) for p in pages) if y), None) if ready else None
        self.page = len(self.pages)
        self.slot, self.inner, self.inside = 0, None, False
        self.pages = tiles.add_pages(self.pages, pages)
        self.changed(squares=False)
        self._draw_pages()
        self._on_deck()
        if had:
            self.toast("Your page %s already shows with this app, so it still comes up instead" % had["Name"])

    def _open_pages(self):
        def read(path):
            try:
                if os.path.getsize(path) > 20 << 20:
                    raise ValueError("too big")
                with open(path, encoding="utf-8-sig") as f:
                    pages = tiles.read_page_file(json.load(f))
            except (OSError, ValueError) as e:
                log("page file: %s" % e)
                self.toast("That is not a HoboDeck page file")
                return

            def add():
                if quiet and quiet.get_active():
                    for t in alone:
                        t["Auto"] = False
                self.put_pages(pages, False)
            acts = tiles.acting_tiles(pages)
            text = "It has: " + ", ".join(p["Name"] for p in pages) + "."
            if acts:
                shown = "\n".join("\u2022 %s: %s" % (tiles.NAMES[t["Kind"]].split(" (")[0], t["Arg"].strip().replace("\n", "; ")[:90]) for t in acts[:12])
                text += "\n\nThese tiles run or send things when tapped. Only add them if you trust where the file came from.\n\n" + shown + ("\n...and %d more" % (len(acts) - 12) if len(acts) > 12 else "")
            alone = tiles.self_acting(pages)
            quiet = Gtk.CheckButton(label="Have the %d that act by themselves wait for a tap" % len(alone), active=True) if alone else None
            self.ask("Add %d page%s?" % (len(pages), "" if len(pages) == 1 else "s"), text, "Add", add, extra=quiet)
        self.choose_file("Open pages", read, file_filter("HoboDeck pages", "*.hobodeck"))

    # ---- One tile ----

    def _draw_editor(self):
        clear(self.editor)
        self.lists = None
        t = self.chosen()
        if not t:
            if self.here():
                self.editor.append(label("Choose one of the submenu's squares.", "dim-label"))
            return
        inside = self.inner is not None

        def kind(k):
            hold, twice = (t["Hold"], t["Double"]) if tiles.can_hold(k) else (None, None)
            keep = t["Label"]
            fresh = {**tiles.new_tile(k, label=keep), "Hold": hold, "Double": twice}
            if k == "submenu" and self.on_discord() and not inside:
                fresh.update(Arg="page", Sub=tiles.call_tiles())
            t.clear()
            t.update(tiles.normalise_tile(fresh, inside))
            self.changed()
            GLib.idle_add(lambda: self._draw_editor() and False)
        kinds = [(k, n) for k, n, _ in tiles.KINDS if not (inside and k in tiles.MENUS)]
        what = group("Square" if not inside else "Submenu button", choice("What it does", kinds, t["Kind"], kind))
        self.editor.append(what)
        if not t["Kind"]:
            if self.on_discord() and not inside:
                self.editor.append(label("This square is yours. Choose Submenu to start with mic, whisper, stream, deafen and leave, then change any of them. While it is "
                                         "empty, the game being played goes here.", "dim-label", "caption"))
            return

        def name(text):
            t["Label"] = text
            self.changed(typing=True)
        look = group("", entry("Label (blank for the usual one)", t["Label"], name))

        def colour(c):
            t["Colour"] = c
            self.changed()
        look.add(choice("Colour", list(enumerate(tiles.COLOURS)), t["Colour"], colour))
        if tiles.can_hold(t["Kind"], t["Arg"]):
            look.add(self._icon_row(t))
        for w in self._setting(t, what):
            self.editor.append(w)
        self.editor.append(look)

        if tiles.can_hold(t["Kind"], t["Arg"]):
            kinds = [(k, "Nothing more" if not k else tiles.NAMES[k]) for k in tiles.HOLD_KINDS]
            for which, title in (("Hold", "When held"), ("Double", "When tapped twice quickly")):
                def second(k, which=which):
                    t[which] = tiles.new_tile(k) if k else None
                    self.changed()
                    GLib.idle_add(lambda: self._draw_editor() and False)
                part = group(title, choice("What it does", kinds, t[which]["Kind"] if t[which] else "", second))
                self.editor.append(part)
                if t[which]:
                    for w in self._setting(t[which], part):
                        self.editor.append(w)

    def _icon_row(self, t):
        shown = Adw.Bin(valign=Gtk.Align.CENTER)
        pop = Gtk.Popover()
        flow = Gtk.FlowBox(max_children_per_line=8, min_children_per_line=8, selection_mode=Gtk.SelectionMode.NONE)
        flow.add_css_class("icons")

        def draw():
            image = picture_widget(icons.resolve(t), 24)
            shown.set_child(image or label("None", "dim-label"))
            shown.set_css_classes(["icons"])

        def pick(spec):
            t["Icon"] = spec
            pop.popdown()
            draw()
            self.changed()

        def fill(*a):
            if flow.get_first_child():
                return
            for code, title, _ in icons.SYMBOLS:
                b = Gtk.Button(child=picture_widget("g:" + code, 22), tooltip_text=title)
                b.add_css_class("flat")
                b.connect("clicked", lambda _, c="g:" + code: pick(c))
                flow.append(b)

        def own(fill):
            def read(path):
                try:
                    pick(icons.from_file(path, fill))
                except Exception as e:
                    log("picture: %s" % e)
                    self.toast("That picture could not be read")
            pop.popdown()
            self.choose_file("Choose a picture", read, file_filter("Pictures", "*.png", "*.jpg", "*.jpeg", "*.gif", "*.bmp", "*.webp", "*.ico", "*.svg"))
        top = Gtk.Box(spacing=6)
        for text, work in (("Usual", lambda: pick("auto")), ("None", lambda: pick("")), ("Picture...", lambda: own(False)), ("Fill the tile...", lambda: own(True))):
            top.append(button(text, work))
        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=8)
        box.append(top)
        box.append(Gtk.ScrolledWindow(child=flow, min_content_height=300, min_content_width=360, hscrollbar_policy=Gtk.PolicyType.NEVER))
        pop.set_child(box)
        pop.connect("map", fill)
        choose = Gtk.MenuButton(label="Choose", popover=pop, valign=Gtk.Align.CENTER)
        draw()
        dark = Gtk.Box(valign=Gtk.Align.CENTER)
        dark.append(shown)
        dark.add_css_class("tile")
        dark.set_css_classes(["iconback"])
        return row("Icon", dark, choose)

    def _examples(self, t):
        """A menu of ready-made settings."""
        pop = Gtk.Popover()
        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL)
        pop.set_child(box)

        def use(arg, name):
            t["Arg"] = arg
            if t is self.chosen():
                t["Label"] = name
            pop.popdown()
            self.changed()
            GLib.idle_add(lambda: self._draw_editor() and False)
        for title, arg, name in tiles.EXAMPLES[t["Kind"]]:
            b = button(title, lambda a=arg, n=name: use(a, n), "flat")
            b.get_child().set_xalign(0)
            box.append(b)
        return Gtk.MenuButton(label="Examples", popover=pop, halign=Gtk.Align.START, valign=Gtk.Align.CENTER)

    def _setting(self, t, g):
        """The rows for a tile's own setting. They go in the group g; anything too big for a row is returned."""
        kind, e, more = t["Kind"], self.engine, []

        def arg(value, typing=False):
            t["Arg"] = value
            self.changed(typing=typing)

        def again(value):
            arg(value)
            GLib.idle_add(lambda: self._draw_editor() and False)

        def note(text):
            more.append(label(text, "dim-label", "caption"))
        typed = lambda text: arg(text, True)
        if setups.setting(self, t, g, arg, again, typed, note):
            pass
        elif kind == "fan":
            found = system.fans()
            g.add(choice("Fan", found, t["Arg"], arg))
            if not found:
                note("This PC does not report any fans. Some boards need a kernel module such as nct6775.")
        elif kind in ("gtemp", "vram", "gpu"):
            note("Read from AMD and NVIDIA cards. Intel graphics only report how busy they are.")
        elif kind == "ping":
            g.add(entry("Address", t["Arg"], typed))
        elif kind == "keys":
            shortcut = entry("Shortcut, such as Ctrl+Shift+M", t["Arg"], typed)
            wrong = label("", "error", "caption")
            check = lambda *a: wrong.set_label("" if not shortcut.get_text().strip() or keys.parse(shortcut.get_text()) else "That shortcut is not understood")
            shortcut.connect("changed", check)
            check()
            g.add(shortcut)
            more.append(wrong)
        elif kind == "media":
            g.add(choice("Button", tiles.MEDIA, t["Arg"], arg))
        elif kind == "audioout":
            chosen = [x for x in t["Arg"].split("\n") if x]

            def output(name, on):
                here = [s["name"] for s in e.audio.sinks]
                now = set(t["Arg"].split("\n")) - {""}
                now = now | {name} if on else now - {name}
                arg("\n".join([n for n in here if n in now] + sorted(now - set(here))))
            sinks = [(s["name"], s["title"]) for s in e.audio.sinks if s["name"] != audio.CallAudio.SINK]
            for n, title in sinks + [(c, c + " (unplugged)") for c in chosen if c not in [n for n, _ in sinks]]:
                g.add(switch(title, n in chosen, lambda on, n=n: output(n, on)))
            note("Each tap moves the sound to the next of these.")
            self.lists = (lambda: [s["name"] for s in e.audio.sinks], [s["name"] for s in e.audio.sinks])
        elif kind == "appvol":
            now = [("", "Whichever is playing")] + [("%s|%s" % (a["exe"], a["name"]), a["name"]) for a in e.audio.apps]
            g.add(choice("App", now, t["Arg"], again))
            g.add(entry("Or its program, such as firefox", t["Arg"].split("|")[0], typed))
            note("Apps are listed while they are playing something.")
        elif kind == "open":
            where = entry("App, file, folder, address or command", t["Arg"], typed)
            where.add_suffix(button("document-open-symbolic", lambda: self.choose_file("Open", lambda p: where.set_text(p)), "flat", tip="Choose a file"))
            g.add(where)
            apps = sorted({a.get_id(): a.get_display_name() for a in Gio.AppInfo.get_all() if a.should_show() and a.get_id()}.items(), key=lambda a: a[1].lower())
            g.add(choice("Or an app", [("", "Choose...")] + apps, t["Arg"] if t["Arg"] in dict(apps) else "", lambda a: a and where.set_text(a)))
        elif kind == "countdown":
            g.add(entry("How long, such as 5:00, 90 or 1.5h", t["Arg"], typed))
        elif kind in ("macro", "toggle", "web", "webhook"):
            more.append(label({"macro": "Steps, one to a line: keys, hold, wait, type, open, media, mute, mic", "web": "The address or file, then what to show from it, then a second value underneath",
                               "toggle": "Steps to turn it on, then --- and the steps to turn it off", "webhook": "POST and the address, any headers, an empty line, then what to send"}[kind], "dim-label", "caption"))
            wrong = label("", "error", "caption")

            def check():
                bad = extras.problem(t["Arg"]) if kind in ("macro", "toggle") and t["Arg"].strip() else None
                wrong.set_label("Not understood: " + bad if bad else "")

            def wrote(text):
                typed(text)
                check()
            check()
            steps = writing(t["Arg"], wrote, 80 if kind == "web" else 120)
            more.append(steps)
            if kind in ("macro", "toggle"):
                more.append(button("Record keys...", lambda: setups.record(self, t, steps), halign=Gtk.Align.START))
            more.append(wrong)
        elif kind == "monitor":
            more.append(label("What to show, one to a line. Each tap shows the next on your other screen. Give one a name with Controls = and its file. "
                              "A line saying back goes the other way, handy for When held, and one such as screen 1 picks the screen.", "dim-label", "caption"))
            steps = writing(t["Arg"], typed, 100)
            more.append(steps)

            def add(line):
                b = steps.view.get_buffer()
                now = b.get_text(b.get_start_iter(), b.get_end_iter(), True).rstrip()
                b.set_text(now + "\n" + line if now else line)
            apps = sorted({a.get_id(): a.get_display_name() for a in Gio.AppInfo.get_all() if a.should_show() and a.get_id()}.items(), key=lambda a: a[1].lower())
            g.add(choice("Add an app", [("", "Choose...")] + apps, "", lambda a: a and add(a)))
            g.add(row("Add a picture or file", button("Choose...", lambda: self.choose_file("Choose what to show", add))))
            if second.monitors() is None:
                note("This desktop does not let HoboDeck move other apps' windows, so only pictures work here.")
        elif kind == "sound":
            f = tiles.lines(t["Arg"])[0]
            _, volume, after, start, end = sounds.parse(t["Arg"])
            now = {"f": f, "v": volume, "a": after, "s": start, "e": end}

            def sound(typing=False, **values):
                now.update(values)
                arg(sounds.setting(now["f"], now["v"], now["a"], now["s"], now["e"]), typing)
            cuts = [number("Start at", now["s"], lambda v: sound(True, s=v), "Seconds into the file"),
                    number("Stop at", now["e"], lambda v: sound(True, e=v), "Seconds into the file, or 0 for its end")]

            def other(text):
                sound(True, f=text, s=0, e=0)   # cuts belong to the file they were made in
                for c in cuts:
                    c.spin.set_value(0)
            where = entry("Sound file", f, other)
            where.add_suffix(button("document-open-symbolic", lambda: self.choose_file("Choose a sound", lambda p: where.set_text(p),
                             file_filter("Sounds", "*.wav", "*.mp3", "*.ogg", "*.oga", "*.opus", "*.flac", "*.m4a", "*.aac")), "flat", tip="Choose a file"))
            g.add(where)
            g.add(slider("Volume", now["v"], 0, 100, lambda v: sound(True, v=v)))
            for c in cuts:
                g.add(c)
            g.add(choice("A second tap", [("", "Stops it"), ("restart", "Starts it again"), ("loop", "Stops it (it repeats)")], now["a"], lambda a: sound(a=a)))
            tile = "try"
            g.add(row("Try it", button("Play", lambda: (self.commit(), e.extras.tap(tile, t)))))
        elif kind in tiles.MENUS:
            shape, _, close = t["Arg"].partition("|")
            now = {"shape": shape or "line", "close": close == "close"}

            def submenu(**values):
                now.update(values)
                arg(now["shape"] + ("|close" if now["close"] and kind == "submenu" else ""))
            g.add(choice("Size", tiles.SHAPES, now["shape"], lambda s: submenu(shape=s)))
            if kind == "submenu":
                g.add(switch("Close once a button is pressed", now["close"], lambda on: submenu(close=on)))

                def edit():
                    self.commit()
                    self.inside, self.inner = True, 0
                    self._draw_squares()
                    self._draw_editor()
                    self._on_deck()
                g.add(row("Buttons", button("Edit...", lambda: GLib.idle_add(edit, priority=GLib.PRIORITY_HIGH_IDLE), "suggested-action")))
            elif not self.config.discord_ready:
                note("Set up Discord on the Connections page first.")
        elif kind == "page":
            pages = [("", "Next page"), ("prev", "Previous page"), ("discord", "Discord")] + [("go|" + p["Name"], p["Name"]) for p in self.pages if not p["Discord"]]
            g.add(choice("Go to", pages, t["Arg"], arg))
        elif kind in ("whisper", "dmic", "dcall"):
            if kind == "dcall":
                g.add(choice("Do", [(k, n) for k, n, _ in tiles.DCALL], t["Arg"], again))
                note({"game": "Shows your game to the call, and does nothing when there is none.", "camera": "Turns your camera on or off in the call.", "stream": "Shows the game you are playing to the call. With no game, Discord opens so you can choose. Tap again to stop."}.get(
                    t["Arg"], "Works while you are in a Discord call.") + (" The first tap asks you in Discord to allow it, once." if t["Arg"] in ("stream", "game", "camera") else ""))
            if not self.config.discord_ready:
                note("Set up Discord on the Connections page first.")
        elif kind == "smart":
            what, _, detail = t["Arg"].partition("|")
            typed_in = what in ("app", "front", "time")
            g.add(choice("If", [(t["Arg"] if typed_in and a.split("|")[0] == what else a, n) for a, n in conditions(e)], t["Arg"], again))
            if typed_in:
                g.add(entry("Between, such as 18:00-23:00" if what == "time" else "Its program, such as obs", detail, lambda text: typed(what + "|" + text.strip())))
            alone = t is self.chosen()      # one that is held or tapped twice for waits to be asked

            def act(on):
                t["Auto"] = on
                again(t["Arg"])
            if alone:
                g.add(switch("Also act by itself", t["Auto"], act))
            note("Does Then as soon as this becomes true, and Otherwise when it stops, while the deck is connected. Things with an on and an off are turned on by Then and off by "
                 "Otherwise. A tap still works. Going live and closing games always need a tap." if t["Auto"] and alone else
                 "Checked each time you tap. The tile shows what a tap would do now, and is lit while the If is true.")
            for i, title in enumerate(("Then", "Otherwise")):
                def does(k, i=i):
                    t["Sub"][i] = tiles.new_tile(k)
                    self.changed()
                    GLib.idle_add(lambda: self._draw_editor() and False)
                part = group(title, choice("What it does", [(k, tiles.NAMES[k] if k else "Nothing") for k in tiles.HOLD_KINDS], t["Sub"][i]["Kind"], does))
                more.append(part)
                if t["Sub"][i]["Kind"]:
                    more += self._setting(t["Sub"][i], part)
                if t["Auto"] and alone and alerts.switches(t["Sub"][i]):
                    def flip(on, i=i):
                        t["Sub"][i]["Flip"] = on
                        self.changed()
                    part.add(switch("By itself, turn it " + ("off, not on" if i == 0 else "on, not off"), t["Sub"][i]["Flip"], flip))
        elif kind == "obs":
            get = lambda: (list(e.obs.scenes), list(e.obs.inputs))
            scenes, inputs = get()
            g.add(choice("Do", [(k, n) for k, n, _ in tiles.OBS] + [("scene|" + s, "Scene: " + s) for s in scenes] + [("mute|" + s, "Mute: " + s) for s in inputs], t["Arg"], arg))
            if not scenes:
                note("Your scenes and audio sources are listed while OBS is connected. See Connections.")
            self.lists = (get, (scenes, inputs))
        elif kind == "obshealth":
            g.add(choice("Show", [(k, n) for k, n, _ in tiles.OBS_HEALTH], t["Arg"], arg))
            note("Lights up when something is wrong, and says whether it is your internet, the encoder or the graphics card. Works while recording too.")
        elif kind in ("calllive", "callmic", "callsnd"):
            note("Sends your microphone and sound tiles into a call together. In the call app, choose \u201cHoboDeck-microphone\u201d as the microphone.")
        elif kind == "weather":
            p = t["Arg"].split("|")
            place = lambda: "|".join(t["Arg"].split("|")[:3])
            search = entry("Find a town or city", "", lambda text: None)
            search.set_show_apply_button(True)
            spot = row("Place", subtitle=p[0] or "Not chosen")
            results = Gtk.Box(orientation=Gtk.Orientation.VERTICAL)

            def use(setting):
                arg(setting + ("|f" if t["Arg"].endswith("|f") else ""))
                GLib.idle_add(lambda: self._draw_editor() and False)

            def found(places, error):
                clear(results)
                if not places:
                    results.append(label(error or "Nowhere found", "dim-label"))
                for title, setting in places or []:
                    b = button(title, lambda s=setting: use(s), "flat")
                    b.get_child().set_xalign(0)
                    results.append(b)
            search.connect("apply", lambda *a: search.get_text().strip() and in_background(lambda: services.find_places(search.get_text().strip()), found))
            g.add(spot)
            g.add(search)
            more.append(results)
            g.add(switch("Fahrenheit", t["Arg"].endswith("|f"), lambda on: place() and arg(place() + ("|f" if on else ""))))
            note("From Open-Meteo. Only the place is sent.")
        elif kind == "calendar":
            g.add(choice("Show", [("", "The next event"), ("2", "The one after"), ("timed", "The next, without all-day ones")], t["Arg"], arg))
            if not self.config.has("calendar"):
                note("Add your calendar on the Connections page first.")
        elif kind == "ha":
            found = e.home.entities()
            if found:
                g.add(choice("Thing", found, t["Arg"], arg))
            else:
                g.add(entry("Thing, such as light.desk|Desk", t["Arg"], typed))
                note("Connect Home Assistant on the Connections page to choose from a list.")
            self.lists = (lambda: len(e.home.entities()), len(found))
        elif kind == "twitch":
            say = t["Arg"].startswith("say|")
            g.add(choice("Do", [(k, n) for k, n, _ in tiles.TWITCH], "say|" if say else t["Arg"] or "viewers", again))
            if say:
                g.add(entry("What to say", t["Arg"][4:], lambda text: typed("say|" + text)))
            if not e.twitch.ready:
                note("Sign in to Twitch on the Connections page first.")
        elif kind == "steam":
            what = tiles.steam_what(t["Arg"]) if t["Arg"] else "game"
            g.add(choice("Do", [(k, n) for k, n, _ in tiles.STEAM], what, again))
            if what in ("game", "close", "players"):
                games = ["%s|%s" % (x["id"], x["name"].replace("|", " ")) for x in e.steam.list() or []]
                now = t["Arg"].partition("|")[2]
                pick = setups._pick_game(self, t, arg, again)
                g.add(choice("Game", ([("", "The one being played")] if what != "game" else []) + [(x, x.split("|", 1)[1]) for x in games], now,
                             lambda x: pick(what + ("|" + x if x else ""))))
                self.lists = (lambda: len(e.steam.list() or []), len(games))
                if not steam.root():
                    note("Steam was not found on this PC.")
        elif kind in ("screenshot", "snip"):
            note("Saved in Pictures/Screenshots. The desktop asks for permission the first time.")
        if kind in tiles.EXAMPLES:
            more.append(self._examples(t))
        return more

    # ---- Settings ----

    def _settings(self):
        page, c, e, i, app = Adw.PreferencesPage(), self.config, self.engine, self.deck, self.get_application()
        if i:
            s = c.screen(i)

            def screen(**values):
                c.change_screen(i, **values)
                e.decks.refresh()
                if "Rotation" in values:
                    self._draw_squares()

            def called(text):
                c.change_screen(i, Name=text.strip())
            names = [("", "The one marked on the Tiles page")] + ([("discord", "Discord")] if c.discord_ready else []) + [("go|" + p["Name"], p["Name"]) for p in self.pages if not p["Discord"]]
            page.add(group("Deck", entry("Name", s["Name"], called), choice("Page to start on", names, s["Start"], lambda v: c.change_screen(i, Start=v)),
                           switch("Follow my apps and games", s["FollowApps"], lambda on: c.change_screen(i, FollowApps=on), "Pages set to show with an app do so by themselves."), setups.wifi_row(self, i), *setups.offline_rows(self, i)))
            page.add(group("Screen",
                           choice("Way up", [(1, "Landscape"), (3, "Landscape, other way up"), (0, "Portrait"), (2, "Portrait, other way up")], s["Rotation"], lambda v: screen(Rotation=v)),
                           slider("Brightness", s["Brightness"], 5, 100, lambda v: screen(Brightness=v)),
                           switch("Invert colours", s["Invert"], lambda on: screen(Invert=on), "If the deck looks like a photo negative."),
                           choice("Colours look pale", [(0, "No"), (1, "Fix 1"), (2, "Fix 2"), (3, "Fix 3")], s["Gamma"], lambda v: screen(Gamma=v)),
                           choice("Volume tiles (needs firmware 24)", [(0, "Tap top or bottom, hold mutes"), (1, "Hold repeats, middle mutes"), (2, "Vertical slider"), (3, "Horizontal slider")], s["VolumeStyle"],
                                  lambda v: screen(VolumeStyle=v))))

        have, image = firmware.load()
        state = row("Firmware", button("Install...", self._install, sensitive=image is not None))

        def tell():
            d = e.decks.by_id(self.deck) if self.deck else None
            state.set_subtitle("This copy came without firmware. Install HoboDeck again." if not image else
                               "The deck has %d, and %d comes with this version" % (d.version, have) if d else "Version %d comes with this version" % have)
        tell()
        page.add(group("Firmware", state))

        sinks = [(s["name"], s["title"]) for s in e.audio.sinks if s["name"] != audio.CallAudio.SINK]
        page.add(group("Sounds", choice("Play sound tiles through", [("", "The usual output")] + sinks, c["SoundOutput"], lambda v: c.set(SoundOutput=v)),
                       choice("And also through", [("", "Nothing else")] + sinks, c["SoundAlso"], lambda v: c.set(SoundAlso=v))))

        def mic(v):
            c.set(CallMic=v)
            if e.call.on:
                spawn(lambda: (e.call.stop(), e.call.start()))
        sources = [("", "The usual microphone")]
        try:
            sources += [(s["name"], audio.title(s)) for s in audio.listing("sources") if not s["name"].endswith(".monitor") and s["name"] != audio.CallAudio.SOURCE]
        except Exception as x:
            log("microphones: %s" % x)
        live = switch("Send sound tiles into calls", c["CallOn"], lambda on: spawn(e.call.set, on), "In the call app, choose \u201cHoboDeck-microphone\u201d as the microphone.")
        page.add(group("Call audio", live, choice("My microphone", sources, c["CallMic"], mic)))

        split = lambda text: [x.strip() for x in text.split(",") if x.strip()]
        page.add(group("Games", entry("Also treat these programs as games", ", ".join(c["Games"]), lambda x: c.set(Games=split(x))),
                       entry("Never treat these as games", ", ".join(c["NotGames"]), lambda x: c.set(NotGames=split(x))),
                       subtitle="Steam games are found by themselves. Separate programs with commas."))

        def start(on):
            try:
                set_autostart(on)
            except OSError as x:
                self.toast(str(x))
        page.add(group("Starting up", switch("Start when I sign in", os.path.exists(AUTOSTART), start, "In the background, with no window.")))
        press = button("Check now", lambda: app.get_update() if app.newer else app.look_for_update(True))
        news = row("HoboDeck v" + update.VERSION if update.VERSION else "HoboDeck", press)

        def tell_update():
            press.set_label("Get it..." if app.newer else "Check now")
            news.set_subtitle("%s is available." % app.newer[0] if app.newer else "Looks for a new version once a day.")
        tell_update()
        page.add(group("Updates", news))
        self.tell_update = tell_update
        self.tell_firmware = tell
        return page

    def _install(self):
        """New firmware, over USB for a deck and through the bootloader for a new board."""
        _, image = firmware.load()
        decks = {d.port: d for d in self.engine.decks.now()}
        ports = deck.candidates() + [p for p, d in decks.items() if d.on_wifi]
        if not ports:
            self.toast("No board is plugged in")
            return
        names = [(p, (self.deck_name(decks[p].view.id) if p in decks else "New board") + " on " + (decks[p].where if p in decks else p)) for p in ports]
        mine = self.engine.decks.by_id(self.deck) if self.deck else None
        chosen = {"port": mine.port if mine else ports[0]}
        w = Adw.Window(transient_for=self, modal=True, title="Install firmware", default_width=460)
        said = label("")
        bar = Gtk.ProgressBar(visible=False)

        def explain():
            d = decks.get(chosen["port"])
            quick = d and d.version >= deck.UPDATE_SINCE
            said.set_label("The deck checks the new firmware before using it, and keeps its settings." if quick else
                           "This replaces whatever is on the board. If it does not start, hold BOOT on the board while you click Install.")
        explain()

        def pick(p):
            chosen["port"] = p
            explain()

        def install():
            port, d = chosen["port"], decks.get(chosen["port"])
            go.set_sensitive(False)
            which.set_sensitive(False)
            w.set_deletable(False)
            bar.set_visible(True)
            say = lambda text: GLib.idle_add(lambda: said.set_label(text) and False)

            def progress(n):
                GLib.idle_add(lambda: bar.set_fraction(n / 100) and False)

            def work():
                if d and d.version >= deck.UPDATE_SINCE and deck.update(self.engine.decks.open(port), image, progress):
                    return True
                if d and d.on_wifi:
                    raise Trouble("The deck did not take the update. Plug it into this PC and try again.")
                GLib.idle_add(lambda: self._pulse(bar) and False)
                firmware.install_first(port, image, say)
                return True

            def done(ok, error):
                bar.set_visible(False)
                w.set_deletable(True)
                go.set_sensitive(True)
                which.set_sensitive(True)
                said.set_label("Installed. The deck will be back in a few seconds." if ok else error)
                if ok:
                    go.set_visible(False)
                    self.tell_later()
            said.set_label("Installing. Do not unplug the deck.")
            in_background(lambda: self.engine.decks.with_port(port, work), done)
        go = button("Install", install, "suggested-action", "pill", halign=Gtk.Align.CENTER)
        which = group("", choice("Board", names, chosen["port"], pick))
        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=16, margin_top=8, margin_bottom=24, margin_start=24, margin_end=24)
        for x in (which, said, bar, go):
            box.append(x)
        outer = Gtk.Box(orientation=Gtk.Orientation.VERTICAL)
        outer.append(Adw.HeaderBar())
        outer.append(box)
        w.set_content(outer)
        w.present()

    @staticmethod
    def _pulse(bar):
        def more():
            if bar.get_visible():
                bar.pulse()
            return bar.get_visible()
        GLib.timeout_add(150, more)

    def tell_later(self):
        for s in (4, 8):
            GLib.timeout_add_seconds(s, lambda: self.tell_firmware() and False)

    # ---- Connections ----

    def _status(self, get):
        w = row("Status")
        self.live.append(lambda: w.set_subtitle(get()) if w.get_subtitle() != get() else None)
        return w

    def _connections(self):
        page, c, e = Adw.PreferencesPage(), self.config, self.engine

        def secret_row(title, name):
            r = Adw.PasswordEntryRow(use_markup=False, title=title + (" (saved)" if c.has(name) else ""))
            r.saved = lambda: (r.set_text(""), r.set_title(title + (" (saved)" if c.has(name) else "")))
            return r

        def link(text, uri):
            b = Gtk.LinkButton(label=text, uri=uri, valign=Gtk.Align.CENTER)
            return b

        # Discord
        client = entry("Client ID", c["ClientId"], lambda x: None)
        hush = secret_row("Client secret", "discord")

        def discord():
            number, secret = client.get_text().strip(), hush.get_text().strip()
            if not number.isdigit() or not (secret or c.has("discord")):
                self.toast("Paste in both the client ID and the client secret")
                return
            c.set(ClientId=number)

            if secret:
                c.set_secret("discord", secret)
            for old in ("discord-access", "discord-refresh"):
                c.set_secret(old, "")
            hush.saved()
            e.discord.reauthorise()
            e.pages_changed()
            self._choose_deck(self.deck)
            self.toast("Now click Authorise in Discord")
        page.add(group("Discord", self._status(lambda: e.discord.status if c.discord_ready else "Not set up"), client, hush,
                       row("Connect", link("Developer Portal", "https://discord.com/developers/applications"), button("Connect", discord)),
                       slider("Whisper turns people down to", c["WhisperVolume"], 0, 100, lambda v: c.set(WhisperVolume=v)),
                       subtitle="Make an application in the Developer Portal, add the redirect http://localhost on its OAuth2 page, then copy its client ID and secret here."))

        # OBS
        host = entry("Address", c["ObsHost"], lambda x: None)
        password = secret_row("Password", "obs")

        def obs():
            c.set(ObsHost=host.get_text().strip() or "127.0.0.1:4455")
            if password.get_text():
                c.set_secret("obs", password.get_text())
            password.saved()
            e.obs.reconnect()
        page.add(group("OBS", self._status(lambda: e.obs.status), host, password, row("Connect", button("Connect", obs)),
                       subtitle="In OBS, open Tools > WebSocket Server Settings, turn the server on and copy its password."))

        page.add(setups.lights_groups(self))

        # Home Assistant
        address = entry("Address, such as homeassistant.local", c["HaHost"], lambda x: None)
        token = secret_row("Long-lived access token", "ha")

        def home():
            at = services.ha_address(address.get_text())
            if not at:
                self.toast("That address is not understood")
                return
            if at != c["HaHost"] and c["HaHost"] and not token.get_text().strip():
                self.toast("Paste the token again for a new address")   # so an old token never goes somewhere new
                return
            c.set(HaHost=at)
            address.set_text(at)
            if token.get_text().strip():
                c.set_secret("ha", token.get_text().strip())
            token.saved()
            e.home.forget()
        page.add(group("Home Assistant", self._status(e.home.status), address, token, row("Connect", button("Connect", home)),
                       subtitle="In Home Assistant, open your profile, then Security, and create a long-lived access token."))

        # Twitch
        app = entry("Client ID", c["TwitchId"], lambda x: None)
        self.twitch_code = 0

        def sign_in():
            number = app.get_text().strip()
            if not number:
                self.toast("Paste in the client ID")
                return

            def begun(code, error):
                if not code:
                    self.toast(error)
                    return
                self.twitch_code += 1
                mine, end = self.twitch_code, time.monotonic() + code.get("expires_in", 1800)
                d = Adw.MessageDialog(transient_for=self, heading="Sign in to Twitch", body="Check that Twitch shows this code, then approve it.",
                                      extra_child=label(code["user_code"], "code", halign=Gtk.Align.CENTER, selectable=True))
                d.add_response("no", "Cancel")
                d.connect("response", lambda *a: setattr(self, "twitch_code", self.twitch_code + 1))
                d.present()
                uri = code.get("verification_uri", "")
                if uri.startswith("https://www.twitch.tv/"):
                    Gtk.show_uri(self, uri, Gdk.CURRENT_TIME)

                def wait():
                    while self.twitch_code == mine and time.monotonic() < end:
                        time.sleep(max(2, code.get("interval", 5)))
                        if self.twitch_code == mine and e.twitch.finish(number, code):
                            return True
                    return False

                def done(ok, error):
                    d.close()
                    if ok or error:
                        self.toast("Signed in to Twitch" if ok else error)
                in_background(wait, done)
            in_background(lambda: e.twitch.begin(number), begun)
        page.add(group("Twitch", self._status(e.twitch.status), app,
                       row("Account", link("Developer Console", "https://dev.twitch.tv/console/apps"), button("Sign out", lambda: spawn(e.twitch.sign_out)), button("Sign in...", sign_in)),
                       subtitle="Register an application in the Developer Console, with the redirect http://localhost and the client type Public, then copy its client ID here."))

        # Calendar
        where = secret_row("Calendar addresses (separate with spaces)", "calendar")

        def calendar():
            got = where.get_text().split()
            if any(not a.lower().startswith(("https://", "http://", "webcal://")) for a in got):
                self.toast("A calendar's address starts with https:// or webcal://")
                return
            c.set_secret("calendar", " ".join(got))
            where.saved()
            e.calendar.latest.forget()
        page.add(group("Calendar", self._status(e.calendar.status), where, row("Save", button("Save", calendar), subtitle="Saving it empty removes the calendars."),
                       subtitle="Use the private iCal address: in Google Calendar, a calendar's Settings > Secret address in iCal format."))
        page.add(setups.packs_group(self))
        page.add(setups.scripts_group(self))
        for g in setups.games_groups(self):
            page.add(g)
        return page


# ---- The app ----

class SecondPicture:
    """A window for the pictures of second screen tiles, filling one monitor. Clicking it puts it away."""

    def __init__(self):
        self.window = self.image = None

    def ask(self, path, screen):
        """From any thread. Returns what is wrong, or None."""
        done, said = threading.Event(), []

        def work():
            try:
                said.append(self.show(path, screen))
            except Exception as e:
                log("second screen: " + why(e))
                said.append("Cannot show it")
            done.set()
            return False
        GLib.idle_add(work)
        return said[0] if done.wait(5) else "Cannot show it"

    def show(self, path, screen):
        if path is None:
            if self.window:
                self.window.set_visible(False)
            return None
        display = Gdk.Display.get_default()
        all_ = [display.get_monitors().get_item(i) for i in range(display.get_monitors().get_n_items())]
        all_.sort(key=lambda m: (m.get_geometry().x, m.get_geometry().y))
        known = second.monitors() or []
        at = second.pick(known if len(known) == len(all_) else [("", False)] * len(all_), screen)
        if at is None:
            return "No screen %d" % screen if screen else "No second screen"
        texture = Gdk.Texture.new_from_file(Gio.File.new_for_path(path))
        front = system.front_window() if known else None
        if not self.window:
            self.image = Gtk.Picture()
            self.window = Gtk.Window(title="HoboDeck picture", child=self.image, decorated=False)
            self.window.add_css_class("second")
            click = Gtk.GestureClick()
            click.connect("released", lambda *_: self.window.set_visible(False))
            self.window.add_controller(click)
        self.image.set_paintable(texture)
        self.window.fullscreen_on_monitor(all_[at])
        self.window.present()
        if front is not None:       # the window in front, such as the game, gets the focus back
            GLib.timeout_add(300, lambda: spawn(system.bring, front, name="focus") and False)
        return None


class App(Adw.Application):
    def __init__(self, engine):
        flags = Gio.ApplicationFlags.HANDLES_COMMAND_LINE | (Gio.ApplicationFlags.NON_UNIQUE if engine.demo else 0)
        super().__init__(application_id=APP_ID, flags=flags)
        self.engine, self.window = engine, None
        self.add_main_option("background", 0, GLib.OptionFlags.NONE, GLib.OptionArg.NONE, "Start without a window", None)
        self.add_main_option("demo", 0, GLib.OptionFlags.NONE, GLib.OptionArg.NONE, "Show a pretend Discord call", None)
        self.told = set()
        self.newer = None        # (tag, page) of a newer version

    def do_startup(self):
        Adw.Application.do_startup(self)
        css = Gtk.CssProvider()
        if hasattr(css, "load_from_string"):
            css.load_from_string(CSS)
        else:
            css.load_from_data(CSS.encode())
        Gtk.StyleContext.add_provider_for_display(Gdk.Display.get_default(), css, Gtk.STYLE_PROVIDER_PRIORITY_APPLICATION)
        for name, work in (("quit", self.quit), ("help", lambda: Gtk.show_uri(self.window, HELP, Gdk.CURRENT_TIME)), ("update", self._update), ("get-update", self.get_update)):
            a = Gio.SimpleAction.new(name, None)
            a.connect("activate", lambda *_, w=work: w())
            self.add_action(a)
        self.set_accels_for_action("app.quit", ["<Ctrl>q"])
        self.set_accels_for_action("app.help", ["F1"])
        for s in (2, 15):
            GLib.unix_signal_add(GLib.PRIORITY_HIGH, s, self.quit)
        self.engine.old_firmware = lambda d: GLib.idle_add(lambda: self._old(d) and False)
        self.engine.start()
        self.hold()   # it carries on without a window
        self.engine.extras.second.picture = SecondPicture().ask
        here = os.path.dirname(os.path.abspath(__file__))
        self.tray = tray.Tray(APP_ID, "HoboDeck", Gtk.IconTheme.get_for_display(Gdk.Display.get_default()).has_icon(APP_ID),
                              os.path.join(here, "../../companion/HoboDeck.ico"), self._tray_items, self.activate)
        GLib.timeout_add_seconds(3, lambda: self.tray.refresh() or True)
        try:
            move_autostart()
        except OSError as e:
            log("autostart: %s" % e)
        if not self.engine.demo:
            GLib.timeout_add_seconds(20, lambda: self.look_for_update() and False)
            GLib.timeout_add_seconds(DAY, lambda: self.look_for_update() or True)

    def look_for_update(self, asked=False):
        def done(found, error):
            if not error:
                self.newer = found
                self.tray.refresh()
            if self.window:
                self.window.tell_update()
                if asked:
                    self.window.toast("GitHub could not be reached: " + error if error else "%s is available" % found[0] if found else "You have the latest version")
            c = self.engine.config
            if found and not asked and c["UpdateTold"] != found[0]:      # once for each version
                c.set(UpdateTold=found[0])
                n = Gio.Notification.new("HoboDeck %s is available" % found[0])
                n.set_body("Click to see what is new and download it.")
                n.set_default_action("app.get-update")
                self.send_notification("update", n)
        in_background(update.look, done)

    def get_update(self):
        Gtk.show_uri(self.window, self.newer[1] if self.newer else update.PAGES + "latest", Gdk.CURRENT_TIME)

    def _tray_items(self):
        """What is going on, then what can be done, as in the Windows app's tray menu."""
        e = self.engine
        decks = e.decks.now()
        for d in decks:
            yield "%s on %s" % (e.config.screen(d.view.id)["Name"] or "Deck", d.port.replace("/dev/", "")), None
        if not decks:
            yield "No deck connected", None
        if e.config.discord_ready:
            yield "Discord: " + (e.discord.channel_name or e.discord.status), None
        if e.games.current:
            yield "Playing " + e.games.current["name"], None
        yield None
        for name in ("Tiles", "Alerts", "Settings", "Connections"):
            yield name + "...", lambda n=name.lower(): self._show(n)
        if any(d.version < firmware.load()[0] for d in decks):
            yield "Update the deck's firmware...", self._update
        if self.newer:
            yield "Get HoboDeck %s..." % self.newer[0], self.get_update
        yield None
        yield "Quit", self.quit

    def _show(self, name):
        self.activate()
        self.window.stack.set_visible_child_name(name)

    def do_command_line(self, line):
        if not line.get_options_dict().contains("background"):
            self.activate()
        return 0

    def do_activate(self):
        if self.window is None:
            self.window = Window(self, self.engine)
            self.window.connect("close-request", self._closed)
        self.window.present()

    def _closed(self, *a):
        self.window = None
        return False

    def _old(self, d):
        if d.view.id not in self.told:
            self.told.add(d.view.id)
            n = Gio.Notification.new("Your deck needs newer firmware")
            n.set_body("Click to install it.")
            n.set_default_action("app.update")
            self.send_notification("firmware", n)

    def _update(self):
        self._show("settings")
        self.window._install()

    def do_shutdown(self):
        if self.window:
            self.window.commit()
        self.engine.stop()
        Adw.Application.do_shutdown(self)
