"""A pretend deck on a pretend serial port. It follows HoboDeck.ino closely: the same buffer sizes, icon requests and
update protocol. Run it by itself for something to look at without a deck:

    python3 tests/fakedeck.py      (prints its port; start HoboDeck with HOBODECK_PORTS=<port>)"""
import base64
import hashlib
import os
import pty
import struct
import sys
import threading
import time
import tty
import zlib


class FakeDeck:
    def __init__(self, deck_id="0000a1b2c3d4", version=22):
        self.id, self.version = deck_id, version
        self.master, slave = pty.openpty()
        tty.setraw(self.master)
        tty.setraw(slave)
        self.port, self.slave = os.ttyname(slave), slave
        self.linked, self.closed = False, False
        self.shown, self.coming = {}, {}
        self.icons, self.asked = {}, None
        self.pictures, self.coming_picture = {}, None      # whole ones, and [key, crc, bytes]
        self.spoil = 0           # how many whole pictures to throw away, as if they came damaged
        self.size = (105, 102)
        self.speaking, self.cfg, self.problems = {}, None, []
        self.pings = self.frames = 0
        self.updated = None
        self.offline, self.offline_times = None, 0
        self.wifi = []           # network, password and key
        self.damage = 0          # how many update blocks to spoil
        self.last_rx = 0
        threading.Thread(target=self._run, daemon=True).start()

    def say(self, *fields):
        os.write(self.master, ("\t".join(map(str, fields)) + "\r\n").encode())

    def touch(self, tile, action="p"):
        self.say("T", tile, action)

    def close(self):
        self.closed = True

    def _run(self):
        buf, hello = b"", 0
        os.set_blocking(self.master, False)
        while not self.closed:
            now = time.monotonic()
            if self.linked and now - self.last_rx > 5:
                self.linked = False
            if not self.linked and now - hello > 0.3:
                hello = now
                self.say("CYDDECK", self.version, self.id, 1, 1, 100, 0)
            try:
                buf += os.read(self.master, 4096)
            except BlockingIOError:
                time.sleep(0.003)
                continue
            *lines, buf = buf.split(b"\n")
            for raw in lines:
                if len(raw) > 255:
                    self.problems.append("line too long: %d" % len(raw))
                f = raw.decode("ascii").split("\t")
                if f[0] == "UPDATE":
                    self._update(int(f[1]), f[2], buf)
                    buf = b""
                    break
                self._line(f)
        os.close(self.master)
        os.close(self.slave)

    def _line(self, f):
        self.last_rx = time.monotonic()
        c = f[0]
        if not c:
            return
        if c == "PING":
            self.pings += 1
            self.say("PONG")
        elif c == "BEGIN":
            if len(f) != 8 and len(f) != 6:
                self.problems.append("BEGIN has %d fields" % len(f))
            f += [""] * (8 - len(f))
            self.coming = {"title": f[1], "message": f[2], "whisper": f[3] == "1", "tab": f[4], "mode": f[5], "back": f[6], "next": f[7],
                           "people": [], "game": None, "tiles": {}}
        elif c == "U":
            self.coming["people"].append({"id": f[1], "name": f[2], "volume": int(f[3]), "muted": f[4] == "1", "speaking": f[5] == "1"})
        elif c == "G":
            self.coming["game"] = (f[1], int(f[2]), f[3] == "1")
        elif c == "K":
            if len(f) != 13:
                self.problems.append("K has %d fields" % len(f))
            for i, most in ((2, 23), (3, 31), (4, 15), (5, 23), (10, 8)):
                if len(f[i]) > most:
                    self.problems.append("K field %d too long: %s" % (i, f[i]))
            self.coming["tiles"][int(f[1])] = {"id": f[2], "label": f[3], "value": f[4], "detail": f[5], "bar": int(f[6]), "colour": int(f[7]),
                                               "lit": f[8] == "1", "volume": int(f[9]), "icon": f[10], "hold": f[11] == "1", "twice": f[12] == "1"}
        elif c == "ALERT":
            if not 5 <= len(f) <= 8 or len(f[1]) > 11 or len(f[3]) > 63 or len(f[4]) > 95 or any(len(b) > 19 for b in f[5:]):
                self.problems.append("ALERT does not fit")
            self.coming["alert"] = {"id": "alert:" + f[1], "colour": int(f[2].rstrip("s")), "steady": f[2].endswith("s"), "title": f[3], "text": f[4], "buttons": f[5:]}
        elif c == "END":
            self.shown, self.linked = self.coming, True
            self.frames += 1
            self._ask()
        elif c == "WIFI" and f[1:] == ["SCAN"]:
            for n in (b"Home", b"Next door"):
                self.say("NET", base64.b64encode(n).decode(), -50, 1)
            self.say("NETS")
        elif c == "WIFI" and (len(f) == 5 and f[1] == "SET" or f[1:] == ["OFF"]):
            self.wifi = [base64.b64decode(x) for x in f[2:]]
            self.say("WIFI", "on" if self.wifi else "off", "192.0.2.7" if self.wifi else "", -50)
        elif c == "SPK":
            self.speaking[f[1]] = f[2] == "1"
        elif c == "CFG":
            self.cfg = tuple(map(int, f[1:]))
        elif c == "OFF":
            self.offline_coming = {"head": f[1:], "tiles": []}
        elif c == "OFFT":
            if len(f) != 10:
                self.problems.append("OFFT has %d fields" % len(f))
            self.offline_coming["tiles"].append(f[1:])
        elif c == "OFFE":
            self.offline, self.offline_times = self.offline_coming, self.offline_times + 1
        elif c == "PIC":
            p = self.coming_picture
            if not p or f[1] != p[0] or (int(f[2]), int(f[3])) != self.size:
                self.problems.append("a picture not asked for")
                return
            p[1] = int(f[4], 16)
        elif c == "P":
            p = self.coming_picture
            if not p or f[1] != p[0] or p[1] is None or int(f[2]) != len(p[2]):
                self.problems.append("picture out of order")
                return
            p[2] += base64.b64decode(f[3])
            size = 512 + self.size[0] * self.size[1]
            if len(p[2]) == size:
                if zlib.crc32(p[2]) != p[1] or self.spoil:
                    self.spoil = max(0, self.spoil - 1)
                    p[2] = b""
                    self._ask_picture()
                    return
                self.pictures[p[0]], self.coming_picture = p[2], None
                self.say("PIC", "kept")
                self._ask()
            elif len(p[2]) > size:
                self.problems.append("picture too long")
            elif len(p[2]) % 1500 == 0:
                self._ask_picture()
        elif c == "ICON":
            if len(f[3]) != 64:
                self.problems.append("icon palette")
            self.icons[f[1]] = {"mask": f[2] == "M", "palette": [int(f[3][i:i + 4], 16) for i in range(0, 64, 4)], "pixels": b""}
        elif c == "I":
            icon = self.icons[f[1]]
            if int(f[2]) != len(icon["pixels"]):
                self.problems.append("icon out of order")
            icon["pixels"] += base64.b64decode(f[3])
            if len(icon["pixels"]) == 800:
                self.asked = None
                self._ask()
        else:
            self.problems.append("not understood: " + "\t".join(f))

    def _ask(self):
        for t in self.shown["tiles"].values():
            if t["icon"].startswith("p"):
                if t["icon"] in self.pictures:
                    continue
                if not self.coming_picture:
                    self.coming_picture = [t["icon"], None, b""]
                    self._ask_picture()
                return
            if t["icon"] and len(self.icons.get(t["icon"], {}).get("pixels", b"")) < 800 and self.asked != t["icon"]:
                self.asked = t["icon"]
                self.say("ICON", t["icon"])
                return

    def _ask_picture(self):
        key, _, got = self.coming_picture
        self.say("PIC", key, *self.size, len(got))

    def _update(self, size, md5, buf):
        self.say("UPDATE", "READY")
        done = b""
        while len(done) < size:
            while len(buf) < 2056:
                try:
                    buf += os.read(self.master, 4096)
                except BlockingIOError:
                    time.sleep(0.001)
            block, buf = buf[:2056], buf[2056:]
            number, crc = struct.unpack("<I", block[:4])[0], struct.unpack("<I", block[-4:])[0]
            if self.damage or crc != zlib.crc32(block[:-4]) or number != len(done) // 2048:
                self.damage = max(0, self.damage - 1)
                os.write(self.master, b"N")
                continue
            done += block[4:-4][:size - len(done)]
            if len(done) < size:
                os.write(self.master, b"K")
        good = hashlib.md5(done).hexdigest() == md5
        self.updated = done if good else None
        self.linked = False
        os.write(self.master, b"D" if good else b"E")


if __name__ == "__main__":
    deck = FakeDeck()
    print("HOBODECK_PORTS=%s" % deck.port, flush=True)
    seen = None
    while True:
        time.sleep(1)
        if deck.shown != seen:
            seen = deck.shown
            print(seen.get("tab") or seen.get("title"), {s: "%(label)s %(value)s %(detail)s" % t for s, t in seen["tiles"].items()}, seen["people"] or "", file=sys.stdout, flush=True)
