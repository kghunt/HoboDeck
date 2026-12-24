"""Finds HoboDecks on the USB ports and keeps each one linked, and updates the firmware of a linked one."""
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

from . import icons, pictures
from .util import log, spawn


class View:
    """What one deck is showing. Kept while it is unplugged."""

    def __init__(self, deck_id):
        self.id = deck_id        # the deck's own id, or None if its firmware is too old to say
        self.firmware = 0        # of the deck showing it now
        self.tab = 0             # 0 is the Discord page when that is shown
        self.sub = None          # the id of the tile whose submenu is open
        self.call_page = 0       # which people an open call menu shows, when they do not all fit
        self.app_seen = None     # the program last seen, which is acted on once seen twice
        self.app = None          # the program whose page is on show, and the pages to go back to
        self.tab_before = self.app_tab = -1


class Deck:
    """The link to one deck, from its first hello until it is unplugged."""

    def __init__(self, owner, port):
        self.owner, self.port = owner, port
        self.linked = self.stop = False
        self.version = 0
        self.view = None
        self.dirty = True
        self.wake = os.eventfd(0, os.EFD_NONBLOCK | os.EFD_CLOEXEC)   # so the link can sleep until there is something to do
        self.outbox = deque()

    def refresh(self):
        self.dirty = True
        self.rouse()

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
        with open_port(self.port) as port:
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
                            log("deck found on %s, firmware %d" % (self.port, self.version))
                            self.view = self.owner.hello(f)
                            self.view.firmware = self.version
                            self.linked = True
                            self.owner.connected(self)
                        self.dirty = True
                    if not self.linked:
                        continue
                    last_seen = time.monotonic()
                    if f[0] == "T" and len(f) == 3 and len(f[2]) == 1:
                        self.owner.touched(self, f[1], f[2])
                    elif f[0] == "W":
                        self.owner.touched(self, "whisper", "w")
                    elif f[0] in ("TAB", "BACK"):
                        self.owner.touched(self, "tab", "n" if f[0] == "TAB" else "b")
                    elif f[0] == "PIC" and len(f) == 5:
                        piece = pictures.answer(f)
                        if piece:
                            self._write(port, piece)
                    elif f[0] == "PIC":
                        self.dirty = True   # it was busy saving a picture, and may have missed something
                    elif f[0] == "ICON" and len(f) == 2:
                        icon = icons.by_key(f[1])
                        if icon:
                            self._write(port, icon.lines())
                if len(pending) > 4096:
                    pending = b""
                now = time.monotonic()
                if now - last_seen > 5:
                    if self.linked:
                        log("deck on %s stopped answering" % self.port)
                    return
                if self.linked:
                    if self.dirty:
                        self.dirty = False
                        self.outbox.clear()    # the full redraw includes who is speaking
                        self._write(port, self.owner.render(self))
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
    """hello, connected, touched and render are set by the engine."""

    def __init__(self):
        self.gate = threading.Lock()
        self.links = {}          # by port, deck or not
        self.paused = set()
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
            self.paused.add(port)
            d = self.links.get(port)
        try:
            if d:
                d.stop = True
                d.rouse()
                d.thread.join(10)
            return action()
        finally:
            with self.gate:
                self.paused.discard(port)

    def _run(self):
        while not self.done.is_set():
            try:
                found = candidates()
                if not found:
                    self.problem = None
                for port in found:
                    self._begin(port)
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
        except Exception as e:
            text = str(e)
            if d.linked:
                log("deck %s: %s" % (d.port, text))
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


def update_over_usb(path, image, progress):
    """Sends new firmware to a running deck, which checks it and restarts into it. False if it did not take up the offer."""
    app = image[APP_START:]
    with open_port(path) as port:
        port.timeout = 0.1
        port.write(b"\nUPDATE\t%d\t%s\n" % (len(app), hashlib.md5(app).hexdigest().encode()))
        got, end, ready = b"", time.monotonic() + 3, False
        while time.monotonic() < end and not ready:
            got += port.read(64)
            if b"UPDATE\tNO" in got:
                break
            ready = b"UPDATE\tREADY" in got
        if not ready:
            log("flash: no update over USB")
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
    log("flash over USB verified, %d bytes" % len(app))
    return True


def _reply(port):
    """K, N, D or E; N if nothing came, as the block has to be sent again either way."""
    end = time.monotonic() + 3
    while time.monotonic() < end:
        b = port.read(1)
        if b and b in b"KNDE":
            return b
    return b"N"
