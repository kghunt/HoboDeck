"""Finds HoboDecks on the USB ports and on Wi-Fi, keeps each one linked, and updates the firmware of a linked one."""
import base64
import hashlib
import os
import select
import struct
import threading
import time
import zlib
from collections import deque

import serial
import serial.tools.list_ports

from . import icons, pictures, wifi
from .audio import is_level
from .util import log, spawn


class View:
    """What one deck is showing. Kept while it is unplugged."""

    def __init__(self, deck_id):
        self.id = deck_id        # the deck's own id, or None if its firmware is too old to say
        self.firmware = 0        # of the deck showing it now
        self.tab = 0             # 0 is the Discord page when that is shown
        self.sub = None          # the id of the tile whose submenu is open
        self.call_page = 0       # which people an open call menu shows, when they do not all fit
        self.live_turn = 0       # the same for a live page's list
        self.app_seen = None     # the program last seen, which is acted on once seen twice
        self.app = None          # the program whose page is on show, and the pages to go back to
        self.tab_before = self.app_tab = -1
        self.asked = -1          # a page a Change page tile went to, which stays even if turning the page would skip it


class Deck:
    """The link to one deck, from its first hello until it is unplugged."""

    def __init__(self, owner, port):
        self.owner, self.port = owner, port      # the port may be wifi: and the deck's id
        self.wifi_state = None      # what the deck last said of its Wi-Fi: off, joining, on, missing, password, failed
        self.networks, self.seeing = None, []       # the ones it can see, strongest first, once it has looked
        self.linked = self.stop = False
        self.version = 0
        self.view = None
        self.dirty, self.looking = True, False
        self.shown, self.shown_at = None, 0     # the Discord page the deck has now, or None for any other
        self.wake = os.eventfd(0, os.EFD_NONBLOCK | os.EFD_CLOEXEC)   # so the link can sleep until there is something to do
        self.outbox = deque()
        self.offline_told, self.offline_at = None, 0     # what it has been told to do without a PC, and when

    @property
    def on_wifi(self):
        return self.port.startswith(wifi.PREFIX)

    @property
    def where(self):
        return "Wi-Fi" if self.on_wifi else self.port.replace("/dev/", "")

    def refresh(self):
        self.dirty = True
        self.rouse()

    def look(self):
        """For readings that may not have changed."""
        self.looking = True
        self.rouse()

    def due(self, page, looking, now):
        """What to write of a page. The deck redraws only what changed on a page of tiles, but all of the Discord page, which
        flashes. So when only looking, that one is left alone while it is the same, and otherwise sent every 5 seconds at most."""
        begin = page[1].split("\t")
        if "END" not in page or len(begin) < 6 or begin[5] != "D":
            self.shown = None
            return page
        end = page.index("END") + 1
        fresh = [x.rsplit("\t", 1)[0] if x.startswith("U\t") else x for x in page[:end]]     # who is speaking has been sent by itself
        if looking and self.shown is not None and (fresh == self.shown or now - self.shown_at < 5):
            return page[end:]
        self.shown, self.shown_at = fresh, now
        return page

    def rouse(self):
        try:
            os.eventfd_write(self.wake, 1)
        except OSError:
            pass   # it has just been unplugged

    def send(self, line):
        """For changes too small to need a full redraw."""
        self.outbox.append(line)
        self.rouse()

    def link(self):
        with self.owner.open(self.port) as port:
            pending = b""
            last_seen, last_ping = time.monotonic(), 0
            # Only listen until it introduces itself, so other serial boards are never written to.
            while not self.stop:
                pending += port.read(port.in_waiting or 0)
                *lines, pending = pending.split(b"\n")
                for raw in lines:
                    f = raw.decode("ascii", "replace").strip("\r\n \0").split("\t")
                    if f[0] == "CYDDECK":
                        self.version = int(f[1]) if len(f) > 1 and f[1].isdigit() else 0
                        if not self.linked:
                            log("deck found on %s, firmware %d" % (self.where, self.version))
                            self.view = self.owner.hello(f)
                            self.view.firmware = self.version
                            self.linked = True
                            if not self.on_wifi:
                                self.owner.plugged_in(self)
                            self.owner.connected(self)
                        self.dirty, self.offline_told = True, None      # it may have lost the time
                    if not self.linked:
                        continue
                    last_seen = time.monotonic()
                    if f[0] == "T" and len(f) == 3 and (len(f[2]) == 1 or is_level(f[2])):
                        self.owner.touched(self, f[1], f[2])
                    elif f[0] == "W":
                        self.owner.touched(self, "whisper", "w")
                    elif f[0] in ("TAB", "BACK"):
                        self.owner.touched(self, "tab", "n" if f[0] == "TAB" else "b")
                    elif f[0] == "PIC" and len(f) == 5:
                        piece = pictures.answer(f)
                        if piece:
                            self._write(port, piece)
                    elif f[0] == "WIFI" and len(f) >= 3:
                        self.wifi_state = f[1]
                        if f[1] == "on" and self.view.id:
                            self.owner.moved(self.view.id, f[2])
                    elif f[0] == "NET" and len(f) >= 2:
                        try:
                            name = base64.b64decode(f[1]).decode()
                            if name not in self.seeing:
                                self.seeing.append(name)
                        except ValueError:
                            pass
                    elif f[0] == "NETS":
                        self.networks, self.seeing = self.seeing, []
                    elif f[0] == "PIC":
                        self.dirty = True   # it was busy saving a picture, and may have missed something
                    elif f[0] == "ICON" and len(f) == 2:
                        icon = icons.by_key(f[1])
                        if icon:
                            self._write(port, icon.lines())
                if len(pending) > 4096:
                    pending = b""
                now = time.monotonic()
                if now - last_seen > (8 if self.on_wifi else 5):
                    if self.linked:
                        log("deck on %s stopped answering" % self.where)
                    return
                if self.linked:
                    if self.dirty or self.looking:
                        looking = not self.dirty
                        self.looking = False
                        if not looking:     # if it has only just been set, it is for the next time round
                            self.dirty = False
                            self.outbox.clear()    # the full redraw includes who is speaking
                        due = self.due(self.owner.render(self), looking, now)
                        if due:
                            self._write(port, due)
                    while self.outbox:
                        self._write(port, [self.outbox.popleft()])
                    if now - last_ping > 1:
                        last_ping = now
                        self._write(port, ["PING"])
                select.select([port.fileno(), self.wake], [], [], 0.5)
                try:
                    os.eventfd_read(self.wake)
                except BlockingIOError:
                    pass

    @staticmethod
    def _write(port, lines):
        port.write(("\n".join(lines) + "\n").encode("ascii", "replace"))


def open_port(path, **more):
    port = serial.Serial(baudrate=115200, timeout=0, write_timeout=3, exclusive=True, **more)
    port.port = path
    # Both lines low keeps the ESP32 out of reset and bootloader mode.
    port.dtr = port.rts = False
    port.open()
    return port


def candidates():
    """USB serial chips used on CYD boards: CH340 and CP210x."""
    extra = [p for p in os.environ.get("HOBODECK_PORTS", "").split(":") if p]   # for the tests' pretend deck
    return extra or sorted(p.device for p in serial.tools.list_ports.comports() if p.vid in (0x1A86, 0x10C4))


class Decks:
    """hello, connected, touched, render, paired and moved are set by the engine."""

    def __init__(self):
        self.gate = threading.Lock()
        self.links = {}          # by port, deck or not
        self.paused = set()
        self.not_before = {}     # when to try a deck on Wi-Fi again
        self.done = threading.Event()
        self.problem = None      # why a port that may be a deck could not be opened

    def start(self):
        spawn(self._run, name="decks")

    def stop(self):
        """Lets go of every port."""
        self.done.set()
        with self.gate:
            links = list(self.links.values())
        for d in links:
            d.stop = True
            d.rouse()
        for d in links:
            d.thread.join(2)

    def now(self):
        """The decks connected now, in the order of their ports."""
        with self.gate:
            return sorted((d for d in self.links.values() if d.linked), key=lambda d: (len(d.port), d.port))

    def by_id(self, deck_id):
        return next((d for d in self.now() if d.view.id == deck_id), None)

    def refresh(self):
        for d in self.now():
            d.refresh()

    def speaking(self, person, on):
        for d in self.now():
            d.send("SPK\t%s\t%d" % (person, on))

    def with_port(self, port, action):
        """Runs something that needs a serial port to itself, such as installing firmware. Other decks carry on."""
        with self.gate:
            d = self.links.get(port)
            held = {port} | ({wifi.PREFIX + d.view.id} if d and d.view and d.view.id else set())     # it must not come back over Wi-Fi meanwhile
            self.paused |= held
        try:
            if d:
                d.stop = True
                d.rouse()
                d.thread.join(10)
            return action()
        finally:
            with self.gate:
                self.paused -= held

    def open(self, port):
        if not port.startswith(wifi.PREFIX):
            return open_port(port)
        for deck, address, key in self.paired():
            if wifi.PREFIX + deck == port:
                return wifi.connect(deck, address, key, lambda now: self.moved(deck, now))
        raise OSError("this deck is not set up for Wi-Fi")

    def plugged_in(self, deck):
        """The cable comes first: the deck itself has just dropped its link over Wi-Fi."""
        with self.gate:
            d = self.links.get(wifi.PREFIX + (deck.view.id or ""))
        if d:
            d.stop = True
            d.rouse()

    def _begin_wifi(self):
        """Looks for the decks on Wi-Fi that are not here already."""
        for deck, _, _ in self.paired():
            port, now = wifi.PREFIX + deck, time.monotonic()
            if not self.by_id(deck) and now >= self.not_before.get(port, 0):
                self.not_before[port] = now + 4
                self._begin(port)

    def _run(self):
        while not self.done.is_set():
            try:
                found = candidates()
                if not found:
                    self.problem = None
                for port in found:
                    self._begin(port)
                self._begin_wifi()
            except Exception as e:
                log("decks: %s" % e)
            self.done.wait(2)

    def _begin(self, port):
        with self.gate:
            if port in self.links or port in self.paused or self.done.is_set():
                return
            d = self.links[port] = Deck(self, port)
            d.thread = threading.Thread(target=self._link, args=(d,), name="deck " + port, daemon=True)
            d.thread.start()

    def _link(self, d):
        try:
            d.link()
            self.problem = None
        except wifi.WrongKey as e:
            # It was set up with another PC since, or has been reset. Setting it up again here is the cure.
            log("deck on Wi-Fi: %s" % e)
            self.not_before[d.port] = time.monotonic() + 120
        except Exception as e:
            text = str(e)
            if d.linked:
                if not d.stop:
                    log("deck on %s: %s" % (d.where, text))
            elif d.on_wifi:
                pass       # it is off, or not at home
            elif "Permission denied" in text:
                self._tell("No permission to use %s. Unplug the deck and plug it back in. If that does not help, install HoboDeck again." % d.port)
            elif "exclusively lock" in text or "busy" in text:
                self._tell("%s is in use by another program." % d.port)
            else:
                self._tell("%s: %s" % (d.port, text))
        finally:
            with self.gate:
                self.links.pop(d.port, None)
                fd, d.wake = d.wake, -1
                os.close(fd)

    def _tell(self, problem):
        if problem != self.problem:
            log(problem)
        self.problem = problem


# ---- New firmware over USB, with no buttons to press. See receiveUpdate in the sketch. ----

UPDATE_SINCE = 13          # the first firmware that can do this
BLOCK, UPDATE_BAUD, APP_START = 2048, 460800, 0x10000


def update(link, image, progress):
    """Sends new firmware to a running deck, which checks it and restarts into it. False if it did not take up the offer."""
    app = image[APP_START:]
    with link as port:
        port.timeout = 0.1
        port.write(b"\nUPDATE\t%d\t%s\n" % (len(app), hashlib.md5(app).hexdigest().encode()))
        got, end, ready = b"", time.monotonic() + 3, False
        while time.monotonic() < end and not ready:
            got += port.read(64)
            if b"UPDATE\tNO" in got:
                break
            ready = b"UPDATE\tREADY" in got
        if not ready:
            log("flash: the deck did not take the update")
            return False
        time.sleep(0.05)
        port.baudrate = UPDATE_BAUD
        time.sleep(0.1)
        port.reset_input_buffer()
        blocks = (len(app) + BLOCK - 1) // BLOCK
        for i in range(blocks):
            body = struct.pack("<I", i) + app[i * BLOCK:(i + 1) * BLOCK].ljust(BLOCK, b"\xff")
            body += struct.pack("<I", zlib.crc32(body))
            for attempt in range(6):
                port.write(body)
                r = _reply(port)
                if r == (b"D" if i == blocks - 1 else b"K"):
                    break
                if r == b"E":
                    raise OSError("The update did not finish, so the deck still has its old firmware.")
            else:
                raise OSError("The update did not finish, so the deck still has its old firmware.")
            progress(100 * (i + 1) // blocks)
    log("flash verified, %d bytes" % len(app))
    return True


def _reply(port):
    """K, N, D or E; N if nothing came, as the block has to be sent again either way."""
    end = time.monotonic() + 3
    while time.monotonic() < end:
        b = port.read(1)
        if b and b in b"KNDE":
            return b
    return b"N"
