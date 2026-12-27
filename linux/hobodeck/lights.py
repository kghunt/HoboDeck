"""Tiles for Philips Hue, Elgato Key Light, WLED and Govee lights, all spoken to directly over the home network."""
import hashlib
import http.client
import ipaddress
import json
import re
import socket
import ssl
import struct
import threading
import time
from urllib.error import HTTPError

from .audio import is_level, step
from .extras import TileView
from .util import Latest, Trouble, ascii_text, log, spawn
from .wifi import networks

ACTIONS = [("", "On / off"), ("level", "Brightness control"), ("up", "Brighter"), ("down", "Dimmer"), ("100", "Brightness 100%"), ("75", "Brightness 75%"), ("50", "Brightness 50%"),
           ("25", "Brightness 25%"), ("10", "Brightness 10%")]
MAKERS = {"hue": "Hue", "elgato": "Elgato", "wled": "WLED", "govee": "Govee"}


# ---- A tile's setting: <box>/<lamp>|<action>|<name> ----

def _part(arg, i):
    return (arg.split("|", 2) + ["", ""])[i]


def lamp_in(arg):
    return _part(arg, 0)


def action_in(arg):
    return _part(arg, 1)


def name_in(arg):
    return _part(arg, 2)


def setting(lamp, action, name):
    return "|".join((lamp, action, name))


def default_label(arg):
    name, action = name_in(arg), action_in(arg)
    return "Light" if not name else name + ("" if action in ("", "level") else " +" if action == "up" else " -" if action == "down" else " %s%%" % action)


def normalise(b):
    """A light, or Hue's bridge, with an address of its own, as the settings keep it. Hue's key is with the other secrets."""
    text = lambda k: b.get(k) if isinstance(b, dict) and isinstance(b.get(k), str) else ""
    return {k: text(k) for k in ("Kind", "Id", "Name", "Address", "Cert")} if text("Kind") in MAKERS and text("Id") else None


def lamp(lamp_id, name, on, bright=-1):
    return {"id": lamp_id, "name": name, "on": bool(on), "bright": bright}      # percent


def slid(l, action):
    """What a touch of a brightness control makes of a light: (on, brightness), with -1 to leave that alone."""
    if is_level(action):
        bright = step(0, action, 100)
        return bright > 0, bright or -1
    if action in ("+", "-"):
        return (True, max(5, step(100 if l["bright"] < 0 else l["bright"], action, 100))) if l["on"] else (action == "+", -1)
    return not l["on"], -1


def after(l, action):
    """What a tap makes of a light: (on, brightness), with -1 to leave that alone."""
    if action in ("", "level"):
        return not l["on"], -1
    if action.isdigit():
        return True, int(action)
    if not l["on"] and action == "down":
        return False, -1       # nothing to dim
    if l["bright"] < 0 or not l["on"]:
        return True, -1
    return True, min(100, l["bright"] + 20) if action == "up" else max(5, l["bright"] - 20)


class Lights:
    def __init__(self, config):
        self.config = config
        self.latest, self.gate, self.searched = {}, threading.Lock(), -1000

    @property
    def boxes(self):
        return self.config["LightBoxes"]     # replaced, never changed in place

    def status(self):
        n = len(self.boxes)
        return "Not set up" if not n else self.boxes[0]["Name"] if n == 1 else "%d set up" % n

    def _find(self, box):
        return next((b for b in self.boxes if b["Id"] == box), None)

    def list(self):
        """Everything a tile can control: (setting, name). Empty until the lights have answered."""
        return [(b["Id"] + "/" + l["id"], l["name"]) for b in self.boxes for l in self._of(b["Id"]).get()[0] or []]

    def _of(self, box):
        with self.gate:
            return self.latest.setdefault(box, Latest(lambda: self._ask(box), 3, 12, "lights"))

    def _ask(self, box):
        b = self._find(box)
        if not b:
            raise Trouble("Not set up")
        try:
            return self.read(b)
        except (OSError, http.client.HTTPException) as e:
            if not isinstance(e, HTTPError):
                self._search_again()
            raise

    def _search_again(self):
        """The router may have given it a new address."""
        with self.gate:
            if time.monotonic() - self.searched < 120:
                return
            self.searched = time.monotonic()

        def look():
            for b in search():
                if self._find(b["Id"]):
                    self.keep(b)
        spawn(look)

    def keep(self, found, key=None):
        """Saves a light, or the new address of one there already."""
        with self.config.gate:
            old = self._find(found["Id"])
            new = {**(old or found), "Address": found["Address"]}
            if key:
                new["Cert"] = found["Cert"]
                self.config.set_secret("light-" + found["Id"], key)
            self.config.set(LightBoxes=[new if b["Id"] == new["Id"] else b for b in self.boxes] + ([] if old else [new]))
        self._of(found["Id"]).forget()

    def remove(self, box):
        self.config.set(LightBoxes=[b for b in self.boxes if b["Id"] != box])
        self.config.set_secret("light-" + box, "")

    def _state(self, arg):
        """(lamp, why there is none)"""
        box = lamp_in(arg).rpartition("/")[0]
        if not lamp_in(arg):
            return None, "Choose a light"
        if not self._find(box):
            return None, "Not set up"
        all_, error = self._of(box).get()
        if all_ is None:
            return None, error or "Loading"
        return next((l for l in all_ if box + "/" + l["id"] == lamp_in(arg)), None), "Not found"

    def describe(self, arg):
        l, error = self._state(arg)
        if not l:
            return TileView(detail=error)
        action = action_in(arg)
        lit = l["on"] and (not action.isdigit() or l["bright"] < 0 or abs(l["bright"] - int(action)) <= 2)
        return TileView(detail="Off" if not l["on"] else "On" if l["bright"] < 0 else "On, %d%%" % l["bright"], lit=lit)

    def level(self, arg):
        """(on, brightness, why there is none)"""
        l, error = self._state(arg)
        return (l["on"], 100 if l["bright"] < 0 else l["bright"], None) if l else (False, 0, error)

    def slide(self, arg, action):
        """A touch of a tile that is a brightness control."""
        l = self._state(arg)[0]
        box = lamp_in(arg).rpartition("/")[0]
        if not l:
            return
        on, bright = slid(l, action)
        for again in range(2):      # shown at once, and again after, as a look from before this may have come in meanwhile
            l = self._state(arg)[0]
            if l:
                l.update(on=on, bright=bright if bright > 0 else l["bright"])
            if not again:
                try:
                    self.write(self._find(box), lamp_in(arg).rpartition("/")[2], on, bright)
                except Exception:
                    self._of(box).forget()
                    raise

    def on(self, arg):
        """Whether it is on, or None while that is not known."""
        l = self._state(arg)[0]
        return l and l["on"]

    def tap(self, arg):
        """Returns a short note to show for a moment, or None."""
        box, _, which = lamp_in(arg).rpartition("/")
        b = self._find(box)
        if not b:
            return "Not set up" if lamp_in(arg) else "Choose a light"
        l = next((l for l in self.read(b) if l["id"] == which), None)
        if not l:
            return "Not found"
        on, bright = after(l, action_in(arg))
        self.write(b, which, on, bright)
        # Shown at once: the next look is up to 3 seconds away.
        for seen in self._of(box).get()[0] or []:
            if seen["id"] == which:
                seen.update(on=on, bright=bright if bright >= 0 else seen["bright"])
        return None

    # ---- Speaking to them ----

    def read(self, b):
        if b["Kind"] == "hue":
            groups, lights = self._hue(b, "GET", "/groups"), self._hue(b, "GET", "/lights")
            rooms = [lamp("g" + i, _name(g.get("name"), "Room"), g["state"]["any_on"], _percent(g.get("action", {}).get("bri"), 254))
                     for i, g in groups.items() if g.get("type") in ("Room", "Zone")]
            each = [lamp("l" + i, _name(l.get("name"), "Light"), l["state"]["on"], _percent(l["state"].get("bri"), 254)) for i, l in lights.items()]
            by_name = lambda l: l["name"].lower()
            lit = [l["bright"] for l in each if l["on"] and l["bright"] >= 0]
            return [lamp("g0", "All Hue lights", any(l["on"] for l in each), round(sum(lit) / len(lit)) if lit else -1)] + sorted(rooms, key=by_name) + sorted(each, key=by_name)
        if b["Kind"] == "elgato":
            lights = json.loads(send("GET", "http", b["Address"], "/elgato/lights")[0]).get("lights")
            if not lights:
                raise Trouble("No light")
            return [lamp("0", b["Name"], lights[0].get("on"), _percent(lights[0].get("brightness"), 100))]
        if b["Kind"] == "wled":
            s = json.loads(send("GET", "http", b["Address"], "/json/state")[0])
            return [lamp("0", b["Name"], s.get("on"), _percent(s.get("bri"), 255))]
        s = govee_status(b["Address"])
        return [lamp("0", b["Name"], s.get("onOff"), _percent(s.get("brightness"), 100))]

    def write(self, b, which, on, bright):
        if b["Kind"] == "hue":
            if not re.fullmatch("[gl][0-9]+", which, re.ASCII):
                raise Trouble("Not found")
            self._hue(b, "PUT", ("/groups/%s/action" if which[0] == "g" else "/lights/%s/state") % which[1:],
                      {"on": on, **({"bri": max(1, round(bright * 2.54))} if bright > 0 else {})})
        elif b["Kind"] == "elgato":
            send("PUT", "http", b["Address"], "/elgato/lights", {"numberOfLights": 1, "lights": [{"on": int(on), **({"brightness": bright} if bright > 0 else {})}]})
        elif b["Kind"] == "wled":
            send("POST", "http", b["Address"], "/json/state", {"on": on, **({"bri": max(1, round(bright * 2.55))} if bright > 0 else {})})
        else:
            govee_tell(b["Address"], "turn", int(on))
            if on and bright > 0:
                govee_tell(b["Address"], "brightness", bright)

    def _hue(self, b, method, path, body=None):
        key = self.config.secret("light-" + b["Id"])
        if not key or not b["Cert"]:
            raise Trouble("Not set up")
        said = json.loads(send(method, "https", b["Address"], "/api/" + key + path, body, b["Cert"])[0])
        error = hue_error(said)
        if error:
            raise Trouble("Set it up again" if error == 1 else "Hue refused")      # 1: the key was removed in the Hue app
        return said

    def pair(self, b):
        """Asks a bridge for a key. False until its button has been pressed."""
        text, cert = send("POST", "https", b["Address"], "/api", {"devicetype": "hobodeck#pc"})
        said = json.loads(text)
        error = hue_error(said)
        if error == 101:
            return False
        key = said[0].get("success", {}).get("username", "") if isinstance(said, list) and said and isinstance(said[0], dict) else ""
        if error or not re.fullmatch("[A-Za-z0-9-]{10,80}", key):
            raise Trouble("The bridge refused")
        self.keep({**b, "Cert": cert}, key)
        return True


def _percent(n, full):
    return -1 if n is None else max(1, round(float(n) * 100 / full))


def _name(s, otherwise):
    return ascii_text((s if isinstance(s, str) else "").replace("|", " ")) or otherwise


def hue_error(said):
    return next((o["error"].get("type", 0) for o in said if isinstance(o, dict) and "error" in o), 0) if isinstance(said, list) else 0


def send(method, scheme, address, path, body=None, pinned=None):
    """(the answer, the certificate's fingerprint). A bridge signs its own certificate, so the one it had when it was set up is
    the only one trusted after that. With pinned None any will do."""
    host, _, port = address.partition(":")
    port, cert = int(port or (443 if scheme == "https" else 80)), None
    if scheme == "https":
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        context.check_hostname, context.verify_mode = False, ssl.CERT_NONE
        c = http.client.HTTPSConnection(host, port, timeout=3, context=context)
    else:
        c = http.client.HTTPConnection(host, port, timeout=3)
    try:
        c.connect()
        if scheme == "https":
            cert = hashlib.sha256(c.sock.getpeercert(True)).hexdigest()
            if pinned and cert != pinned:
                raise Trouble("Set it up again")     # before anything secret has been sent
        c.request(method, path, None if body is None else json.dumps(body).encode(), {"User-Agent": "HoboDeck", "Content-Type": "application/json", "Connection": "close"})
        r = c.getresponse()
        text = r.read(4 << 20)
        if r.status >= 400:
            raise HTTPError(address, r.status, r.reason, None, None)
        if r.status >= 300:
            raise Trouble("Sent elsewhere")
        return text.decode("utf-8", "replace"), cert
    finally:
        c.close()


# ---- Finding them ----

def box_of(kind, box_id, name, address):
    return {"Kind": kind, "Id": kind + ":" + box_id, "Name": name, "Address": address, "Cert": ""}


def probe(kind, address):
    """Makes sure of what answers at an address. None if it is nothing we know."""
    try:
        if kind == "hue":
            c = json.loads(send("GET", "https", address, "/api/0/config")[0])
            i = c["bridgeid"].lower()
            return box_of(kind, i, _name(c.get("name"), "Hue Bridge"), address) if re.fullmatch("[0-9a-f]{12,16}", i) else None
        if kind == "elgato":
            address += "" if ":" in address else ":9123"
            i = json.loads(send("GET", "http", address, "/elgato/accessory-info")[0])
            return box_of(kind, i["serialNumber"], _name(i.get("displayName"), _name(i.get("productName"), "Key Light")), address) if re.fullmatch("[A-Za-z0-9-]{4,40}", i["serialNumber"]) else None
        w = json.loads(send("GET", "http", address, "/json/info")[0])
        return box_of("wled", w["mac"].lower(), _name(w.get("name"), "WLED"), address) if re.fullmatch("[0-9a-fA-F]{12}", w["mac"]) and w.get("leds") else None
    except Exception:
        return None


def at(address):
    """An address typed in: whichever kind answers there."""
    address = re.sub("^https?://", "", address.strip()).rstrip("/")
    if not re.fullmatch(r"[A-Za-z0-9.-]+(:\d{1,5})?", address, re.ASCII):
        return None
    for kind in ("elgato", "hue", "wled"):
        b = probe(kind, address)
        if b:
            return b
    try:
        ipaddress.IPv4Address(address)
    except ValueError:
        return None
    return next((b for b in govee_scan(address) if b["Address"] == address), None)


def search():
    """Asks the whole network. Takes about 3 seconds."""
    found = {}

    def govee():
        try:
            found.update({b["Id"]: b for b in govee_scan()})
        except OSError as e:
            log("lights, govee: %s" % e)

    def check(address, service):
        kind = {"_hue": "hue", "_elg": "elgato", "_wled": "wled"}[service.split(".")[0]]
        b = probe(kind, address.split(":")[0] if kind == "hue" else address)
        if b:
            found[b["Id"]] = b
    first = spawn(govee)
    checks = [spawn(check, *x) for x in mdns(["_hue._tcp.local", "_elg._tcp.local", "_wled._tcp.local"])]
    for t in [first] + checks:
        t.join()
    return list(found.values())


# ---- Govee's own way of speaking over the home network. Each light must have LAN Control turned on in Govee's app. ----

GOVEE_SCAN, GOVEE_REPLY, GOVEE_TELL = 4001, 4002, 4003
_one = threading.Lock()      # answers all come to the same port


def _message(cmd, data):
    return json.dumps({"msg": {"cmd": cmd, "data": data}}).encode()


def govee_data(b, cmd):
    """The data of an answer to cmd, or None if it is something else."""
    try:
        m = json.loads(b)["msg"]
        return m["data"] if m["cmd"] == cmd and isinstance(m["data"], dict) else None
    except (ValueError, KeyError, TypeError):
        return None


def _govee_open():
    u = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    u.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    u.bind(("", GOVEE_REPLY))
    u.settimeout(0.3)
    return u


def govee_scan(address=None):
    """Every light, or only the one at an address."""
    found, ask = {}, _message("scan", {"account_topic": "reserve"})
    with _one, _govee_open() as u:
        if address:
            u.sendto(ask, (address, GOVEE_SCAN))
        else:
            for mine, _ in networks():
                try:
                    u.setsockopt(socket.IPPROTO_IP, socket.IP_MULTICAST_IF, socket.inet_aton(mine))
                    u.sendto(ask, ("239.255.255.250", GOVEE_SCAN))
                except OSError:
                    pass
        end = time.monotonic() + (1 if address else 2.5)
        while time.monotonic() < end:
            try:
                b, sender = u.recvfrom(4096)
            except OSError:
                continue
            d = govee_data(b, "scan") or {}
            i, sku = str(d.get("device", "")), str(d.get("sku", ""))
            if re.fullmatch("[0-9A-Fa-f:]{8,40}", i):
                # Its last figures tell two of the same kind apart.
                found[i] = box_of("govee", i, "Govee " + (sku + " " if re.fullmatch("[A-Za-z0-9]{2,10}", sku) else "") + i[-5:], sender[0])
    return list(found.values())


def govee_status(address):
    ask = _message("devStatus", {})
    with _one, _govee_open() as u:
        for i in range(6):
            if i % 3 == 0:
                u.sendto(ask, (address, GOVEE_TELL))
            try:
                b, sender = u.recvfrom(4096)
            except TimeoutError:
                continue
            d = govee_data(b, "devStatus") if sender[0] == address else None
            if d:
                return d
    raise TimeoutError("no answer")


def govee_tell(address, cmd, value):
    with _one, socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as u:
        u.sendto(_message(cmd, {"value": value}), (address, GOVEE_TELL))


# ---- Just enough multicast DNS to ask the network who offers a service ----

def question(names):
    b = struct.pack(">6H", 0, 0, len(names), 0, 0, 0)
    for n in names:
        b += b"".join(bytes([len(p)]) + p.encode() for p in n.split(".")) + struct.pack(">BHH", 0, 12, 0x8001)     # who points to it? Answer only to me
    return b


def _dns_name(b, at):
    parts, back = [], None
    for _ in range(60):
        n = b[at]
        at += 1
        if n == 0:
            return ".".join(parts).lower(), at if back is None else back
        if n & 0xC0 == 0xC0:
            back = at + 1 if back is None else back
            at = (n & 0x3F) << 8 | b[at]
            continue
        parts.append(b[at:at + n].decode("utf-8", "replace"))
        at += n
    raise ValueError("goes round in circles")


def answers(b, sender, services):
    """From one answer: (address:port, service), for each of the services in it."""
    owners, ports, hosts = {}, {}, {}
    try:
        _, flags, questions, *records = struct.unpack(">6H", b[:12])
        if not flags & 0x8000:
            return []      # someone else's question
        at = 12
        for _ in range(questions):
            at = _dns_name(b, at)[1] + 4
        for _ in range(sum(records)):
            if at >= len(b):
                break
            name, at = _dns_name(b, at)
            kind, _, _, length = struct.unpack(">HHIH", b[at:at + 10])
            data, at = at + 10, at + 10 + length
            if kind == 12 and name in services:
                owners[_dns_name(b, data)[0]] = name
            elif kind == 33:
                ports[name] = struct.unpack(">H", b[data + 4:data + 6])[0], _dns_name(b, data + 6)[0]
            elif kind == 1 and length == 4:
                hosts[name] = socket.inet_ntoa(b[data:data + 4])
    except (IndexError, ValueError, struct.error, OSError):
        pass       # cut short, or not DNS at all
    out = []
    for owner, service in owners.items():
        port, host = ports.get(owner, (9123 if service.startswith("_elg") else 80, ""))
        out.append(("%s:%d" % (hosts.get(host, sender), port), service))
    return out


def mdns(services):
    found, ask = set(), question(services)

    def look(mine):
        try:
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as u:
                u.bind((mine, 0))
                u.setsockopt(socket.IPPROTO_IP, socket.IP_MULTICAST_IF, socket.inet_aton(mine))
                begin, asked = time.monotonic(), 0
                while (now := time.monotonic() - begin) < 2.5:
                    if now >= asked:
                        u.sendto(ask, ("224.0.0.251", 5353))
                        asked += 1
                    u.settimeout(0.25)
                    try:
                        b, sender = u.recvfrom(9000)
                    except TimeoutError:
                        continue
                    found.update(answers(b, sender[0], services))
        except OSError:
            pass       # a network with nobody to ask
    for t in [spawn(look, mine) for mine, _ in networks()]:
        t.join()
    return sorted(found)
