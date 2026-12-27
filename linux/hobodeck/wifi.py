"""A deck on Wi-Fi: finding it on the network and the encrypted link to it. WifiLink.h, in the deck's firmware, is the other
end and explains the protocol. The deck is set up once, over USB."""
import base64
import fcntl
import hmac
import os
import select
import socket
import struct
import time

from cryptography.hazmat.primitives import padding
from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes

SINCE = 19             # the first firmware with Wi-Fi
PREFIX = "wifi:"       # stands where a port's name would, with the deck's id after it
PORT, MOST = 47800, 2048     # MOST: bytes of text in one frame, which is all the deck has room for


class WrongKey(OSError):
    """Somebody without the key, or a deck that was since set up with another PC."""

    def __init__(self):
        super().__init__("the deck did not accept this PC's key")


def derive(key, what, both):
    return hmac.digest(key, b"HoboDeck 1 " + what + both, "sha256")


class Stream:
    """Bytes in and out, with the same names as a serial port's, so firmware can be sent through it too."""

    def __init__(self, address, key, seconds):
        self.timeout, self.baudrate = 0, 0
        self.frame = self.text = b""
        self.sent = self.received = 0
        self.socket = socket.create_connection((address, PORT), seconds)
        try:
            self.socket.settimeout(3)
            self.socket.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            hello = self._exactly(20)
            if hello[:4] != b"HDW1":
                raise OSError("something else answered at %s" % address)
            mine = os.urandom(16)
            both = hello[4:] + mine
            self.socket.sendall(mine + derive(key, b"pc proof", both))
            try:
                proof = self._exactly(32)
            except OSError:
                raise WrongKey()     # it hangs up
            if not hmac.compare_digest(proof, derive(key, b"deck proof", both)):
                raise WrongKey()
            self.out_text, self.in_text = derive(key, b"pc text", both), derive(key, b"deck text", both)
            self.out_seal, self.in_seal = derive(key, b"pc seal", both), derive(key, b"deck seal", both)
            self.socket.settimeout(5)
        except BaseException:
            self.socket.close()
            raise

    def __enter__(self):
        return self

    def __exit__(self, *a):
        self.close()

    def close(self):
        self.socket.close()

    def fileno(self):
        return self.socket.fileno()

    def _exactly(self, count):
        got = b""
        while len(got) < count:
            more = self.socket.recv(count - len(got))
            if not more:
                raise OSError("the deck hung up")
            got += more
        return got

    def _next(self, seconds):
        """Adds the next frame's text, if a whole one has come within the time given."""
        end = time.monotonic() + seconds
        while True:
            size = struct.unpack("<H", self.frame[:2])[0] if len(self.frame) >= 2 else 0
            need = 18 + size + 16 if len(self.frame) >= 2 else 2
            if len(self.frame) >= 2 and (not 16 <= size <= MOST + 16 or size % 16):
                raise OSError("the deck sent something damaged")
            if len(self.frame) < need:
                if not select.select([self.socket], [], [], max(0, end - time.monotonic()))[0]:
                    return False
                more = self.socket.recv(need - len(self.frame))
                if not more:
                    raise OSError("the deck hung up")
                self.frame += more
                continue
            body, seal, self.frame = self.frame[:-16], self.frame[-16:], b""
            if not hmac.compare_digest(seal, hmac.digest(self.in_seal, struct.pack("<q", self.received) + body, "sha256")[:16]):
                raise OSError("the deck sent something damaged")
            self.received += 1
            d = Cipher(algorithms.AES(self.in_text), modes.CBC(body[2:18])).decryptor()
            u = padding.PKCS7(128).unpadder()
            try:
                self.text += u.update(d.update(body[18:]) + d.finalize()) + u.finalize()
            except ValueError:
                raise OSError("the deck sent something damaged")
            return True

    @property
    def in_waiting(self):
        while self._next(0):
            pass
        return len(self.text)

    def read(self, count):
        end = time.monotonic() + (self.timeout or 0)
        while count and not self.text and self._next(max(0, end - time.monotonic())):
            pass
        got, self.text = self.text[:count], self.text[count:]
        return got

    def write(self, data):
        for at in range(0, len(data), MOST):
            p = padding.PKCS7(128).padder()
            iv = os.urandom(16)
            e = Cipher(algorithms.AES(self.out_text), modes.CBC(iv)).encryptor()
            locked = e.update(p.update(data[at:at + MOST]) + p.finalize()) + e.finalize()
            body = struct.pack("<H", len(locked)) + iv + locked
            self.socket.sendall(body + hmac.digest(self.out_seal, struct.pack("<q", self.sent) + body, "sha256")[:16])
            self.sent += 1

    def reset_input_buffer(self):
        self.text = b""


def connect(deck_id, address, key, moved):
    """Tries where the deck was last, then asks the whole network. moved(address): it was found somewhere else."""
    if address:
        try:
            return Stream(address, key, 1.5)
        except OSError:
            pass     # another device may have that address now, so even a wrong key is no answer
    now = find(deck_id)
    if not now:
        raise OSError("not found on the network")
    s = Stream(now, key, 3)
    if now != address:
        moved(now)
    return s


def networks():
    """(this PC's address, the address of everybody) on each network it is on."""
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
        for _, name in socket.if_nameindex():
            ask = lambda code: fcntl.ioctl(s.fileno(), code, struct.pack("256s", name.encode()[:15]))
            try:
                flags = struct.unpack("H", ask(0x8913)[16:18])[0]
                if flags & 1 and not flags & 8:        # up, and not only for this PC
                    yield socket.inet_ntoa(ask(0x8915)[20:24]), socket.inet_ntoa(ask(0x8919)[20:24]) if flags & 2 else None
            except OSError:
                pass     # it has no address


def find(deck_id, seconds=1.5):
    """The address of a deck, or None. It is asked for on every network that this PC is on."""
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as udp:
        udp.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
        udp.bind(("", 0))
        for everybody in ["255.255.255.255"] + [b for _, b in networks() if b]:
            try:
                udp.sendto(b"HOBODECK?", (everybody, PORT))
            except OSError:
                pass     # a network that is not up
        end = time.monotonic() + seconds
        while (left := end - time.monotonic()) > 0:
            udp.settimeout(left)
            try:
                got, sender = udp.recvfrom(512)
            except OSError:
                continue
            f = got.decode("ascii", "replace").strip().split("\t")
            if len(f) >= 2 and f[0] == "HOBODECK" and f[1] == deck_id:
                return sender[0]
    return None


def new_key():
    return os.urandom(32)


def set_line(network, password, key):
    """The command that puts a deck on a network, for the cable only."""
    return "\t".join(["WIFI", "SET"] + [base64.b64encode(x).decode() for x in (network.encode(), password.encode(), key)])


def problem(network, password):
    """Why these cannot be right, or None."""
    n = len(password.encode())
    if not network:
        return "Choose your network, or type its name."
    if len(network.encode()) > 32:
        return "A network's name has at most 32 letters."
    return "Wi-Fi passwords have at least 8 letters." if 0 < n < 8 else "Wi-Fi passwords have at most 63 letters." if n > 63 else None


def says(state, network):
    return {"on": "On Wi-Fi. You can unplug the deck and use any USB charger.",
            "missing": "The deck cannot see %s. It can only use 2.4 GHz networks. Still trying..." % network,
            "password": "The network turned the deck away. Check the password. Still trying...",
            "failed": "The deck could not join. Still trying...", "joining": "Joining %s..." % network}.get(state, "")
