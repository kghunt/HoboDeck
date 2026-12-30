"""Ties everything together: what each deck shows, and what a touch does."""
import re
import threading
import time

from . import alerts as al
from . import extras as ex
from . import epic, firmware, icons, keys, live, offline, packs, pictures, push, scripts, servers, services, steam, system, tiles
from .audio import Audio, CallAudio, is_level, step
from .deck import Decks, View
from .discord import Discord, extra
from .fps import Fps
from .gamedata import GameData
from .lights import Lights
from .obs import Obs
from .sounds import SoundBoard, beep
from .util import field, log, spawn, why

SERVICES = ("playing", "weather", "calendar", "ha", "twitch", "steam", "epic", "server", "fps", "gamedata", "light", "pack", "script")
FLASH = 1.5      # seconds that a tile shows what holding it or a double tap has just done


def call_buttons(people, game, mic, whisper, app, own=False):
    """Where the extras go on the Discord page: (mic, whisper, app volume, game), None for no room or not wanted.

    They take the last free squares, so they stay put as people join. Whisper is the first to give way, as it has a place
    in the top bar, then the app, then the mic. The game has the sixth square to itself, and no place here, unless the user
    has put a tile of their own there: then it takes the next, before the others."""
    last = game or own
    at = 4 if last else 5
    free = (0 if last else 1) if people > 5 else at - people + 1   # the sixth square is never a person's
    if people == 0:
        free = min(free, at - 2)   # the message has the top row
    moved = None
    if game and own and free >= 1:
        moved, at, free = at, at - 1, free - 1
    mic = mic and free >= 1
    app = app and free >= (2 if mic else 1)
    whisper = whisper and free >= 1 + mic + app
    out = []
    for wanted in (mic, whisper, app):
        out.append(at if wanted else None)
        at -= bool(wanted)
    return (*out, moved)


def person_line(slot, p):
    """Somebody in the call, as a tile. It has their Discord id, so taps and the green speaking border work as on the Discord page."""
    return k_line(slot, p["id"], p["name"], bar=p["volume"], volume=5 + (2 if p["muted"] else 0) + (8 if p["speaking"] else 0))


def k_line(slot, tile, label, value="", detail="", bar=-1, colour=0, lit=False, volume=0, icon="", hold=False, twice=False):
    return "\t".join(str(x) for x in ("K", slot, tile, field(label, 30), field(value, 14), field(detail, 22), bar, colour % 6, int(lit), volume, icon, int(hold), int(twice)))


def volume_line(slot, tile, label, app, colour):
    """A tile that works like the game's: louder, quieter and mute, or a slider, as the deck is set."""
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
        self.epic, self.servers = epic.Epic(config), servers.Servers(lambda: self.games.current)
        self.fps, self.data = Fps(), GameData(lambda: self.games.current)
        self.lights, self.packs = Lights(config), packs.Packs(config)
        self.playing, self.weather = services.NowPlaying(), services.Weather()
        self.calendar, self.home, self.twitch = services.Calendar(config), services.HomeAssistant(config), services.Twitch(config)
        self.board = SoundBoard(config, self.call, self.decks.refresh)
        self.stats, self.pinger = system.Stats(), system.Pinger()
        self.extras = ex.Extras(self.audio, self.board, self.act)
        self.alerts, self.self_acting = al.Alerts(self.decks.refresh, lambda: spawn(beep)), al.SelfActing()
        self.scripts = scripts.Scripts(config, self.decks.refresh, self._pushed)
        self.live = live.Live(self.packs, self.scripts)
        self.pushed = None                       # hears alerts from other programs
        self.alerts.cpu, self.alerts.gpu = lambda: self.stats.cpu_temp, lambda: self.stats.gpu_temp
        self.alerts.holds, self.alerts.events, self.alerts.stream = self.holds, self.calendar.coming, self.obs.live
        self.discord.wants_notes = lambda: any(r["On"] and r["Kind"] == "dm" for r in config["Alerts"])
        self.discord.wants_call = lambda: any(t["Kind"] == "dcall" and extra(t["Arg"]) for t in tiles.every_tile(config["Pages"]))
        self.demo_call = set()
        self.discord.notified = lambda note: self.alerts.message(config["Alerts"], note)
        self.waiting = []               # what smart tiles acting by themselves could not do yet; only used by _act_alone
        self.views = {}                 # by deck id
        self.notes = {}                 # by tile id: what to show for a moment, and until when
        self.turns = {}                 # by volume tile: what is still to be done to it
        self.flashes = {}               # by tile id: (the tile it stands in for, that one's id, until when)
        self.gate = threading.RLock()
        self.open_apps = None      # the programs open now, or None until the first look or if no page needs it
        self.old_firmware = lambda deck: None   # the window sets this, to offer an update
        self.decks.hello, self.decks.connected = self._hello, self._connected
        self.decks.touched, self.decks.render = self._touched, self.render
        self.decks.paired, self.decks.moved = config.paired, config.moved
        self.discord.changed, self.discord.speaking_changed = self.decks.refresh, self.decks.speaking

    def start(self):
        self.pushed = push.Listener(self._pushed, set_=self.scripts.set)
        for work in (self._poll_sound, self._poll_tiles, self._poll_apps, self._poll_alerts):
            spawn(work, name=work.__name__)
        self.decks.start()
        if not self.demo:
            self.pushed.start()
            self.scripts.listen()
            self.obs.start()
            if self.discord_needed():
                self.discord.start()
        if self.config["CallOn"]:
            spawn(self.call.start)
        if any(t["Kind"] in ("keys", "macro", "toggle") for t in tiles.every_tile(self.config["Pages"])) and keys.allowed():
            spawn(keys.prepare)

    def stop(self):
        if self.pushed:
            self.pushed.stop()
        self.scripts.stop()
        self.scripts.save()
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
        return c.discord_ready and (any(r["On"] and r["Kind"] == "dm" or al.looks_at(r) in ("call", "dmic") for r in c["Alerts"]) or any(p["Discord"] and not p["Hidden"] for p in c["Pages"]) or any(t["Kind"] in ("whisper", "dmic", "dcall", "callmenu") or tiles.looks_at(t) in ("call", "dmic") for t in tiles.every_tile(c["Pages"])))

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
        pages = self.config.pages_of(deck, self.demo is not None)
        own = self.config.screen(deck)["Start"]
        for test in (lambda p: own == "discord" if p["Discord"] else "go|" + p["Name"] == own, lambda p: p["First"]):
            at = next((i for i, (_, p) in enumerate(pages) if test(p)), None)
            if at is not None:
                break
        at = at or 0
        return self.turn(pages, at, 1) if self.closed(pages, at) else at

    # ---- Pages that are skipped while their apps are closed ----

    @staticmethod
    def _skips(page, open_):
        return open_ is not None and page["OnlyOpen"] and bool(page["Games"].strip()) and not any(tiles.plays(page, n) for n in open_)

    def closed(self, pages, tab):
        """Is this one to skip?"""
        return tab < len(pages) and self._skips(pages[tab][1], self.open_apps)

    def turn(self, pages, at, by):
        """The page after this one (by is 1) or before it (-1). It is the same one if all the others are skipped. If every page would be, none is."""
        count = len(pages)
        return next((to for to in ((at + by * i) % count for i in range(1, count + 1)) if not self.closed(pages, to)), (at + by) % count)

    def look_open(self, playing=()):
        """Sees what is open, and redraws the decks if that changes which pages they skip."""
        pages, was = self.config["Pages"], self.open_apps
        self.open_apps = system.open_apps() | {n for n in playing if n} if any(p["OnlyOpen"] for p in pages) else None
        if [self._skips(p, was) for p in pages] != [self._skips(p, self.open_apps) for p in pages]:
            self.decks.refresh()

    def leave_closed(self, deck):
        """Leaves a page whose app has closed."""
        v = deck.view
        pages = self.pages_of(v)
        count = len(pages)
        if not count or v.tab % count == v.asked or not self.closed(pages, v.tab % count):
            return
        to = self.first_tab(v.id)
        if to != v.tab % count:
            v.tab, v.sub = to, None
            deck.refresh()

    def show_page(self, deck_id, page, sub=None):
        """Shows the page being edited, so changes can be seen on the deck. page counts from 0 in the deck's own pages."""
        with self.gate:
            view = self.views.get(deck_id)
            if view:
                place = self.config.place_of(self.config.profile_of(deck_id), page)
                at = next((n for n, (i, _) in enumerate(self.pages_of(view)) if i == place), None)
                if at is not None:      # it may be hidden
                    view.tab = at
                view.sub = "p%ds%d" % (place, sub) if sub is not None and at is not None else None
        self.decks.refresh()

    def swap_state(self, a, b):
        """Two tiles changed places: what they were showing goes with them, as does anything in their submenus."""
        page = "k" not in a
        for more in [""] + ["k%d" % i for i in range(5)] if page else [""]:
            self.extras.swap(a + more, b + more)
            with self.gate:
                ex.swap(self.notes, a + more, b + more)
                ex.swap(self.flashes, a + more, b + more)
        with self.gate:
            for v in self.views.values():
                if v.sub in (a, b):
                    v.sub = None

    # ---- What a deck shows ----

    def _portrait(self, view):
        return self.config.screen(view.id)["Rotation"] % 2 == 0

    def _active(self, view):
        """(place in the whole list, page), or None when there are none."""
        pages = self.pages_of(view)
        return pages[view.tab % len(pages)] if pages else None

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
        out = [person_line(slots[i], p) for i, p in enumerate(people[at * each:(at + 1) * each])]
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
        """The page, with any alert over it."""
        lines = self._render_page(deck)
        a = self.alerts.now() if deck.view.firmware >= al.SINCE else None
        lines = lines[:-1] + [al.line(a), lines[-1]] if a else lines
        return lines + offline.tell(self.config, deck, deck.view, self.lights.find) if deck.view.firmware >= offline.SINCE else lines

    def _render_page(self, deck):
        view = deck.view
        screen = self.config.screen_line(view.id)
        pages = self.pages_of(view)
        count = len(pages)
        if not count:
            return [screen, "BEGIN\tHoboDeck\tAdd tiles in the HoboDeck app\t0\t\tD", "END"]
        # The pages before and after are named on the deck's back and forward buttons.
        name = lambda i: field(pages[i][1]["Name"], 22)
        here = view.tab % count
        before, after = (self.turn(pages, here, by) for by in (-1, 1))
        tab, around = (name(here), "\t%s\t%s" % (name(before), name(after))) if after != here else ("", "\t\t")
        index, page = pages[here]
        mine, own = page["Tiles"][tiles.OWN], "p%ds%d" % (index, tiles.OWN)
        channel, people, whisper = self._channel(), self._people(), self._whispering()
        if not page["Discord"] or (mine["Kind"] in tiles.MENUS and view.sub == own):
            under = []
            if page["Discord"]:     # with a submenu open it is drawn as a page of tiles, as those can cover people
                covered = tiles.submenu_slots(tiles.OWN, mine["Arg"], self._portrait(view))
                under = [person_line(s, p) for s, p in enumerate(people[:5]) if s not in covered] + [x for s, x in self._call_extras(page, len(people)) if s not in covered]
            return [screen, "BEGIN\t%s\t\t0\t%s\tC%s" % ("" if tab else name(here), tab, around)] \
                + [self._tile_line(view, tile, s, t) for s, (tile, t) in enumerate(self._squares(view, index, page)) if t["Kind"]] \
                + under + self._call_menu(view, index, page) + self._live_lines(view, index, page) + ["END"]
        message = "Nobody else is here yet" if channel is not None else self.discord.status
        out = [screen, "BEGIN\t%s\t%s\t%d\t%s\tD%s" % (field(channel or "Discord", 46), field(message, 44), whisper, tab, around)]
        out += ["U\t%s\t%s\t%d\t%d\t%d" % (p["id"], field(p["name"], 30), p["volume"], bool(p["muted"]), bool(p["speaking"])) for p in people]
        g = self.games.current if tiles.shows(page, "game") else None
        if g and not mine["Kind"]:
            out.append("G\t%s\t%d\t%d" % (field(g["name"], 30), -1 if g["volume"] is None else g["volume"], g["muted"]))
        out += [x for _, x in self._call_extras(page, len(people))]
        if mine["Kind"]:
            out.append(self._tile_line(view, own, tiles.OWN, mine))
        return out + ["END"]

    def _live_lines(self, view, index, page):
        if not page["Live"]:
            return []
        covered = [s for s, (tile, _) in enumerate(self._squares(view, index, page)) if tile != "p%ds%d" % (index, s)]
        return self.live.lines(page, view.live_turn, covered, self._note_on)

    def _note_on(self, tile):
        """What a tap on one of a live page's tiles has just done, or None."""
        with self.gate:
            note = self.notes.get(tile)
            if note and note[1] > time.monotonic():
                return note[0]
            self.notes.pop(tile, None)
        return None

    def _call_extras(self, page, people):
        """The mic, whisper, music and moved game tiles of the Discord page: [(square, line)...]."""
        in_call = self._channel() is not None
        g = self.games.current if tiles.shows(page, "game") else None
        app = self.audio.find("") if tiles.shows(page, "music") else None
        mic, quiet, volume, game = call_buttons(people, g is not None, in_call and tiles.shows(page, "mic"),
                                                in_call and tiles.shows(page, "whisper") and bool(people or self._whispering()), app is not None, bool(page["Tiles"][tiles.OWN]["Kind"]))
        out = []
        if mic is not None:
            out.append((mic, self._call_button(mic, "dmic")))
        if quiet is not None:
            out.append((quiet, self._call_button(quiet, "whisper")))
        if volume is not None:
            out.append((volume, volume_line(volume, "app", app["name"], app, 4)))
        if game is not None:
            out.append((game, k_line(game, "game", g["name"], detail="No sound yet", colour=1) if g["volume"] is None else volume_line(game, "game", g["name"], g, 1)))
        return out

    def _tile_line(self, view, tile, slot, t):
        """A square's tile, or for a moment the one that its hold or double tap stands for, so nobody has to remember which that was."""
        with self.gate:
            f = self.flashes.get(tile)
            if f and time.monotonic() >= f[2]:
                f = self.flashes.pop(tile) and None
        marks = [int(bool(t[k]) and tiles.can_hold(t["Kind"], t["Arg"])) for k in ("Hold", "Double")]
        if f:
            return self._line(view, tile, slot, {**f[0], "Colour": t["Colour"], "Icon": f[0]["Icon"] or "auto"}, marks, f[1], True)
        return self._line(view, tile, slot, t, marks, tile, False)

    def _line(self, view, tile, slot, t, marks, acts, flash):
        kind, arg, own = t["Kind"], t["Arg"], not t["Label"].strip()   # own: it has no label of the user's
        label, colour = tiles.label(t), t["Colour"]
        if kind == "appvol":
            app = self.audio.find(arg.split("|")[0])
            return volume_line(slot, tile, app["name"] if not arg and app and own else label, app, colour)
        if tiles.is_level(kind, arg) and not flash:
            on, bright, why_not = self.lights.level(arg)
            if why_not:
                return k_line(slot, tile, label, detail=why_not, colour=colour)
            return k_line(slot, tile, label, "%d%%" % bright if on else "OFF", bar=bright, colour=colour, volume=17 + 2 * (not on))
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
            v = self._describe(view, acts, t, own)
        except Exception as e:
            log("tile %s: %s: %s" % (kind, type(e).__name__, e))
            v = ex.TileView(detail="Failed")
        if flash:
            v.value = "" if v.value == "--" else v.value
            v.detail = "" if v.detail == "Loading" else v.detail
            v.lit = v.lit or not v.detail       # with no on or off to tell, just stand out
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
        return k_line(slot, tile, v.label or label, v.value, v.detail, v.bar, v.colour if v.colour >= 0 else colour, v.lit, 0, full or (picture.key if picture else ""), *marks)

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
        if kind in ("steam", "epic", "server", "pack"):
            return {"steam": self.steam, "epic": self.epic, "server": self.servers, "pack": self.packs}[kind].describe(arg, own)
        if kind == "script":
            return self.scripts.describe(arg)
        if kind == "fps":
            return self.fps.describe(arg, self.games.current is not None)
        if kind in ("gamedata", "light"):
            return (self.data if kind == "gamedata" else self.lights).describe(arg)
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
        if kind == "obshealth":
            return self.obs.health(arg)
        if kind == "obs":
            detail, lit = self.obs.describe(arg)
            return V(detail=detail, lit=lit, icon=icons.muted(kind, lit and arg.startswith("mute|")))
        if kind in ("whisper", "dmic"):
            detail, lit = self._describe_discord(kind)
            return V(detail=detail, lit=lit, icon=icons.muted(kind, kind == "dmic" and lit))
        if kind == "dcall":
            on = self._call_on(arg)
            if self.demo is None:
                why_not = "No Discord" if self.discord.self_muted is None else "Not in a call" if arg != "deafen" and self._channel() is None else "" if self.discord.allowed(arg) else "Tap to allow"
                if why_not:
                    return V(detail=why_not, lit=bool(on))
            return V(detail="" if arg == "leave" else "On" if on else "Off", lit=bool(on))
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
        if not is_level(action):        # a slider sends many
            log("touch %s %s" % (tile, action))
        try:
            if tile == "tab":
                self._go(view, "prev" if action == "b" else "")
            elif tile.startswith("alert:"):
                self._tap_alert(view, tile[6:], action)
            elif re.fullmatch(r"p\d+s\d(k\d)?", tile):
                self._run_tile(view, tile, action)
            elif tile == "app":
                self._in_turn(tile, self.audio.apply, "", action)
            elif tile == "game":
                self._in_turn(tile, self.games.apply, action)
            elif tile == "callmore":
                view.call_page += 1
            elif live.is_live(tile):
                if action == "p":
                    self._tap_live(view, tile)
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

    def _go(self, view, to):
        """next (empty), prev, discord, or go|<page name>."""
        pages = self.pages_of(view)
        count, at = len(pages), view.tab
        if not count:
            return
        if to == "discord":
            at = next((i for i, (_, p) in enumerate(pages) if p["Discord"]), at)
        elif to.startswith("go|"):
            at = next((i for i, (_, p) in enumerate(pages) if p["Name"] == to[3:] and not p["Discord"]), at)
        else:
            at = self.turn(pages, at % count, -1 if to == "prev" else 1)
        view.tab, view.sub, view.live_turn = at % count, None, 0
        view.asked = view.tab if to.startswith("go|") else -1

    def _tap_live(self, view, tile):
        if tile == live.MORE:
            view.live_turn += 1
            return
        active = self._active(view)
        item = self.live.find(active[1], tile) if active else None
        if not item or not item.tap:
            return
        log("live tile " + (active[1]["Live"] if active[1]["Live"] in (live.CLAUDE, live.SCRIPT) else "pack"))

        def work():
            try:
                note = item.tap()
            except Exception as e:
                note = why(e)
                log("live tile: %s" % note)
            if note:
                with self.gate:
                    self.notes[tile] = (note, time.monotonic() + 2)
            self.decks.refresh()
        spawn(work, name="tile")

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
        twice = action == "d"
        if twice:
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
            self._in_turn(tile, self.audio.apply, arg.split("|")[0], action)
        elif tiles.is_level(kind, arg):
            self._in_turn(tile, self.lights.slide, arg, action)
        elif kind == "gamevol":
            self._in_turn(tile, self.games.apply, action)
        elif kind in ("callmic", "callsnd"):
            self._in_turn(tile, self.call.tap, kind == "callmic", action)
        elif self._tappable(t):
            if self._asks(t, tile, held):
                menu = None   # stay open for the second tap
            if held or twice:
                self._show_done(menu or shown, tile, t)
            if menu and view.sub == menu:
                view.sub = None
            spawn(self._tap, t, tile, menu or shown, held, twice, name="tile")

    def _in_turn(self, tile, work, *args):
        """Does what a volume tile was told, in order. A slider sends its level faster than that can go, so only the newest counts."""
        with self.gate:
            todo = self.turns.get(tile)
            if todo is not None:
                if todo and is_level(todo[-1][1][-1]) and is_level(args[-1]):
                    todo.pop()
                todo.append((work, args))
                return
            self.turns[tile] = [(work, args)]
        spawn(self._take_turns, tile)

    def _take_turns(self, tile):
        while True:
            with self.gate:
                todo = self.turns[tile]
                if not todo:
                    del self.turns[tile]
                    return
                work, args = todo.pop(0)
            try:
                work(*args)
            except Exception as e:
                log("volume failed: %s: %s" % (type(e).__name__, e))
            self.decks.refresh()

    def _show_done(self, shown, tile, does):
        with self.gate:
            self.flashes[shown] = (does, tile, time.monotonic() + FLASH)
        back = threading.Timer(FLASH + 0.03, self.decks.refresh)
        back.daemon = True
        back.start()

    def _asks(self, t, tile, held=False):
        """Would this only ask for a second tap?"""
        return (t["Kind"] == "obs" and self.obs.asks(tile, t["Arg"])) or (t["Kind"] == "steam" and self.steam.asks(tile, t["Arg"], held)) \
            or (t["Kind"] == "epic" and self.epic.asks(tile, t["Arg"], held)) or (t["Kind"] == "server" and self.servers.asks(tile))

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
        return {"ha": services.HomeAssistant.tappable, "twitch": services.Twitch.tappable, "steam": steam.tappable, "epic": steam.tappable, "pack": packs.tappable}.get(
            kind, lambda a: kind not in ("", "ping", "fan", "weather", "calendar", "obshealth", "fps", "gamedata", "script") + tiles.STATS)(arg)

    def _tap(self, t, tile, shown, held, twice=False):
        kind, game = t["Kind"], self.epic if t["Kind"] == "epic" else self.steam if t["Kind"] == "steam" else None
        log("tile " + kind)
        try:
            note = self._do(t, tile, held)
        except Exception as e:
            note = why(e)
            log("tile %s failed: %s: %s" % (kind, type(e).__name__, e))
        if note and held:
            note = note.replace("Tap again", "Hold again")
        if note and twice:
            note = note.replace("Tap again to", "Double-tap to")
        with self.gate:
            self.notes.pop(shown, None)   # such as "Tap again", now that it has been
            if note:
                asks = re.search(" again to |Double-tap to ", note)
                self.notes[shown] = (note, time.monotonic() + (2 if not asks else steam.ASK_FOR if game else servers.ASK_FOR if kind == "server" else 3))
        self.decks.refresh()
        if game and note == "Closing":
            self._see_it_close(game, shown, held, twice)

    def _see_it_close(self, game, shown, held, twice=False, seconds=8):
        """Some games take their time, and some ignore being asked: say so, as the next try forces them."""
        end = time.monotonic() + seconds
        while game.still_open() and time.monotonic() < end:
            time.sleep(0.5)
        left = game.still_open()
        log("the game " + ("is still open" if left else "has closed"))
        note, lasts = ("Hold to force it" if held else "Double-tap to force" if twice else "Tap to force it", steam.FORCE_FOR - 10) if left else ("Closed", 2)
        with self.gate:
            self.notes[shown] = (note, time.monotonic() + lasts)
        self.decks.refresh()

    def _do(self, t, tile, held=False):
        """Does what a tile does. Returns a short note to show for a moment, or None."""
        kind, arg = t["Kind"], t["Arg"]
        if kind in ("whisper", "dmic"):
            return self._tap_discord(kind)
        if kind == "dcall":
            return self._tap_call(arg)
        if kind in ex.KINDS:
            return self.extras.tap(tile, t)
        if kind in ("steam", "epic"):
            return (self.steam if kind == "steam" else self.epic).tap(tile, arg, held)
        if kind == "server":
            return self.servers.tap(tile, arg)
        if kind in ("light", "pack"):
            return (self.lights if kind == "light" else self.packs).tap(arg)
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

    def _call_on(self, what):
        """None while it is not known, or for something with no on and off."""
        what = "stream" if what == "game" else what
        if self.demo:
            return what in self.demo_call
        d = self.discord
        return {"deafen": d.self_deafened, "stream": d.streaming, "camera": d.filming}.get(what)

    def _tap_call(self, what):
        """Streaming, the camera, deafening or leaving, from a tile. Returns a short note, or None."""
        d = self.discord
        if self.demo:
            if what != "leave":
                self.demo_call ^= {"stream" if what == "game" else what}
            return None
        if d.self_muted is None:
            return "No Discord"
        if what == "deafen":
            return None if d.toggle_deafen() else "No Discord"
        if d.channel_name is None:
            return "Not in a call"
        if what == "leave":
            return None if d.leave_call() else "Discord said no"
        if not d.allowed(what):
            d.reauthorise()
            self._show_discord()    # the question is asked there
            return "Allow in Discord"
        if what == "camera":
            return None if d.toggle_camera() else "Discord said no"
        on, pid = not d.streaming, 0
        if on:
            pid = next((s["pid"] for s in self.games.streams if s["pid"]), 0) if self.games.current else 0     # what makes its sound
            if not pid and what == "game":
                return "No sound yet" if self.games.current else "No game"
        if not d.toggle_stream(pid):
            return "Discord said no"
        if on and not pid:
            self._show_discord()    # it asks what to show
        return None

    @staticmethod
    def _show_discord():
        window = system.find_window("discord", "vesktop")
        if window:
            system.bring(window)

    # ---- Alerts ----

    def _pushed(self, p, seconds):
        """An alert another program sent."""
        now = self.decks.now()
        if not now:
            raise ValueError("No deck is connected")
        if not any(d.version >= al.SINCE for d in now):
            raise ValueError("The deck needs newer firmware")
        return self.alerts.raise_(push.rule(p), p["Title"], p["Text"], None, seconds)

    def _tap_alert(self, view, key, action):
        i = int(action) - 1 if action.isdigit() else -1
        a = self.alerts.dismiss(key, i)
        if not a or not 0 <= i < len(a["rule"]["Buttons"]):
            return
        b = a["rule"]["Buttons"][i]
        log("alert button " + b["Kind"])
        if b["Kind"] == "page":
            self._go(view, b["Arg"])
        elif b["Kind"] != "answer":     # that one is for the program that sent it
            spawn(self._do_alert, b, a, "alert%s%d" % (a["rule"]["Id"], i))

    def _do_alert(self, b, a, tile):
        problem = None
        try:
            if b["Kind"] == "reply":
                problem = al.reply(self.discord, system, keys, a["channel"], b["Arg"])
            else:
                if b["Kind"] == "smart":
                    b = b["Sub"][0 if self.holds(b["Arg"]) else 1]
                if self._asks(b, tile):     # going live and closing a game still ask, and there is nothing left here to ask on
                    problem = "That needs its own tile, as it asks first"
                elif b["Kind"]:
                    note = self._do(b, tile)
                    problem = note if note == "Failed" else None
        except Exception as e:
            log("alert button failed: %s: %s" % (type(e).__name__, e))
            problem = why(e)
        if problem:
            log("alert button: " + problem)
            self.alerts.note("That did not work", problem, 8)
        self.decks.refresh()

    def _poll_alerts(self):
        """Looks for things to tell of, and does what smart tiles set to act by themselves should."""
        shown = None
        while True:
            time.sleep(1)
            try:
                rules = self.config["Alerts"]
                self.alerts.check(rules)
                self.extras.announced = any(r["On"] and r["Kind"] == "countdown" for r in rules)
                if self.extras.announced:
                    for name in self.extras.just_done():
                        self.alerts.countdown_done(rules, name)
                a = self.alerts.now()       # one that has run out leaves the screen
                if shown != (a and a["key"]):
                    shown = a and a["key"]
                    self.decks.refresh()
                self._act_alone(time.monotonic())
            except Exception as e:
                log("alerts: %s: %s" % (type(e).__name__, e))

    # ---- Smart tiles set to act by themselves, on the pages of the decks connected now ----

    def _act_alone(self, now):
        pages = {i: p for d in self.decks.now() for i, p in self.pages_of(d.view)}
        seen = set()
        for i, p in pages.items():
            for s, t in enumerate(p["Tiles"]):
                self._look_at("p%ds%d" % (i, s), t, seen, now)
                for k, inner in enumerate(t["Sub"] or [] if t["Kind"] == "submenu" else []):
                    self._look_at("p%ds%dk%d" % (i, s, k), inner, seen, now)
        self.self_acting.keep(seen)
        self.waiting = [w for w in self.waiting if now < w["until"] and not self._try_alone(w)]

    def _look_at(self, tile, t, seen, now):
        if t["Kind"] != "smart" or not t["Auto"]:
            return
        key = repr((tile, t["Arg"], [(x["Kind"], x["Arg"], x["Flip"]) for x in t["Sub"]]))
        seen.add(key)
        yes, stopped = self.self_acting.look(key, bool(self.holds(t["Arg"])), now)
        if stopped:
            log("a smart tile kept changing, so it has stopped acting by itself")
            self.alerts.note(tiles.label(t), "It kept setting itself off, so it no longer acts by itself. Change it, or restart HoboDeck.", 300)
        if yes is None:
            return
        self.waiting = [w for w in self.waiting if w["of"] != tile]     # the other part no longer matters
        does = t["Sub"][0 if yes else 1]
        if not does["Kind"]:
            return
        log("smart tile by itself: %s %s, %s" % (tiles.looks_at(t), "yes" if yes else "no", does["Kind"]))
        w = {"of": tile, "tile": tile + ("at" if yes else "ae"), "does": does, "on": yes != does["Flip"], "until": now + 30}
        if not self._try_alone(w):
            self.waiting.append(w)      # such as OBS, still starting

    def _try_alone(self, w):
        """False if it should be tried again shortly."""
        t = w["does"]
        if not al.alone(t):
            return True
        if t["Kind"] == "page":
            page = int(re.match(r"p(\d+)", w["of"]).group(1))
            for d in self.decks.now():
                if page in [i for i, _ in self.pages_of(d.view)]:
                    self._go(d.view, t["Arg"])
                    d.refresh()
            return True
        if al.switches(t):
            on = self._is_on(t)
            if on is None:
                return False
            if on == w["on"]:
                return True     # it is that way already
        if not self._asks(t, w["tile"]):    # nobody is there to answer
            spawn(self._do_alone, t, w["tile"])
        return True

    def _do_alone(self, t, tile):
        try:
            self._do(t, tile)
        except Exception as e:
            log("smart tile by itself failed: %s: %s" % (type(e).__name__, e))
        self.decks.refresh()

    def _is_on(self, t):
        """Whether something with an on and an off is on now, or None while that is not known."""
        kind, arg = t["Kind"], t["Arg"]
        if kind in ("mute", "mic"):
            return self.audio.muted(kind == "mic")
        if kind == "dmic":
            return self.demo_muted if self.demo else self.discord.self_muted
        if kind == "whisper":
            return self._whispering()
        if kind == "dcall":
            return self._call_on(arg) if al.switches(t) else None
        if kind == "calllive":
            return self.call.on
        if kind == "obs":
            return bool(self.obs.describe(arg)[1]) if self.obs.state is not None else None
        return self.home.on(arg) if kind == "ha" else self.lights.on(arg) if kind == "light" else None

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
        """Keeps custom pages current: readings every second, lit buttons such as the mic, and a game's own figures as they come."""
        quick, sampled = False, -1000
        while True:
            time.sleep(0.25 if quick else 1)
            try:
                kinds, on = set(), []
                for d in self.decks.now():
                    active = self._active(d.view)
                    if active and (not active[1]["Discord"] or active[1]["Tiles"][tiles.OWN]["Kind"]):
                        on.append(d)
                        kinds |= {t["Kind"] for _, t in self._squares(d.view, *active)}
                kinds |= {r["Kind"] for r in self.config["Alerts"] if r["On"] and r["Kind"] in ("ctemp", "gtemp")}
                quick = "gamedata" in kinds and self.data.now() is not None
                if "fps" in kinds:
                    self.fps.sample()
                if time.monotonic() - sampled < 0.95:
                    for d in on:
                        d.look()
                    continue
                sampled = time.monotonic()
                if kinds & set(tiles.STATS):
                    self.stats.sample(kinds)
                if "net" in kinds:
                    self.extras.net.sample()
                for d in on:
                    d.look()
            except Exception as e:
                log("tiles: %s: %s" % (type(e).__name__, e))

    def _poll_apps(self):
        """Pages for apps and games: shows a page while one of its programs is in front, or its game is being played."""
        looked = 0
        while True:
            time.sleep(0.7)
            try:
                decks = self.decks.now()
                if not decks or not any(p["Games"].strip() for p in self.config["Pages"]):
                    self.open_apps = None
                    continue
                g = self.games.current
                names = [system.front_app(), g["exe"] if g else None, g["name"] if g else None, self.steam.now_playing(),
                         self.epic.now_playing() if any(epic.MARK in p["Games"] for p in self.config["Pages"]) else None]
                if time.monotonic() - looked > 1.3:
                    self.look_open(names)
                    looked = time.monotonic()
                if (names[0] or "").startswith("hobodeck"):
                    continue   # setting HoboDeck up should not change the page being set up
                for d in decks:
                    pages = [p for _, p in self.pages_of(d.view)]
                    app = next((n for n in names if n and any(tiles.plays(p, n) for p in pages)), None) if self.config.screen(d.view.id)["FollowApps"] else None
                    # Seen twice running, so that passing through Alt+Tab changes nothing.
                    steady, d.view.app_seen = app == d.view.app_seen, app
                    if steady:
                        self.follow(d, app)
                        self.leave_closed(d)
            except Exception as e:
                log("apps: %s: %s" % (type(e).__name__, e))

    def follow(self, deck, app):
        v = deck.view
        if app == v.app:
            return
        v.app, v.asked = app, -1
        page = next((i for i, (_, p) in enumerate(self.pages_of(v)) if app and tiles.plays(p, app)), None)
        if page is not None:
            if v.app_tab < 0:
                v.tab_before = v.tab
            v.app_tab = v.tab = page
            v.sub = None
        elif v.app_tab >= 0:
            if v.tab == v.app_tab:   # back where it was, unless the page was changed by hand meanwhile
                v.tab, v.sub = v.tab_before, None
            v.app_tab = v.tab_before = -1
        deck.refresh()
