"""The window's screens for the things that need setting up once: Wi-Fi, lights, tile packs, game data and the frame rate log.
Also the rows of the tiles that use them, and the window that records keys."""
import shutil
import time
from urllib.error import HTTPError

from gi.repository import Adw, Gdk, GLib, Gtk

from . import epic, fps, gamedata, lights, offline, packs, recorder, scripts, servers, tiles, ui, wifi
from .util import Trouble, log, why


def _window(parent, title, *things, width=480):
    w = Adw.Window(transient_for=parent, modal=True, title=title, default_width=width)
    box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=16, margin_top=8, margin_bottom=24, margin_start=24, margin_end=24)
    for x in things:
        box.append(x)
    outer = Gtk.Box(orientation=Gtk.Orientation.VERTICAL)
    outer.append(Adw.HeaderBar())
    outer.append(box)
    w.set_content(outer)
    return w


def _every(w, ms, work):
    """Runs work until the window w has been closed."""
    state = {"open": True}
    w.connect("close-request", lambda *a: state.update(open=False) or False)
    GLib.timeout_add(ms, lambda: state["open"] and (work() or True))


# ---- Wi-Fi ----

def wifi_row(window, deck_id):
    r = ui.row("Wi-Fi", ui.button("Set up...", lambda: wifi_window(window, deck_id)))

    def tell():
        d = window.engine.decks.by_id(deck_id)
        text = "Needs firmware %d" % wifi.SINCE if d and d.version < wifi.SINCE else "Connected" if d and d.on_wifi else \
            ("Set up, using USB now" if d else "Set up") if window.config.has("wifi-" + deck_id) else "Off"
        if r.get_subtitle() != text:
            r.set_subtitle(text)
    tell()
    window.live.append(tell)
    return r


def offline_rows(window, deck_id):
    """What the deck does with the PC off."""
    config, e, s = window.config, window.engine, window.config.screen(deck_id)
    pages = [("", "Screen off"), (offline.CLOCK, "A clock")] + [("go|" + p["Name"], "Page: " + p["Name"]) for p in window.pages if not p["Discord"]]
    now = s["Offline"] if s["Offline"] in dict(pages) else offline.CLOCK     # a page that has gone leaves a clock

    def change(**values):
        config.change_screen(deck_id, **values)
        e.decks.refresh()
        tell()
    r = ui.choice("With the PC off", pages, now, lambda v: change(Offline=v))
    stay = ui.switch("Keep the screen on then", s["OfflineStay"], lambda on: change(OfflineStay=on))

    def tell():
        d, choice = e.decks.by_id(deck_id), config.screen(deck_id)["Offline"]
        text = offline.says(choice, d.version if d else offline.SINCE, config.has("wifi-" + deck_id), offline.page_of(config, deck_id), e.lights.find)
        if r.get_subtitle() != text:
            r.set_subtitle(text)
        stay.set_visible(bool(choice))
    tell()
    window.live.append(tell)
    return r, stay


def wifi_window(window, deck_id):
    config, decks = window.config, window.engine.decks

    def deck():
        """The deck, while it is on USB."""
        d = decks.by_id(deck_id)
        return d if d and not d.on_wifi and d.version >= wifi.SINCE else None
    state = {"sent": None, "told": None, "listed": None}
    said, status = ui.label(""), ui.row("Status")
    network, password = ui.entry("Network", "", lambda t: None), ui.entry("Password", "", lambda t: None, secret=True)
    seen = Adw.Bin()

    def scan():
        d = deck()
        if d:
            d.networks = state["listed"] = None
            look.set_sensitive(False)
            look.set_label("Looking...")
            d.send("WIFI\tSCAN")

    def join():
        d, name = deck(), network.get_text()
        problem = wifi.problem(name, password.get_text()) or (None if d else "Plug the deck into this PC first.")
        if problem:
            said.set_label(problem)
            return
        key = wifi.new_key()
        state.update(sent=name, told=None)
        d.wifi_state = "joining"
        config.set_wifi(deck_id, key)
        d.send(wifi.set_line(name, password.get_text(), key))

    def forget():
        d = deck()
        if d:
            state["sent"] = None
            config.set_wifi(deck_id, None)
            d.send("WIFI\tOFF")
            said.set_label("Turned off. The deck has forgotten the network and its password.")
    look, go, off = ui.button("Look again", scan), ui.button("Connect", join, "suggested-action", "pill"), ui.button("Turn off", forget, "pill")

    def tell():
        d = deck()
        go.set_sensitive(d is not None)
        off.set_sensitive(d is not None and config.has("wifi-" + deck_id))
        if not d:
            now = decks.by_id(deck_id)
            status.set_subtitle("Needs firmware %d" % wifi.SINCE if now and now.version < wifi.SINCE else "On Wi-Fi" if now else
                                "Unplugged" if state["told"] == "on" else "Plug it into USB to set it up")
            return
        if state["listed"] is None and d.networks is not None:
            state["listed"] = found = d.networks
            look.set_sensitive(True)
            look.set_label("Look again")
            seen.set_child(ui.group("", ui.choice("Networks it can see", [("", "Choose...")] + [(n, n) for n in found], "", lambda n: n and network.set_text(n))) if found else None)
            if found and not network.get_text():
                network.set_text(found[0])
        if state["sent"] is not None and d.wifi_state != state["told"]:
            state["told"] = d.wifi_state
            said.set_label(wifi.says(d.wifi_state, state["sent"]))
        status.set_subtitle("On Wi-Fi" if d.wifi_state == "on" else "Off" if d.wifi_state in (None, "off") else "Not joined")
    buttons = Gtk.Box(spacing=12, halign=Gtk.Align.CENTER)
    for b in (go, off):
        buttons.append(b)
    status.add_suffix(look)
    w = _window(window, "Wi-Fi", ui.label("Your deck can use Wi-Fi in place of the cable, plugged into any USB charger. This PC must be on the same home network, by Wi-Fi or cable."),
                ui.group("", status), seen, ui.group("", network, password), said, buttons,
                ui.label("The password goes to the deck down the cable, and is kept in the deck, unencrypted. HoboDeck does not keep it. The link over Wi-Fi is encrypted.", "dim-label", "caption"))
    tell()
    scan()
    _every(w, 300, tell)
    w.present()


# ---- Lights ----

def _list(group, fill):
    """Rows that can be made again: fill() gives the new ones."""
    rows = []

    def draw():
        for r in rows:
            group.remove(r)
        rows[:] = fill()
        for r in rows:
            group.add(r)
    draw()
    return draw


def look_for_lights(all_, typed, tell):
    """Finds lights, or the one at an address, and keeps them. Returns how that went."""
    if typed:
        one = lights.at(typed)
        found = [one] if one else []
    else:
        found = lights.search()
    if not found:
        return "No light that HoboDeck knows answered at that address." if typed else "No lights answered. Check they are on and on this network, or type an address."
    added, bridges, had = 0, [], {b["Id"] for b in all_.boxes}
    for b in found:
        if b["Id"] not in had and b["Kind"] == "hue":
            bridges.append(b)
            continue
        added += b["Id"] not in had
        all_.keep(b)
    # One that has forgotten its key is asked for another, but only when it was the one asked for.
    if typed and found[0]["Kind"] == "hue" and not bridges:
        bridges.append(found[0])
    for b in bridges:
        tell("Found %s. Press the round button on top of the Hue Bridge now." % b["Name"])
        paired, end = False, time.monotonic() + 45
        while not paired and time.monotonic() < end:
            paired = all_.pair(b)
            if not paired:
                time.sleep(1.5)
        if not paired:
            return "The button on %s was not pressed in time. Click Find lights to try again." % b["Name"]
        added += 1
    return "Done. Choose Light for a square on the Tiles page." if added else "Nothing new. The ones you have are still there."


def lights_groups(window):
    all_ = window.engine.lights
    address = ui.entry("Address, if it is not found (blank to search)", "", lambda t: None)
    note = ui.row("Find", subtitle="Turn them on at the wall first.")

    def drop(b):
        all_.remove(b["Id"])
        draw()

    def find():
        go.set_sensitive(False)
        note.set_subtitle("Looking...")

        def done(said, error):
            note.set_subtitle(said or "That did not work: " + error)
            go.set_sensitive(True)
            draw()
        ui.in_background(lambda: look_for_lights(all_, address.get_text().strip(), lambda s: GLib.idle_add(lambda: note.set_subtitle(s) and False)), done)
    go = ui.button("Find lights", find)
    note.add_suffix(go)
    g = ui.group("Lights", window._status(all_.status), address, note,
                 subtitle="Philips Hue (with a bridge), Elgato Key Light, WLED and Govee, on the same home network as this PC. For Govee, turn on LAN Control in the light's settings in Govee's app. Not all of its lights have it.")
    draw = _list(g, lambda: [ui.row(lights.MAKERS[b["Kind"]] + ": " + b["Name"], ui.button("Remove", lambda b=b: drop(b))) for b in all_.boxes])
    return g


# ---- Tile packs ----

def packs_group(window):
    all_, config = window.engine.packs, window.config
    link = ui.entry("GitHub link", "", lambda t: None)
    note = ui.row("Add a pack", subtitle="HoboDeck shows what it connects to first.")

    def rows():
        out = []
        for s in config["Packs"]:
            i, p = s["Id"], all_.all().get(s["Id"])
            r = ui.row(p.name if p else "(cannot be read)", subtitle=i)
            if p and p.settings:
                r.add_suffix(ui.button("Settings...", lambda i=i: settings(i)))
            r.add_suffix(ui.button("Check for update", lambda s=s: get(s["Id"], s["Source"])))
            r.add_suffix(ui.button("Remove", lambda i=i, p=p: window.ask("Remove %s?" % (p.name if p else i), "Its tiles stay on your pages, but do nothing until it is added again. Its settings are deleted.",
                                                                       "Remove", lambda: (all_.remove(i), draw()), danger=True)))
            out.append(r)
        return out

    def settings(i):
        if all_.all().get(i) and all_.all()[i].settings:
            pack_settings(window, i, all_.all()[i])

    def add():
        found = packs.locate(link.get_text())
        if found:
            get(*found)
        else:
            note.set_subtitle("That should be a link such as https://github.com/someone/their-pack.")

    def get(i, source):
        go.set_sensitive(False)
        note.set_subtitle("Getting it...")

        def work():
            try:
                text = packs.fetch(source)
                return text, packs.Pack(text), None
            except packs.Bad as e:
                return None, None, "That pack has a mistake in it: %s." % e
            except OSError as e:
                if isinstance(e, (FileNotFoundError, NotADirectoryError)) or (isinstance(e, HTTPError) and e.code == 404):
                    return None, None, "There is no %s there, so it is not a tile pack." % packs.FILE_NAME
                return None, None, "That did not work: %s." % why(e)
        ui.in_background(work, lambda got, error: done(i, source, *(got or (None, None, "That did not work: " + error))))

    def done(i, source, text, p, said):
        go.set_sensitive(True)
        had = next((x for x in config["Packs"] if x["Id"] == i), None)
        if said or (had and had["Json"] == text):
            note.set_subtitle(said or p.name + " is up to date.")
            return
        note.set_subtitle("")

        def keep():
            all_.add(i, source, text)
            log("tile pack %s: %s" % ("updated" if had else "added", i))
            link.set_text("")
            draw()
            note.set_subtitle(" ".join(["Done."] + ["Choose Tile pack for a square on the Tiles page."] * bool(p.tiles)
                                       + ["Its live pages are under Fill empty squares on the Tiles page."] * bool(p.lists)))
            if p.missing(all_.settings_of(i)):
                settings(i)
        about = "From %s\n\n%s%s" % ("github.com/" + i if source.startswith("https://") else source, p.describe(all_.all().get(i) if had else None),
                                     "This has changed since you added it. Use the new one?" if had else "Add this pack?")
        window.ask(p.name, about, "Update" if had else "Add", keep)
    go = ui.button("Add...", add)
    note.add_suffix(go)
    g = ui.group("Tile packs", window._status(all_.status), link, note,
                 subtitle="More tiles, made by other people. Packs cannot run programs, press keys or see your files. They come from their authors, not from HoboDeck, "
                          "so only give one a key or password if you trust whoever made it.")
    draw = window.draw_packs = _list(g, rows)
    return g


def offer_pack(window, link):
    """Offers a pack that a ready-made page needs, unless it has been added already."""
    all_, (i, source) = window.engine.packs, packs.locate(link)
    if i in all_.all():
        return

    def got(text, error):
        try:
            p = packs.Pack(text) if text else None
        except packs.Bad as e:
            p, error = None, str(e)
        if not p:
            window.toast("Its tile pack could not be added: %s" % error)
            return

        def keep():
            all_.add(i, source, text)
            log("tile pack added: " + i)
            window.draw_packs()
            if p.missing(all_.settings_of(i)):
                pack_settings(window, i, p)
        window.ask(p.name, "This page's tiles are from a tile pack.\n\nFrom github.com/%s\n\n%sAdd this pack?" % (i, p.describe()), "Add", keep)
    ui.in_background(lambda: packs.fetch(source), got)


def pack_settings(window, i, p):
    all_ = window.engine.packs
    had, boxes, g = all_.settings_of(i), [], ui.group(subtitle="Kept with this PC's other passwords.")
    for s in p.settings:
        old = had.get(s["id"], "")
        box = ui.entry(s["name"] + (" (saved)" if s["secret"] and old else ""), "" if s["secret"] else old, lambda t: None, secret=s["secret"])
        hint = s["hint"] or ("Such as http://192.168.1.20" if s["address"] else "")
        g.add(box)
        if hint:
            g.add(ui.row("", subtitle=hint))
        boxes.append((s, box, old))
    said = ui.label("", "error")

    def save():
        now = {}
        for s, box, old in boxes:
            typed = box.get_text().strip() or (old if s["secret"] else "")
            if s["address"] and typed:
                typed = packs.address(typed)
                if not typed:
                    said.set_label("%s should be like http://192.168.1.20." % s["name"])
                    return
            now[s["id"]] = typed
        all_.save_settings(i, now)
        w.close()
    w = _window(window, p.name, g, said, ui.button("Save", save, "suggested-action", "pill", halign=Gtk.Align.CENTER))
    w.present()


# ---- Games ----

def games_groups(window):
    data = window.engine.data
    link = lambda uri: Gtk.LinkButton(label="Get it", uri=uri, valign=Gtk.Align.CENTER)

    def heard():
        r = data.now()
        return "Hearing from " + r.game if r else data.trouble or "Nothing heard yet"

    def cs():
        try:
            on = gamedata.token() is None
            gamedata.set_up_cs(on)
            data.forget_token()
            window.toast("Added. Restart Counter-Strike 2 if it is open." if on else "Removed")
        except (OSError, Trouble) as e:
            window.toast("That did not work: %s" % e)
        show()
    press = ui.button("", cs)
    strike = ui.row("Counter-Strike 2", press)

    def show():
        there, on = gamedata.cs_folder() is not None, gamedata.token() is not None
        press.set_label("Remove" if on else "Add")
        press.set_sensitive(there)
        strike.set_subtitle("Set up." if on else "Adds a small file that tells the game to send its figures here. Then restart the game." if there else "Not installed on this PC.")
    show()
    data_group = ui.group(
        "Game data", window._status(heard), strike,
        ui.row("Euro and American Truck Simulator", link(gamedata.PLUGIN_PAGE), subtitle="The games' Linux versions need a free plugin made by others. Put its .so file in the game's bin/linux_x64/plugins folder, and make that folder if it is not there."),
        ui.row("Forza", subtitle="In the game's HUD and gameplay settings, turn on Data Out, with 127.0.0.1 as the address and %d as the port. In Motorsport, choose the Dash format." % gamedata.PORT),
        ui.row("BeamNG.drive", subtitle="Under Options, Other, Protocols, turn on OutGauge, with 127.0.0.1 and %d. Live for Speed has the same in its cfg.txt." % gamedata.PORT),
        ui.row("Assetto Corsa", link(gamedata.BRIDGE_PAGE), subtitle="It shares its figures only inside Proton. simshmbridge, made by others, brings them out."),
        ui.row("Elite Dangerous", subtitle="Nothing to do, when it is installed through Steam."),
        subtitle="Figures for the Game data tile, which these games offer themselves.")

    def keep(on):
        try:
            fps.set_up(on)
        except (OSError, Trouble) as e:
            window.toast(str(e))
    rate = ui.group("Frame rate", ui.switch("Have MangoHud keep a log for the FPS tile", fps.is_set_up() or fps.folder() is not None, keep,
                                            "" if shutil.which("mangohud") else "MangoHud was not found. Install it with your package manager."),
                    ui.row("Start games with it", subtitle="In Steam, set the game's launch options to: mangohud %command%"),
                    subtitle="Linux does not tell other programs a game's frame rate, but MangoHud can. HoboDeck reads its log and deletes it afterwards.")
    return [data_group, rate]


def scripts_group(window):
    c, s = window.config, window.engine.scripts
    where, key = ui.row("Address"), ui.row("Key")

    def follow():
        on = c["ScriptsOn"]
        where.set_subtitle("http://%s:%d" % (scripts.address(), s.port) if on else "")
        key.set_subtitle("Saved. Copy it to use it." if on else "")
        for b in buttons:
            b.set_sensitive(on)

    def switch(on):
        if on and not c.secret("scripts"):
            c.set_secret("scripts", scripts.new_key())
        c.set(ScriptsOn=on)
        s.listen()
        follow()

    def put(text, said):
        window.get_clipboard().set(text)
        window.toast(said)

    def fresh():
        c.set_secret("scripts", scripts.new_key())
        window.toast("There is a new key")
    buttons = [ui.button("Copy", lambda: put(c.secret("scripts"), "Copied")),
               ui.button("New key...", lambda: window.ask("Make a new key?", "Everything using the old one stops working until it has the new one.", "New key", fresh, danger=True)),
               ui.button("Copy", lambda: put(scripts.for_home_assistant(where.get_subtitle(), c.secret("scripts")), "Copied. Paste it into configuration.yaml and restart Home Assistant"))]
    for b in buttons[:2]:
        key.add_suffix(b)
    g = ui.group("Scripts", window._status(s.status),
                 ui.switch("Let devices on my network fill in tiles and show alerts", c["ScriptsOn"], switch,
                           "They need the key, and can only show things. It is not hidden from others on your network, so only use this on one you trust. A firewall on this PC has to allow port %d." % s.port),
                 where, key, ui.row("Home Assistant's settings for this", buttons[2]),
                 subtitle="Scripts on this PC need nothing set up: they run hobodeck with --tile or --alert. Turn this on for other devices, such as Home Assistant.")
    follow()
    return g


# ---- The rows of tiles that use these ----

def _pick_game(window, t, arg, again):
    """A tile that plays a game closes it when held, unless holding does something else."""
    def pick(value):
        hold = t["Hold"]
        if t is window.chosen() and value.startswith("game|") and (not hold or (hold["Kind"] in ("steam", "epic") and hold["Arg"].startswith("close"))):
            t["Hold"] = tiles.new_tile(t["Kind"], "close" + value[4:])
            again(value)
        else:
            arg(value)
    return pick


def setting(window, t, g, arg, again, typed, note):
    """The rows of a tile's own setting, as ui.Window._setting. False if it is not one of these."""
    kind, e = t["Kind"], window.engine
    if kind == "light":
        got, lamp = e.lights.list(), lights.lamp_in(t["Arg"])
        name = lights.name_in(t["Arg"])
        g.add(ui.choice("Light", ([] if lamp else [("", "Choose...")]) + ([(lamp, name or lamp)] if lamp and lamp not in dict(got) else []) + got, lamp,
                        lambda x: arg(lights.setting(x, lights.action_in(t["Arg"]), dict(got).get(x, name)))))
        g.add(ui.choice("A tap", lights.ACTIONS, lights.action_in(t["Arg"]), lambda a: again(lights.setting(lights.lamp_in(t["Arg"]), a, lights.name_in(t["Arg"])))))
        note("Lit while on. Brightness control works like a volume tile, so it can be a slider." if e.lights.boxes else "Find your lights once on the Connections page.")
        window.lists = (lambda: len(e.lights.list()), len(got))
    elif kind == "pack":
        got = e.packs.list()
        now = next((s for s, _ in got if packs.tile_in(s) == packs.tile_in(t["Arg"])), packs.typed(t["Arg"], "") if t["Arg"] else "")
        g.add(ui.choice("Tile", ([] if t["Arg"] else [("", "Choose...")]) + got, now, again))
        tile = e.packs.find(t["Arg"])[2]
        if tile and tile["asks"]:
            g.add(ui.entry(tile["asks"], packs.text_in(t["Arg"]), lambda text: typed(packs.typed(t["Arg"], text))))
        if not got:
            note("Tiles made by other people. Add packs on the Connections page.")
    elif kind == "script":
        g.add(ui.entry("Name the script uses", t["Arg"], typed))
        heard = e.scripts.heard()[:5]
        note("A script fills this in by running hobodeck --tile with this name. The help shows how." + (" Names used so far: %s." % ", ".join(heard) if heard else ""))
    elif kind == "server":
        got = e.servers.list()
        g.add(ui.choice("Server", [("", "Choose..." if got else "Asking the servers Steam remembers..." if got is None else "None are answering")] + (got or []),
                        t["Arg"] if t["Arg"] in dict(got or []) else "", lambda x: x and again(x)))
        g.add(ui.entry("Or its address, such as 192.0.2.1:27015", servers.address_in(t["Arg"]), lambda text: typed(servers.typed(text, t["Arg"]))))
        note("Lists the servers Steam remembers that are answering now, favourites with a star. Lit while people are on it and there is room. Tap to join through Steam. If you are in a game, it asks for a second tap.")
        window.lists = (lambda: e.servers.list() is None, got is None)
    elif kind == "fps":
        g.add(ui.choice("Show", [(a, n) for a, n, _ in fps.ARGS], t["Arg"], arg))
        note("Read from MangoHud's log. Turn that on once on the Connections page, and start the game with MangoHud. The 1% low covers the last 30 seconds.")
    elif kind == "gamedata":
        g.add(ui.choice("Show", [(a, n) for a, n, _ in gamedata.READINGS], t["Arg"], arg))
        note("The tile names the game it is hearing from. Some need setting up once, on the Connections page.")
    elif kind == "epic":
        what = tiles.steam_what(t["Arg"]) if t["Arg"] else "game"
        g.add(ui.choice("Do", [(k, n) for k, n, _ in tiles.EPIC], what, again))
        if what in ("game", "close"):
            games = ["%s|%s" % (x["id"], x["name"]) for x in e.epic.list()]
            pick = _pick_game(window, t, arg, again)
            g.add(ui.choice("Game", [("", "The one being played" if what == "close" else "Choose...")] + [(x, x.split("|", 1)[1]) for x in games],
                            t["Arg"].partition("|")[2], lambda x: pick(what + ("|" + x if x else ""))))
            window.lists = (lambda: len(e.epic.list()), len(games))
        note("Epic has no launcher for Linux, so this is for the Epic games you installed with Heroic." + ("" if epic.there() else " Heroic was not found on this PC."))
    else:
        return False
    return True


# ---- Recording keys ----

def record(window, t, box):
    """Adds what is pressed to a macro's steps. A toggle's second recording is what turns it off."""
    buffer, keys = box.view.get_buffer(), recorder.Recorder()
    now = buffer.get_text(buffer.get_start_iter(), buffer.get_end_iter(), True).strip("\n")
    off = t["Kind"] == "toggle" and now and "\n---" not in "\n" + now
    shown = ui.label("Waiting for the first key...", selectable=False)
    # Buttons that cannot have the focus, or Space and Enter would press them.
    plain = {"focusable": False, "focus_on_click": False}

    def show():
        text = keys.text()
        shown.set_label(text or "Waiting for the first key...")
        done.set_sensitive(bool(text))

    def finish():
        buffer.set_text((now + "\n" + ("---\n" if off else "") if now else "") + keys.text())
        w.close()

    def pauses(b):
        keys.pauses = b.get_active()
        show()
    done = ui.button("Stop and add", finish, "suggested-action", "pill", **plain)
    again = ui.button("Start again", lambda: (keys.clear(), show()), "pill", **plain)
    keep = Gtk.CheckButton(label="Keep the pauses between keys", active=True, **plain)
    keep.connect("toggled", pauses)
    buttons = Gtk.Box(spacing=12, halign=Gtk.Align.CENTER)
    for b in (done, again):
        buttons.append(b)
    about = "Press the keys here, in this window%s. Linux does not let HoboDeck see keys pressed in other apps. Mouse clicks are not recorded.\n\nDo not type passwords: the steps are saved as plain text."
    w = _window(window, "Recording your keys", ui.label(about % (", for the steps that turn this off" if off else "")),
                Gtk.ScrolledWindow(child=shown, min_content_height=160, has_frame=True), keep, buttons)

    def key(is_down):
        def on(control, value, code, state):
            letter = Gdk.keyval_to_unicode(value)
            # The desktop counts from 8 above the kernel's numbers.
            keys.key(code - 8, is_down, control.get_current_event_time(), chr(letter) if letter else None)
            show()
            return True
        return on
    watch = Gtk.EventControllerKey(propagation_phase=Gtk.PropagationPhase.CAPTURE)
    watch.connect("key-pressed", key(True))
    watch.connect("key-released", key(False))
    w.add_controller(watch)

    def front(*a):
        # Asks the desktop to leave its own shortcuts alone meanwhile. It may ask the user, or not know how.
        top = w.get_surface()
        if w.is_active():
            if hasattr(top, "inhibit_system_shortcuts"):
                top.inhibit_system_shortcuts(None)
        else:
            keys.let_go()       # they come up somewhere else
    w.connect("notify::is-active", front)
    show()
    w.present()
