"""Ties everything together: what each deck shows, and what a touch does."""
import re
import threading
import time

from . import extras as ex
from . import firmware, icons, keys, pictures, services, steam, system, tiles
from .audio import Audio, CallAudio, step
from .deck import Decks, View
from .discord import Discord
from .obs import Obs
from .sounds import SoundBoard
from .util import field, log, spawn, why

SERVICES = ("playing", "weather", "calendar", "ha", "twitch", "steam")


def call_buttons(people, game, mic, whisper, app):
    """Where the extras go on the Discord page: (mic, whisper, app volume), None for no room or not wanted.

    They take the last free squares, so they stay put as people join. Whisper is the first to give way, as it has a place
    in the top bar, then the app, then the mic."""
    at = 4 if game else 5
    free = (0 if game else 1) if people > 5 else at - people + 1   # the sixth square is never a person's
    if people == 0:
        free = min(free, at - 2)   # the message has the top row
    mic = mic and free >= 1
    app = app and free >= (2 if mic else 1)
    whisper = whisper and free >= 1 + mic + app
    out = []
    for wanted in (mic, whisper, app):
        out.append(at if wanted else None)
        at -= bool(wanted)
    return tuple(out)


def k_line(slot, tile, label, value="", detail="", bar=-1, colour=0, lit=False, volume=0, icon="", hold=False, twice=False):
    return "\t".join(str(x) for x in ("K", slot, tile, field(label, 30), field(value, 14), field(detail, 22), bar, colour % 6, int(lit), volume, icon, int(hold), int(twice)))


def volume_line(slot, tile, label, app, colour):
    """A tile that works like the game's: top half louder, bottom half quieter, hold to mute."""
    if not app:
        return k_line(slot, tile, label, detail="Not playing", colour=colour)
    return k_line(slot, tile, label, "MUTE" if app["muted"] else "%d%%" % app["volume"], bar=app["volume"], colour=colour, volume=3 if app["muted"] else 1)


def gb(n):
    return "%.*f" % (1 if n < 10 else 0, n)


class Engine:
    def __init__(self, config, demo=False):
        self.config = config
        self.demo = [{"id": str(i), "name": n, "volume": v, "muted": m, "speaking": s} for i, (n, v, m, s) in enumerate(
            [("Alex", 100, 0, 0), ("Sam", 140, 0, 1), ("A very long nickname", 60, 0, 0), ("Jo", 80, 1, 0), ("MusicBot", 20, 0, 0), ("Page two", 200, 0, 0)], 1)] if demo else None
        self.demo_whisper = self.demo_muted = False
        self.audio = Audio()
        self.call = CallAudio(config)
        self.decks = Decks()
        self.discord = Discord(config)
        self.obs = Obs(config)
        self.games = system.Games(config, self.audio, lambda game: self.steam.name(game))
        self.steam = steam.Steam(lambda: self.games.steam)
        self.playing, self.weather = services.NowPlaying(), services.Weather()
        self.calendar, self.home, self.twitch = services.Calendar(config), services.HomeAssistant(config), services.Twitch(config)
        self.board = SoundBoard(config, self.call, self.decks.refresh)
        self.stats, self.pinger = system.Stats(), system.Pinger()
        self.extras = ex.Extras(self.audio, self.board, self.act)
        self.views = {}                 # by deck id
        self.notes = {}                 # by tile id: what to show for a moment, and until when
        self.gate = threading.RLock()
        self.old_firmware = lambda deck: None   # the window sets this, to offer an update
        self.decks.hello, self.decks.connected = self._hello, self._connected
        self.decks.touched, self.decks.render = self._touched, self.render
        self.discord.changed, self.discord.speaking_changed = self.decks.refresh, self.decks.speaking

    def start(self):
        for work in (self._poll_sound, self._poll_tiles, self._poll_apps):
            spawn(work, name=work.__name__)
        self.decks.start()
        if not self.demo:
            self.obs.start()
            if self.discord_needed():
                self.discord.start()
        if self.config["CallOn"]:
            spawn(self.call.start)
        if any(t["Kind"] in ("keys", "macro", "toggle") for t in tiles.every_tile(self.config["Pages"])) and keys.allowed():
            spawn(keys.prepare)

    def stop(self):
        self.decks.stop()
        self.board.stop_all()
        self.call.stop()
        self.config.flush()

    def pages_changed(self):
        """The window has changed something about the pages."""
        if self.discord_needed() and not self.demo:
            self.discord.start()
        self.decks.refresh()

    def discord_needed(self):
        c = self.config
        return c.discord_ready and (any(p["Discord"] for p in c["Profiles"]) or any(t["Kind"] in ("whisper", "dmic", "callmenu") or tiles.looks_at(t) in ("call", "dmic") for t in tiles.every_tile(c["Pages"])))

    # ---- Decks ----

    def _hello(self, hello):
        deck = self.config.use_deck(hello)
        with self.gate:
            view = self.views.setdefault(deck, View(deck))
        if view.app_tab < 0:
            view.tab = self.first_tab(deck)
        return view

    def _connected(self, deck):
        if deck.version < firmware.load()[0]:
            self.old_firmware(deck)

    def pages_of(self, view):
        return self.config.pages_of(view.id, self.demo is not None)

    def first_tab(self, deck):
        """The page a deck starts on: its own choice, the one marked in the editor, otherwise the first there is."""
        offset, pages = self.config.pages_of(deck, self.demo is not None)
        own = self.config.screen(deck)["Start"]
        if own == "discord" and offset:
            return 0
        for test in (lambda p: "go|" + p["Name"] == own, lambda p: p["First"]):
            at = next((i for i, (_, p) in enumerate(pages) if test(p)), None)
            if at is not None:
                return at + offset
        return 0

    def show_page(self, deck_id, page, sub=None):
        """Shows the page being edited, so changes can be seen on the deck. page counts from 0 in the deck's own pages."""
        with self.gate:
            view = self.views.get(deck_id)
            if view:
                offset, pages = self.pages_of(view)
                view.tab = page + offset
                view.sub = "p%ds%d" % (pages[page][0], sub) if sub is not None and page < len(pages) else None
        self.decks.refresh()

    def swap_state(self, a, b):
        """Two tiles changed places: what they were showing goes with them, as does anything in their submenus."""
        page = "k" not in a
        for more in [""] + ["k%d" % i for i in range(5)] if page else [""]:
            self.extras.swap(a + more, b + more)
            with self.gate:
                ex.swap(self.notes, a + more, b + more)
        with self.gate:
            for v in self.views.values():
                if v.sub in (a, b):
                    v.sub = None

    # ---- What a deck shows ----

    def _portrait(self, view):
        return self.config.screen(view.id)["Rotation"] % 2 == 0

    def _active(self, view):
        """(place in the whole list, page), or None for the Discord page."""
        offset, pages = self.pages_of(view)
        count = offset + len(pages)
        at = view.tab % count - offset if count else -1
        return pages[at] if at >= 0 else None

    def _squares(self, view, index, page):
        """What each of a page's six squares holds now, by tile id: p<page>s<square>, then k<button> inside a submenu."""
        all_ = [("p%ds%d" % (index, s), page["Tiles"][s]) for s in range(6)]
        opener = next((i for i, x in enumerate(all_) if x[0] == view.sub), None)
        if opener is None or all_[opener][1]["Kind"] not in tiles.MENUS:
            return all_
        menu, t = all_[opener]
        for k, s in enumerate(tiles.submenu_slots(opener, t["Arg"], self._portrait(view))):
            # People in a call are not tiles of the page's, so their squares are left for _call_menu.
            all_[s] = ("", tiles.new_tile()) if t["Kind"] == "callmenu" else ("%sk%d" % (menu, k), t["Sub"][k])
        return all_

    def _people(self):
        return [dict(p) for p in self.demo] if self.demo else self.discord.in_order()

    def _channel(self):
        return "Demo channel" if self.demo else self.discord.channel_name

    def _whispering(self):
        return self.demo_whisper if self.demo else self.discord.whispering

    def _call_menu(self, view, index, page):
        """The squares of an open call menu: everyone's volume, then the mic and whisper if there is room."""
        opener = next((s for s in range(6) if view.sub == "p%ds%d" % (index, s) and page["Tiles"][s]["Kind"] == "callmenu"), None)
        if opener is None or self._channel() is None:
            return []
        slots, people = tiles.submenu_slots(opener, page["Tiles"][opener]["Arg"], self._portrait(view)), self._people()
        each = len(slots) if len(people) <= len(slots) else len(slots) - 1   # the last square is for More
        pages = max(1, -(-len(people) // each))
        at, free = view.call_page % pages, len(slots) - len(people)
        out = [k_line(slots[i], p["id"], p["name"], bar=p["volume"], volume=5 + (2 if p["muted"] else 0) + (8 if p["speaking"] else 0))
               for i, p in enumerate(people[at * each:(at + 1) * each])]
        if pages > 1:
            out.append(k_line(slots[-1], "callmore", "More", detail="%d of %d" % (at + 1, pages), colour=5))
        if free >= 1:
            out.append(self._call_button(slots[-1], "dmic"))
        if free >= 2 and (people or self._whispering()):
            out.append(self._call_button(slots[-2], "whisper"))
        return out

    def _describe_discord(self, kind):
        """(detail, lit)"""
        if kind == "dmic":
            muted = self.demo_muted if self.demo else self.discord.self_muted
            return "No Discord" if muted is None else "Muted" if muted else "On", bool(muted)
        on = self._whispering()
        return "On" if on else "Not in a call" if self._channel() is None else "Off", on

    def _call_button(self, slot, kind):
        detail, lit = self._describe_discord(kind)
        return k_line(slot, kind, tiles.default_label(tiles.new_tile(kind)), detail=detail, colour=tiles.COLOUR[kind], lit=lit)

    def render(self, deck):
        view = deck.view
        screen = self.config.screen_line(view.id)
        offset, pages = self.pages_of(view)
        count = offset + len(pages)
        if not count:
            return [screen, "BEGIN\tHoboDeck\tAdd tiles in the HoboDeck app\t0\t\tD", "END"]
        # The pages before and after are named on the deck's back and forward buttons.
        name = lambda i: field("Discord" if i % count < offset else pages[i % count - offset][1]["Name"], 22)
        here = view.tab % count
        tab, around = (name(here), "\t%s\t%s" % (name(here - 1), name(here + 1))) if count > 1 else ("", "\t\t")
        active = self._active(view)
        if active:
            index, page = active
            return [screen, "BEGIN\t%s\t\t0\t%s\tC%s" % ("" if count > 1 else name(here), tab, around)] \
                + [self._tile_line(view, tile, s, t) for s, (tile, t) in enumerate(self._squares(view, index, page)) if t["Kind"]] \
                + self._call_menu(view, index, page) + ["END"]
        channel, people, whisper = self._channel(), self._people(), self._whispering()
        message = "Nobody else is here yet" if channel is not None else self.discord.status
        out = [screen, "BEGIN\t%s\t%s\t%d\t%s\tD%s" % (field(channel or "Discord", 46), field(message, 44), whisper, tab, around)]
        out += ["U\t%s\t%s\t%d\t%d\t%d" % (p["id"], field(p["name"], 30), p["volume"], bool(p["muted"]), bool(p["speaking"])) for p in people]
        g, app = self.games.current, self.audio.find("")
        if g:
            out.append("G\t%s\t%d\t%d" % (field(g["name"], 30), -1 if g["volume"] is None else g["volume"], g["muted"]))
        mic, quiet, volume = call_buttons(len(people), g is not None, channel is not None, channel is not None and bool(people or whisper), app is not None)
        if mic is not None:
            out.append(self._call_button(mic, "dmic"))
        if quiet is not None:
            out.append(self._call_button(quiet, "whisper"))
        if volume is not None:
            out.append(volume_line(volume, "app", app["name"], app, 4))
        return out + ["END"]

    def _tile_line(self, view, tile, slot, t):
        kind, arg, own = t["Kind"], t["Arg"], not t["Label"].strip()   # own: it has no label of the user's
        label, colour = tiles.label(t), t["Colour"]
        if kind == "appvol":
            app = self.audio.find(arg.split("|")[0])
            return volume_line(slot, tile, app["name"] if not arg and app and own else label, app, colour)
        if kind == "gamevol":
            g = self.games.current
            label = g["name"] if g and own else label
            if not g or g["volume"] is None:
                return k_line(slot, tile, label, detail="No sound yet" if g else "No game", colour=colour)
            return volume_line(slot, tile, label, g, colour)
        if kind in ("callmic", "callsnd"):
            mic = kind == "callmic"
            level, muted = self.config["CallMicLevel" if mic else "CallSoundLevel"], self.config["CallMicMuted" if mic else "CallSoundsMuted"]
            # The volume number: 1, and 2 while muted, 4 when it goes up to 200%.
            return k_line(slot, tile, label, "MUTE" if muted else "%d%%" % level, bar=level, colour=colour, volume=1 + 2 * muted + 4 * mic)
        try:
            v = self._describe(view, tile, t, own)
        except Exception as e:
            log("tile %s: %s: %s" % (kind, type(e).__name__, e))
            v = ex.TileView(detail="Failed")
        icon = icons.resolve(t)
        full = pictures.key(icon) if pictures.full(icon) and view.firmware >= pictures.SINCE else ""
        if full:
            v.detail = ""       # over a picture there is only a reading, or what a tap has just done
        with self.gate:
            note = self.notes.get(tile)
            if note and note[1] > time.monotonic():
                v.detail, v.lit = note[0], True
                if full:
                    v.value = ""
            elif note:
                del self.notes[tile]
        picture = None if full else v.icon if v.icon and t["Icon"] == "auto" else icons.get(icon)
        return k_line(slot, tile, v.label or label, v.value, v.detail, v.bar, colour, v.lit, 0, full or (picture.key if picture else ""), bool(t["Hold"]) and tiles.can_hold(kind),
                      bool(t["Double"]) and tiles.can_hold(kind))

    def _describe(self, view, tile, t, own):
        kind, arg, s, V = t["Kind"], t["Arg"], self.stats, ex.TileView
        if kind in tiles.STATS:
            n = {"cpu": s.cpu, "ram": s.ram, "gpu": s.gpu, "vram": s.vram, "gtemp": s.gpu_temp, "ctemp": s.cpu_temp}[kind]
            if n is None:
                return V("--", "No reading" if s.ready and kind != "cpu" else "", 0)
            used = {"ram": (s.ram_used, s.ram_total), "vram": (s.vram_used, s.vram_total)}.get(kind)
            return V("%d%s" % (round(n), " C" if kind in ("gtemp", "ctemp") else "%"), "%s / %d GB" % (gb(used[0]), round(used[1])) if used else "", min(100, round(n)))
        if kind in ex.KINDS:
            return self.extras.describe(tile, t)
        if kind == "steam":
            return self.steam.describe(arg, own)
        if kind == "calendar":
            return self.calendar.describe(arg, own)
        if kind == "playing":
            return self.playing.describe()
        if kind in SERVICES:
            return {"weather": self.weather, "ha": self.home, "twitch": self.twitch}[kind].describe(arg)
        if kind in ("mic", "mute"):
            muted = self.audio.muted(kind == "mic")
            return V(detail=("No mic" if kind == "mic" else "No output") if muted is None else "Muted" if muted else "On", lit=bool(muted),
                     icon=icons.muted(kind, muted))
        if kind in tiles.MENUS:
            lit = view.sub == tile
            if kind == "callmenu" and self._channel() is None:
                return V(detail="Not in a call", lit=lit)
            return V(detail="Tap to close" if lit else "%d in call" % len(self._people()) if kind == "callmenu" else "", lit=lit)
        if kind == "obs":
            detail, lit = self.obs.describe(arg)
            return V(detail=detail, lit=lit, icon=icons.muted(kind, lit and arg.startswith("mute|")))
        if kind in ("whisper", "dmic"):
            detail, lit = self._describe_discord(kind)
            return V(detail=detail, lit=lit, icon=icons.muted(kind, kind == "dmic" and lit))
        if kind == "calllive":
            return V(detail=self.call.problem or ("On" if self.call.on else "Off"), lit=self.call.on)
        if kind == "smart":
            # Shows what a tap would do now: as its label, or under the label it has been given.
            on = self.holds(arg)
            does = t["Sub"][0 if on else 1]
            will = tiles.label(does) if does["Kind"] else "Nothing to do"
            return V(detail="" if own else will, lit=on, label=will if own else None, icon=icons.get(icons.usual(does)) if does["Kind"] else None)
        if kind == "keys":
            return V(detail="" if own else arg)
        if kind == "fan":
            rpm, duty = system.fan(arg) if arg else (None, None)
            if rpm is None:
                return V("--", "No reading" if arg else "Choose a fan")
            return V("%d" % rpm, "rpm" + (", %d%%" % round(duty) if duty is not None else ""), -1 if duty is None else round(duty))
        if kind == "ping":
            ms, error = self.pinger.latest(arg)
            if ms is not None:
                return V("%d ms" % round(ms), "" if own else arg.strip())
            return V("--" if error else "...", error or "", lit=error is not None)   # stands out when the address stops answering
        return V()

    # ---- Touches ----

    def _touched(self, deck, tile, action):
        view = deck.view
        log("touch %s %s" % (tile, action))
        try:
            if tile == "tab":
                self._go(view, "prev" if action == "b" else "")
            elif re.fullmatch(r"p\d+s\d(k\d)?", tile):
                self._run_tile(view, tile, action)
            elif tile == "app":
                spawn(self._then_refresh, self.audio.apply, "", action)
            elif tile == "game":
                spawn(self._then_refresh, self.games.apply, action)
            elif tile == "callmore":
                view.call_page += 1
            elif tile in ("whisper", "dmic"):
                self._tap_discord(tile)
            elif self.demo:
                p = next((p for p in self.demo if p["id"] == tile), None)
                if p:
                    p.update(volume=step(p["volume"], action, 200), muted=action == "m" and not p["muted"])
            else:
                self.discord.apply(tile, action)
        except Exception as e:
            log("touch failed: %s: %s" % (type(e).__name__, e))
        self.decks.refresh()

    def _then_refresh(self, work, *args):
        work(*args)
        self.decks.refresh()

    def _go(self, view, to):
        """next (empty), prev, discord, or go|<page name>."""
        offset, pages = self.pages_of(view)
        count, at = offset + len(pages), view.tab
        if not count:
            return
        if to == "discord":
            at = 0 if offset else at
        elif to.startswith("go|"):
            at = next((i + offset for i, (_, p) in enumerate(pages) if p["Name"] == to[3:]), at)
        else:
            at += -1 if to == "prev" else 1
        view.tab, view.sub = at % count, None

    def _run_tile(self, view, tile, action):
        """Ids name the page and square, so a tap meant for a page that has just changed does nothing."""
        p, s, k = re.fullmatch(r"p(\d+)s(\d)(?:k(\d))?", tile).groups()
        pages = self.config["Pages"]
        if int(p) >= len(pages) or int(s) > 5:
            return
        t, menu = pages[int(p)]["Tiles"][int(s)], None   # menu: the submenu to close afterwards, if it is set to
        if k is not None:
            if t["Kind"] != "submenu" or int(k) > 4:
                return
            menu = "p%ss%s" % (p, s) if tiles.submenu_closes(t["Arg"]) else None
            t = t["Sub"][int(k)]
        shown, held = tile, action == "h"
        if held:
            if not t["Hold"]:
                return
            t, tile = t["Hold"], tile + "h"
        elif action == "d":
            if not t["Double"]:
                return
            t, tile = t["Double"], tile + "d"
        if t["Kind"] == "smart":
            yes = self.holds(t["Arg"])
            log("smart tile: %s %s" % (tiles.looks_at(t), "yes" if yes else "no"))
            t, tile = t["Sub"][0 if yes else 1], tile + ("t" if yes else "e")
        kind, arg = t["Kind"], t["Arg"]
        if kind == "page":
            self._go(view, arg)
        elif kind in tiles.MENUS:
            view.call_page, view.sub = 0, None if view.sub == tile else tile
        elif kind == "appvol":
            spawn(self._then_refresh, self.audio.apply, arg.split("|")[0], action)
        elif kind == "gamevol":
            spawn(self._then_refresh, self.games.apply, action)
        elif kind in ("callmic", "callsnd"):
            spawn(self._then_refresh, self.call.tap, kind == "callmic", action)
        elif self._tappable(t):
            if (kind == "obs" and self.obs.asks(tile, arg)) or (kind == "steam" and self.steam.asks(tile, arg, held)):
                menu = None   # stay open for the second tap
            if menu and view.sub == menu:
                view.sub = None
            spawn(self._tap, t, tile, menu or shown, held, name="tile")

    def holds(self, arg):
        """Is a smart tile's If true now?"""
        what, _, detail = arg.partition("|")
        if what == "app":
            return system.running(detail)
        if what == "front":
            return tiles.plays({"Games": detail}, system.front_app())
        if what == "game":
            return self.games.current is not None
        if what == "playing":
            return self.playing.on()
        if what in ("mic", "mute"):
            return bool(self.audio.muted(what == "mic"))
        if what == "time":
            now = time.localtime()
            return tiles.between(detail, now.tm_hour * 60 + now.tm_min)
        if what == "call":
            return self._channel() is not None
        if what == "dmic":
            return self._describe_discord("dmic")[1]
        if what in ("obs", "scene"):
            return self.obs.holds(arg)
        return what == "ha" and self.home.ready and bool(self.home.describe(detail).lit)

    def _tappable(self, t):
        kind, arg = t["Kind"], t["Arg"]
        if kind in ex.KINDS:
            return kind in ex.TAPPABLE
        return {"ha": services.HomeAssistant.tappable, "twitch": services.Twitch.tappable, "steam": steam.tappable}.get(
            kind, lambda a: kind not in ("", "ping", "fan", "weather", "calendar") + tiles.STATS)(arg)

    def _tap(self, t, tile, shown, held):
        kind = t["Kind"]
        log("tile " + kind)
        try:
            note = self._do(t, tile, held)
        except Exception as e:
            note = why(e)
            log("tile %s failed: %s: %s" % (kind, type(e).__name__, e))
        if note and held:
            note = note.replace("Tap again", "Hold again")
        with self.gate:
            self.notes.pop(shown, None)   # such as "Tap again", now that it has been
            if note:
                self.notes[shown] = (note, time.monotonic() + (steam.ASK_FOR if kind == "steam" and " again to " in note else 3 if " again to " in note else 2))
        self.decks.refresh()
        if kind == "steam" and note == "Closing":
            self._see_it_close(shown, held)

    def _see_it_close(self, shown, held, seconds=8):
        """Some games take their time, and some ignore being asked: say so, as the next try forces them."""
        end = time.monotonic() + seconds
        while self.steam.still_open() and time.monotonic() < end:
            time.sleep(0.5)
        left = self.steam.still_open()
        log("steam: the game " + ("is still open" if left else "has closed"))
        note, lasts = ("Hold to force it" if held else "Tap to force it", steam.FORCE_FOR - 10) if left else ("Closed", 2)
        with self.gate:
            self.notes[shown] = (note, time.monotonic() + lasts)
        self.decks.refresh()

    def _do(self, t, tile, held=False):
        """Does what a tile does. Returns a short note to show for a moment, or None."""
        kind, arg = t["Kind"], t["Arg"]
        if kind in ("whisper", "dmic"):
            return self._tap_discord(kind)
        if kind in ex.KINDS:
            return self.extras.tap(tile, t)
        if kind == "steam":
            return self.steam.tap(tile, arg, held)
        if kind == "obs":
            return self.obs.tap(tile, arg)
        if kind == "ha":
            return self.home.tap(arg)
        if kind == "twitch":
            return self.twitch.tap(arg)
        if kind == "calllive":
            self.call.set(not self.call.on)
            return self.call.problem
        return self.act(kind, arg)

    def act(self, kind, arg=""):
        """The simple actions, which macros share."""
        if kind == "keys":
            keys.send(arg)
        elif kind == "playing":
            return self.playing.control("PlayPause")
        elif kind == "media":
            if arg in ("VolumeUp", "VolumeDown"):
                self.audio.nudge(5 if arg == "VolumeUp" else -5)
                return None
            return self.playing.control(arg or "PlayPause")
        elif kind in ("mute", "mic"):
            self.audio.toggle_mute(kind == "mic")
        elif kind == "open":
            return system.open_it(arg)
        elif kind in ("screenshot", "snip"):
            return system.screenshot(kind == "snip")
        return None

    def _tap_discord(self, kind):
        if self.demo:
            if kind == "dmic":
                self.demo_muted = not self.demo_muted
            else:
                self.demo_whisper = not self.demo_whisper
        elif kind == "dmic":
            if not self.discord.toggle_self_mute():
                return "No Discord"
        elif not self.discord.whispering and not self.discord.people:
            return "Nobody to turn down"
        else:
            self.discord.toggle_whisper()
        return None

    # ---- Keeping up to date ----

    def _poll_sound(self):
        while True:
            try:
                if self.decks.now() and (self.audio.poll() | self.games.poll()):
                    self.decks.refresh()
            except Exception as e:
                log("sound: %s: %s" % (type(e).__name__, e))
            time.sleep(1.5)

    def _poll_tiles(self):
        """Keeps custom pages current: readings every second, and lit buttons such as the mic."""
        while True:
            time.sleep(1)
            try:
                kinds, on = set(), []
                for d in self.decks.now():
                    active = self._active(d.view)
                    if active:
                        on.append(d)
                        kinds |= {t["Kind"] for _, t in self._squares(d.view, *active)}
                if kinds & set(tiles.STATS):
                    self.stats.sample(kinds)
                if "net" in kinds:
                    self.extras.net.sample()
                for d in on:
                    d.refresh()
            except Exception as e:
                log("tiles: %s: %s" % (type(e).__name__, e))

    def _poll_apps(self):
        """Pages for apps and games: shows a page while one of its programs is in front, or its game is being played."""
        while True:
            time.sleep(0.7)
            try:
                decks = self.decks.now()
                if not decks or not any(p["Games"].strip() for p in self.config["Pages"]):
                    continue
                g = self.games.current
                names = [system.front_app(), g["exe"] if g else None, g["name"] if g else None, self.steam.now_playing()]
                if (names[0] or "").startswith("hobodeck"):
                    continue   # setting HoboDeck up should not change the page being set up
                for d in decks:
                    pages = [p for _, p in self.pages_of(d.view)[1]]
                    app = next((n for n in names if n and any(tiles.plays(p, n) for p in pages)), None) if self.config.screen(d.view.id)["FollowApps"] else None
                    # Seen twice running, so that passing through Alt+Tab changes nothing.
                    steady, d.view.app_seen = app == d.view.app_seen, app
                    if steady:
                        self.follow(d, app)
            except Exception as e:
                log("apps: %s: %s" % (type(e).__name__, e))

    def follow(self, deck, app):
        v = deck.view
        if app == v.app:
            return
        v.app = app
        offset, pages = self.pages_of(v)
        page = next((i for i, (_, p) in enumerate(pages) if app and tiles.plays(p, app)), None)
        if page is not None:
            if v.app_tab < 0:
                v.tab_before = v.tab
            v.app_tab = v.tab = page + offset
            v.sub = None
        elif v.app_tab >= 0:
            if v.tab == v.app_tab:   # back where it was, unless the page was changed by hand meanwhile
                v.tab, v.sub = v.tab_before, None
            v.app_tab = v.tab_before = -1
        deck.refresh()
