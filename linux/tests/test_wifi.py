"""The link over Wi-Fi, with a pretend deck that follows WifiLink.h, and what happens when the cable comes and goes."""
import base64
import hashlib
import hmac
import os
import select
import socket
import struct
import threading
import unittest
import zlib
from unittest import mock

from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes
from test_hobodeck import T, WithDeck, page, until

from hobodeck import deck, wifi


class AirDeck:
    """Only the deck's end: lines in, lines out. It answers one PC at a time."""

    def __init__(self, key, deck_id="0000feedbeef", version=22):
        self.key, self.id, self.version = key, deck_id, version
        self.lines, self.frames, self.updated, self.spoil, self.hung_up = [], [], None, False, 0
        self.tcp = socket.create_server(("127.0.0.1", 0))
        self.port = self.tcp.getsockname()[1]
        self.now = None
        threading.Thread(target=self._run, daemon=True).start()

    def close(self):
        self.tcp.close()
        try:
            self.now.shutdown(socket.SHUT_RDWR)
        except (AttributeError, OSError):
            pass       # nobody is on it

    def _derive(self, what):
        return hmac.new(self.key, b"HoboDeck 1 " + what + self.both, hashlib.sha256).digest()

    def _all(self, n):
        got = b""
        while len(got) < n:
            more = self.now.recv(n - len(got))
            if not more:
                raise OSError("gone")
            got += more
        return got

    def _run(self):
        while True:
            try:
                self.now, _ = self.tcp.accept()
            except OSError:
                return
            try:
                self._talk()
            except (OSError, AssertionError):
                self.hung_up += 1
            self.now.close()

    def _talk(self):
        mine = os.urandom(16)
        self.now.sendall(b"HDW1" + mine)
        theirs = self._all(48)
        self.both = mine + theirs[:16]
        if theirs[16:] != self._derive(b"pc proof"):
            return
        self.now.sendall(self._derive(b"deck proof"))
        self.out, self.count, coming, text = 0, 0, {}, b""
        self.say("CYDDECK", self.version, self.id, 1, 1, 100, 0)
        while True:
            text += self._frame()
            *lines, text = text.split(b"\n")
            for raw in lines:
                f = raw.decode("ascii").split("\t")
                self.lines.append(f)
                if f[0] == "PING":
                    self.say("PONG")
                elif f[0] == "BEGIN":
                    coming = {}
                elif f[0] == "K":
                    coming[int(f[1])] = f
                elif f[0] == "END":
                    self.frames.append(coming)
                elif f[0] == "UPDATE":
                    self._update(int(f[1]), text)
                    return

    def _update(self, size, text):
        self.send(b"UPDATE\tREADY\n")
        got, blocks = b"", (size + 2047) // 2048
        for i in range(blocks):
            while len(text) < 2056:
                text += self._frame()
            body, text = text[:2056], text[2056:]
            assert struct.unpack("<I", body[:4])[0] == i and struct.unpack("<I", body[-4:])[0] == zlib.crc32(body[:-4])
            got += body[4:-4]
            self.send(b"D" if i == blocks - 1 else b"K")
        self.updated = got[:size]

    def _frame(self):
        head = self._all(18)
        size = struct.unpack("<H", head[:2])[0]
        assert 16 <= size <= 2064 and size % 16 == 0
        locked, seal = self._all(size), self._all(16)
        assert seal == hmac.new(self._derive(b"pc seal"), struct.pack("<Q", self.count) + head + locked, hashlib.sha256).digest()[:16]
        self.count += 1
        d = Cipher(algorithms.AES(self._derive(b"pc text")), modes.CBC(head[2:])).decryptor()
        text = d.update(locked) + d.finalize()
        return text[:-text[-1]]

    def say(self, *fields):
        self.send(("\t".join(map(str, fields)) + "\r\n").encode())

    def send(self, text):
        iv, pad = os.urandom(16), 16 - len(text) % 16
        e = Cipher(algorithms.AES(self._derive(b"deck text")), modes.CBC(iv)).encryptor()
        locked = e.update(text + bytes([pad]) * pad) + e.finalize()
        body = struct.pack("<H", len(locked)) + iv + locked
        seal = hmac.new(self._derive(b"deck seal"), struct.pack("<Q", self.out) + body, hashlib.sha256).digest()[:16]
        self.out += 1
        self.now.sendall(body + (os.urandom(16) if self.spoil else seal))


class Link(unittest.TestCase):
    def setUp(self):
        self.key = wifi.new_key()
        self.far = AirDeck(self.key)
        self.addCleanup(self.far.close)
        p = mock.patch.object(wifi, "PORT", self.far.port)
        p.start()
        self.addCleanup(p.stop)

    def test_both_ways(self):
        with wifi.Stream("127.0.0.1", self.key, 2) as s:
            s.timeout = 2
            self.assertEqual(s.read(7), b"CYDDECK")
            s.write(b"PING\n" * 700)         # more than one frame's worth
            until(lambda: len(self.far.lines) == 700)
            s.reset_input_buffer()
            self.assertTrue(select.select([s], [], [], 2))
        until(lambda: self.far.hung_up == 1)

    def test_wrong_key(self):
        with self.assertRaises(wifi.WrongKey):
            wifi.Stream("127.0.0.1", wifi.new_key(), 2)

    def test_damaged(self):
        self.far.spoil = True
        with wifi.Stream("127.0.0.1", self.key, 2) as s:
            s.timeout = 2
            with self.assertRaisesRegex(OSError, "damaged"):
                s.read(1)

    def test_somebody_else(self):
        other = socket.create_server(("127.0.0.1", 0))
        self.addCleanup(other.close)
        threading.Thread(target=lambda: other.accept()[0].sendall(b"SSH-2.0-OpenSSH_9.6 hello"), daemon=True).start()
        with mock.patch.object(wifi, "PORT", other.getsockname()[1]), self.assertRaisesRegex(OSError, "something else"):
            wifi.Stream("127.0.0.1", self.key, 2)

    def test_firmware(self):
        image, shown = os.urandom(0x10000 + 5000), []
        s = wifi.Stream("127.0.0.1", self.key, 2)
        s.timeout = 2
        s.read(100)
        self.assertTrue(deck.update(s, image, shown.append))
        self.assertEqual((self.far.updated, shown), (image[0x10000:], [33, 66, 100]))

    def test_moved(self):
        moved = []
        with mock.patch.object(wifi, "find", lambda i: "127.0.0.1"):
            wifi.connect(self.far.id, "", self.key, moved.append).close()
        self.assertEqual(moved, ["127.0.0.1"])
        with mock.patch.object(wifi, "find", lambda i: None), self.assertRaisesRegex(OSError, "not found"):
            wifi.connect(self.far.id, "", self.key, moved.append)

    def test_finding(self):
        udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.addCleanup(udp.close)
        udp.bind(("", 0))

        def answer():
            while True:
                try:
                    b, a = udp.recvfrom(100)
                except OSError:
                    return
                if b == b"HOBODECK?":
                    udp.sendto(b"HOBODECK\tsomebody\n", a)
                    udp.sendto(b"HOBODECK\t0000feedbeef\n", a)
        threading.Thread(target=answer, daemon=True).start()
        with mock.patch.object(wifi, "PORT", udp.getsockname()[1]), mock.patch.object(wifi, "networks", lambda: [("127.0.0.1", "127.0.0.1")]):
            self.assertIsNotNone(wifi.find("0000feedbeef"))
            self.assertIsNone(wifi.find("other", 0.3))
        for mine, everybody in wifi.networks():
            socket.inet_aton(mine)
            self.assertNotEqual(mine, "127.0.0.1")

    def test_words(self):
        f = wifi.set_line("Caf\u00e9", "pass word", b"k" * 32).split("\t")
        self.assertEqual((f[:2], [base64.b64decode(x) for x in f[2:]]), (["WIFI", "SET"], ["Caf\u00e9".encode(), b"pass word", b"k" * 32]))
        self.assertLess(len(wifi.set_line("n" * 32, "p" * 63, b"k" * 32)), 255)
        self.assertEqual([bool(wifi.problem(*x)) for x in (("", ""), ("n", ""), ("n", "1234567"), ("n", "12345678"), ("n", "p" * 64), ("n" * 33, ""))], [True, False, True, False, True, True])


class WithBoth(WithDeck):
    def setUp(self):
        super().setUp()
        self.key = wifi.new_key()

    def far(self, deck_id):
        far = AirDeck(self.key, deck_id)
        self.addCleanup(far.close)
        p = mock.patch.object(wifi, "PORT", far.port)
        p.start()
        self.addCleanup(p.stop)
        return far

    def test_a_deck_with_no_cable(self):
        self.begin(page("One", T("mic")))
        far = self.far("0000feedbeef")
        self.config.set_wifi(far.id, self.key)
        self.config.moved(far.id, "127.0.0.1")
        until(lambda: far.frames and 0 in far.frames[-1])
        d = self.engine.decks.by_id(far.id)
        self.assertEqual((d.on_wifi, d.where, len(self.engine.decks.now())), (True, "Wi-Fi", 2))
        far.say("T", "p0s0", "p")
        until(lambda: self.engine.audio.muted(True))
        self.assertNotIn(base64.b64encode(self.key).decode(), open(self.config.path).read())
        self.config.set_wifi(far.id, None)
        self.assertEqual(list(self.config.paired()), [])

    def test_the_cable_comes_first(self):
        self.begin(page("One", T("mic")))
        far = self.far(self.deck.id)
        self.config.set_wifi(far.id, self.key)
        self.config.moved(far.id, "127.0.0.1")
        self.assertRaises(AssertionError, until, lambda: far.lines, 3)     # it is here already
        self.deck.say("WIFI", "on", "192.0.2.7", -50)
        until(lambda: self.config.screen(self.deck.id)["WifiAddress"] == "192.0.2.7")
        self.deck.say("NET", base64.b64encode(b"Home").decode(), -40, 1)
        self.deck.say("NETS")
        until(lambda: self.engine.decks.by_id(self.deck.id).networks == ["Home"])
        self.engine.decks.by_id(self.deck.id).send(wifi.set_line("Home", "a password", self.key))
        until(lambda: self.deck.wifi == [b"Home", b"a password", self.key])


if __name__ == "__main__":
    unittest.main()
