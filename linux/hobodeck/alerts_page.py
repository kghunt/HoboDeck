"""The Alerts page of the window: what to be told of, how it looks, and what its buttons do."""
import copy

from gi.repository import Adw, GLib, Gtk

from . import alerts, extras, keys, tiles

BUTTONS = [("", "Nothing (no button)"), ("reply", "Reply in Discord"), ("open", "Open an app, file or website"), ("webhook", "Call a web address"),
           ("keys", "Press a keyboard shortcut"), ("macro", "Several steps, one to a line"), ("tile", "The same as one of my tiles")]
CAPTIONS = {"reply": "What to say", "open": "The app, file, address or command", "webhook": "The address, on a line of its own", "keys": "The shortcut, such as Ctrl+Shift+M",
            "macro": "Steps, one to a line: keys, hold, wait, type, open, media, mute, mic"}
HINTS = {"reply": "Discord lets no other app send messages for you. So this opens the chat, types your words, presses Enter and goes back to what you were doing. "
                  "A full-screen game may minimise for a moment.",
         "webhook": "Sends a POST. Put GET in front of the address for that, headers on the lines under it, then an empty line and the body, as in a webhook tile.",
         "tile": "It is copied, so changing the tile later leaves the button as it is."}


def problem(kind, text):
    """Why a button cannot be made from this, or None."""
    if not text.strip():
        return "Fill in the box first."
    if kind == "keys" and not keys.parse(text):
        return "That shortcut is not understood. Write it like Ctrl+Shift+M."
    bad = extras.problem(text) if kind == "macro" else None
    return "This step is not understood: " + bad if bad else None


def make_button(kind, text, label):
    text = " ".join(text.split()) if kind == "reply" else text.strip()
    return alerts.normalise_button({"Kind": kind, "Arg": text, "Label": label.strip()})


def usable(pages):
    """(name, tile) for each tile a button could do the same as."""
    for p in pages:
        for t in p["Tiles"]:
            for one in t["Sub"] if t["Kind"] == "submenu" else [t]:
                if one["Kind"] and one["Kind"] in tiles.HOLD_KINDS:
                    yield "%s: %s" % (p["Name"], tiles.label(one)), one


class AlertsPage(Adw.Bin):
    def __init__(self, window):
        super().__init__()
        from . import ui
        self.ui, self.window, self.config, self.engine = ui, window, window.config, window.engine
        self.rules = copy.deepcopy(self.config["Alerts"])
        self.open = None                # the id of the one being looked at
        self.waiting = 0
        self.draw()

    def save(self, typing=False):
        """While typing it waits for a pause."""
        if self.waiting:
            GLib.source_remove(self.waiting)
        self.waiting = GLib.timeout_add(500 if typing else 1, self.commit)

    def commit(self):
        if self.waiting:
            GLib.source_remove(self.waiting)
            self.waiting = 0
            self.config.set_alerts(self.rules)
            self.engine.pages_changed()     # it may need Discord now
        return False

    def draw(self):
        ui, page = self.ui, Adw.PreferencesPage()
        pop, box = Gtk.Popover(), Gtk.Box(orientation=Gtk.Orientation.VERTICAL)
        pop.set_child(box)

        def add(kind):
            pop.popdown()
            self.rules.append(alerts.new_rule(kind))
            self.open = self.rules[-1]["Id"]
            self.save()
            self.later()
        for kind, name in alerts.KINDS:
            b = ui.button(name, lambda k=kind: add(k), "flat")
            b.get_child().set_xalign(0)
            box.append(b)
        g = ui.group("Alerts", subtitle="An alert fills the deck's screen and flashes, whatever page it is on. Tap it and it goes away. None is on until you add it.")
        g.add(ui.row("Add an alert", Gtk.MenuButton(label="Add...", popover=pop, valign=Gtk.Align.CENTER)))
        page.add(g)
        old = ui.row("Your deck needs new firmware", ui.button("Install...", self.window._install), subtitle="It shows alerts from firmware %d." % alerts.SINCE)
        old.update = lambda: old.set_visible(any(0 < d.version < alerts.SINCE for d in self.engine.decks.now()))
        g.add(old)
        self.live = [old.update]
        for r in self.rules:
            page.add(self.rule(r))
        self.tick()
        self.set_child(page)

    def tick(self):
        for update in self.live:
            update()

    def later(self):
        """Draws the page again, once whatever was clicked has finished."""
        GLib.idle_add(lambda: self.draw() and False)

    def rule(self, r):
        ui, kind = self.ui, r["Kind"]
        g = ui.group()
        e = Adw.ExpanderRow(use_markup=False, title=alerts.title(r), expanded=r["Id"] == self.open)
        e.connect("notify::expanded", lambda *a: setattr(self, "open", r["Id"] if e.get_expanded() else None))
        on = Gtk.Switch(active=r["On"], valign=Gtk.Align.CENTER, tooltip_text="Turned on")

        def change(typing=False, **values):
            r.update(values)
            e.set_title(alerts.title(r))
            self.save(typing)
        on.connect("notify::active", lambda *a: change(On=on.get_active()))
        (e.add_suffix if hasattr(e, "add_suffix") else e.add_action)(on)
        if kind in alerts.COUNTS:
            minutes = kind == "calendar"
            s = Gtk.SpinButton.new_with_range(1 if minutes else 40, 120 if minutes else 110, 1)
            s.set_valign(Gtk.Align.CENTER)
            s.set_value(alerts.number(r))
            s.connect("value-changed", lambda *a: change(True, Arg=str(int(s.get_value()))))
            e.add_row(ui.row("Minutes before" if minutes else "When it reaches", s, subtitle="" if minutes else "Degrees C"))
            if minutes and not self.config.has("calendar"):
                e.add_row(ui.row("Add your calendar on the Connections page first."))
        elif kind == "when":
            what, _, detail = r["Arg"].partition("|")
            typed = what in ("app", "front", "time")

            def when(a):
                change(Arg=a)
                self.later()
            e.add_row(ui.choice("When", [(r["Arg"] if typed and a.split("|")[0] == what else a, n) for a, n in ui.conditions(self.engine)], r["Arg"], when))
            if typed:
                e.add_row(ui.entry("Between, such as 18:00-23:00" if what == "time" else "Its program, such as obs", detail, lambda text: change(True, Arg=what + "|" + text.strip())))
        elif kind == "dm":
            allow = ui.row("Discord", ui.button("Allow...", self.allow))
            self.live.append(lambda: allow.set_subtitle("%s. Discord asks you once to let HoboDeck see your notifications. They are shown and forgotten, never saved."
                                                        % (self.engine.discord.notes_status if self.config.discord_ready else "Set up Discord first")))
            e.add_row(allow)

            def messages(typing=False, **new):
                now = {"which": alerts.which_of(r["Arg"]), "hide": alerts.hides(r["Arg"]), "names": alerts.only_from(r["Arg"]), **new}
                change(typing, Arg=alerts.message_setting(**now))
            e.add_row(ui.choice("Tell me about", alerts.WHICH, alerts.which_of(r["Arg"]), lambda w: messages(which=w)))
            e.add_row(ui.entry("Only from these servers, channels or people (commas between, blank is all)", alerts.only_from(r["Arg"]), lambda text: messages(True, names=text)))
            e.add_row(ui.switch("Show what the message says", not alerts.hides(r["Arg"]), lambda on: messages(hide=not on)))
        e.add_row(ui.entry("Your own words, shown large (blank says what happened)", r["Label"], lambda text: change(True, Label=text)))
        e.add_row(ui.choice("Colour", list(enumerate(tiles.COLOURS)), r["Colour"], lambda c: change(Colour=c)))
        e.add_row(ui.switch("Flash the screen", r["Flash"], lambda on: change(Flash=on)))
        e.add_row(ui.switch("Make a sound on the PC", r["Sound"], lambda on: change(Sound=on)))
        for i in range(min(alerts.MOST_BUTTONS, len(r["Buttons"]) + 1)):
            b = r["Buttons"][i] if i < len(r["Buttons"]) else None
            e.add_row(ui.row("Button %d" % (i + 1), ui.button("Set...", lambda i=i: self.set_button(r, i)), subtitle=alerts.button_label(b) if b else "None"))

        def remove():
            self.rules.remove(r)
            self.save()
            self.later()
        e.add_row(ui.row("", ui.button("Remove", remove, "destructive-action"), ui.button("Show it now", lambda: self.engine.alerts.show(r)),
                         subtitle="" if r["Buttons"] else "With no buttons, a tap anywhere dismisses it."))
        g.add(e)
        return g

    def allow(self):
        if not self.config.discord_ready:
            self.window.stack.set_visible_child_name("connections")
            return
        self.commit()
        if not self.engine.discord.notes_on:
            self.engine.discord.reauthorise()
            self.window.toast("Now click Authorise in Discord")

    def set_button(self, r, i):
        ui, was = self.ui, r["Buttons"][i] if i < len(r["Buttons"]) else None
        others = list(usable(self.window.pages))
        if was and was["Kind"] not in dict(BUTTONS):
            others.insert(0, (tiles.label(was) + " (now)", was))
        now = {"kind": was["Kind"] if was and was["Kind"] in dict(BUTTONS) else "tile" if was else "reply" if r["Kind"] == "dm" else "open",
               "text": was["Arg"] if was else "", "label": was["Label"] if was else "", "tile": 0}
        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=10)
        box.set_size_request(400, -1)
        under = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=8)
        wrong = ui.label("", "error", "caption")

        def check():
            bad = None
            if now["kind"] == "tile":
                bad = None if others else "None of your tiles can be used. Make one on the Tiles page first."
            elif now["kind"]:
                bad = problem(now["kind"], now["text"])
            wrong.set_label(bad if bad and (now["text"].strip() or now["kind"] == "tile") else "")
            d.set_response_enabled("yes", not bad)

        def put(**values):
            now.update(values)
            check()

        def show(kind):
            now["kind"] = kind
            ui.clear(under)
            if kind == "tile" and others:
                under.append(ui.group("", ui.choice("Which tile", list(enumerate(n for n, _ in others)), now["tile"], lambda n: put(tile=n))))
            elif kind and kind != "tile":
                under.append(ui.label(CAPTIONS[kind], "dim-label", "caption"))
                under.append(ui.writing(now["text"], lambda text: put(text=text), 80))
            if kind in HINTS:
                under.append(ui.label(HINTS[kind], "dim-label", "caption"))
            if kind:
                under.append(ui.group("", ui.entry("On the button (blank for the usual)", now["label"], lambda text: put(label=text))))
            check()

        def done():
            b = None
            if now["kind"] == "tile":
                b = {**copy.deepcopy(others[now["tile"]][1]), "Hold": None, "Double": None}
                b["Label"] = now["label"].strip() or b["Label"]
            elif now["kind"]:
                b = make_button(now["kind"], now["text"], now["label"])
            r["Buttons"][i:i + 1] = [b] if b else []
            self.save()
            self.later()
        kinds = [k for k in BUTTONS if k[0] != "reply" or r["Kind"] == "dm"]
        box.append(ui.group("", ui.choice("What it does", kinds, now["kind"], show)))
        box.append(under)
        box.append(wrong)
        d = self.window.ask("Button %d" % (i + 1), "", "Set", done, extra=box, show=False)
        show(now["kind"])
        d.present()
