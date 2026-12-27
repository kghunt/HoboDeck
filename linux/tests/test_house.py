"""Lights and tile packs."""
import datetime
import http.server
import json
import os
import re
import socket
import ssl
import struct
import subprocess
import tempfile
import threading
import time
import unittest
from unittest import mock

from test_hobodeck import T, WithDeck, page, until

from hobodeck import config, engine, icons, lights, packs, tiles

TOP = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))


class Web:
    """A web server on this PC. answer(method, path, body) gives something for JSON, or bytes, or (code, headers)."""

    def __init__(self, answer, cert=None):
        self.asked = asked = []

        class Handler(http.server.BaseHTTPRequestHandler):
            def do_GET(self):
                body = self.rfile.read(int(self.headers.get("Content-Length") or 0)).decode()
                asked.append((self.command, self.path, body, dict(self.headers)))
                got = answer(self.command, self.path, body)
                code, more = got if isinstance(got, tuple) else (404 if got is None else 200, {})
                b = got if isinstance(got, bytes) else b"" if isinstance(got, tuple) or got is None else json.dumps(got).encode()
                self.send_response(code)
                for k, v in {**more, "Content-Length": len(b)}.items():
                    self.send_header(k, v)
                self.end_headers()
                self.wfile.write(b)
            do_POST = do_PUT = do_DELETE = do_GET

            def log_message(self, *a):
                pass
        self.server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        if cert:
            c = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
            c.load_cert_chain(cert)
            self.server.socket = c.wrap_socket(self.server.socket, server_side=True)
        self.address = "127.0.0.1:%d" % self.server.server_address[1]
        threading.Thread(target=self.server.serve_forever, daemon=True).start()

    def close(self):
        self.server.shutdown()
        self.server.server_close()


def certificate():
    path = tempfile.mktemp(".pem")
    subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-keyout", path, "-out", path + ".c", "-subj", "/CN=bridge", "-days", "9"], check=True, capture_output=True)
    with open(path, "a") as f, open(path + ".c") as c:
        f.write(c.read())
    return path


def settled(describe):
    """What a tile shows once its answer has come."""
    until(lambda: describe().detail != "Loading")
    return describe()


def S(v):
    return "%s|%s|%s" % (v.value, v.detail, v.lit)


class Lamps(unittest.TestCase):
    def setUp(self):
        self.config = config.Config(tempfile.mkdtemp())
        self.addCleanup(self.config.flush)
        self.all = lights.Lights(self.config)
        p = mock.patch.object(lights, "search", lambda: [])
        p.start()
        self.addCleanup(p.stop)

    def web(self, answer, cert=None):
        w = Web(answer, cert)
        self.addCleanup(w.close)
        return w

    def test_what_a_tap_does(self):
        one = lambda on, bright, action: lights.after(lights.lamp("0", "", on, bright), action)
        self.assertEqual([one(True, 40, ""), one(False, 40, "50"), one(False, 40, "down"), one(False, 40, "up"), one(True, -1, "up"), one(True, 90, "up"), one(True, 10, "down"), one(True, 50, "down")],
                         [(False, -1), (True, 50), (False, -1), (True, -1), (True, -1), (True, 100), (True, 5), (True, 30)])
        self.assertEqual([lights.default_label(a) for a in ("x/0||Desk", "x/0|up|Desk", "x/0|50|Desk", "")], ["Desk", "Desk +", "Desk 50%", "Light"])
        self.assertEqual([lights._percent(*x) for x in ((None, 254), (0, 254), (127, 254), (254, 254))], [-1, 1, 50, 100])

    def test_elgato_and_wled(self):
        self.assertEqual([S(self.all.describe(a)) for a in ("", "x/0||Q")], ["|Choose a light|False", "|Not set up|False"])
        elgato = self.web(lambda m, p, b: {"/elgato/accessory-info": {"productName": "Elgato Key Light Air", "serialNumber": "BW33J1A02235", "displayName": "Desk | light"},
                                           "/elgato/lights": {"numberOfLights": 1, "lights": [{"on": 1, "brightness": 40, "temperature": 213}]}}.get(p))
        b = lights.at("http://%s/" % elgato.address)
        self.assertEqual((b["Kind"], b["Id"], b["Name"]), ("elgato", "elgato:BW33J1A02235", "Desk light"))
        self.all.keep(b)
        a = b["Id"] + "/0||Desk"
        self.assertIsNone(self.all.on(a))
        self.assertEqual(S(settled(lambda: self.all.describe(a))), "|On, 40%|True")
        self.assertTrue(self.all.on(a))
        self.assertIsNone(self.all.tap(a))
        self.assertEqual(elgato.asked[-1][:2] + (json.loads(elgato.asked[-1][2]),), ("PUT", "/elgato/lights", {"numberOfLights": 1, "lights": [{"on": 0}]}))
        self.assertEqual(S(self.all.describe(a)), "|Off|False")        # shown at once
        self.all.tap(b["Id"] + "/0|75|Desk")
        self.assertEqual((S(self.all.describe(b["Id"] + "/0|75|Desk")), self.all.describe(b["Id"] + "/0|25|Desk").lit), ("|On, 75%|True", False))
        wled = self.web(lambda m, p, b: {"/json/info": {"mac": "60019423b441", "name": "Shelf", "leds": {"count": 9}}, "/json/state": {"on": True, "bri": 128}}.get(p))
        w = lights.at(wled.address)
        self.all.keep(w)
        settled(lambda: self.all.describe(w["Id"] + "/0|up|Shelf"))
        self.all.tap(w["Id"] + "/0|up|Shelf")
        self.assertEqual(json.loads(wled.asked[-1][2]), {"on": True, "bri": 178})
        self.assertEqual((self.all.status(), len(self.all.list())), ("2 set up", 2))
        self.assertEqual([lights.at(x) for x in ("127.0.0.1:9", "a b/c")], [None, None])
        self.all.remove(b["Id"])
        self.assertEqual(self.all.status(), "Shelf")
        self.assertEqual(config.Config(os.path.dirname(self.config.path))["LightBoxes"] or self.config.flush() or config.Config(os.path.dirname(self.config.path))["LightBoxes"], [w])

    def test_hue(self):
        pressed, key = [], "abcdefghij0123456789"

        def bridge(m, p, b):
            if p == "/api/0/config":
                return {"name": "Hue Bridge", "bridgeid": "001788FFFE112233"}
            if p == "/api":
                return [{"success": {"username": key}}] if pressed else [{"error": {"type": 101}}]
            if not p.startswith("/api/" + key):
                return [{"error": {"type": 1}}]
            if m == "PUT":
                return [{"success": {}}]
            return {"/groups": {"1": {"name": "Lounge", "type": "Room", "state": {"any_on": True}, "action": {"bri": 127}}, "2": {"name": "x", "type": "Entertainment", "state": {"any_on": True}}},
                    "/lights": {"7": {"name": "Lamp", "state": {"on": False, "bri": 254}}, "8": {"name": "Bulb", "state": {"on": True}}}}[p[len("/api/" + key):]]
        web = self.web(bridge, certificate())
        b = lights.at(web.address)
        self.assertEqual((b["Kind"], b["Id"]), ("hue", "hue:001788fffe112233"))
        self.assertFalse(self.all.pair(b))
        pressed.append(1)
        self.assertTrue(self.all.pair(b))
        until(self.all.list)
        self.assertEqual([n for _, n in self.all.list()], ["All Hue lights", "Lounge", "Bulb", "Lamp"])
        self.assertEqual(S(self.all.describe(b["Id"] + "/g1||Lounge")), "|On, 50%|True")
        self.all.tap(b["Id"] + "/g1|25|Lounge")
        self.assertEqual((web.asked[-1][1], json.loads(web.asked[-1][2])), ("/api/%s/groups/1/action" % key, {"on": True, "bri": 64}))
        self.all.tap(b["Id"] + "/l7||Lamp")
        self.assertEqual((web.asked[-1][1], json.loads(web.asked[-1][2])), ("/api/%s/lights/7/state" % key, {"on": True}))
        self.config.flush()
        with open(self.config.path) as f:
            self.assertNotIn(key, f.read())
        # Another device at that address is told nothing.
        other = self.web(bridge, certificate())
        self.all.keep({**b, "Address": other.address})
        self.assertEqual(settled(lambda: self.all.describe(b["Id"] + "/g0||All")).detail, "Set it up again")
        self.assertEqual(other.asked, [])

    def test_brightness_control(self):
        state, slow = {"on": True, "bri": 128}, [0]

        def shelf(m, p, b):
            if m == "POST":
                time.sleep(slow[0])
                state.update(json.loads(b))
            return dict(state)
        web = self.web(shelf)
        self.all.keep({"Kind": "wled", "Id": "wled:1", "Name": "Shelf", "Address": web.address, "Cert": ""})
        arg = "wled:1/0|level|Shelf"
        self.assertEqual(self.all.level(arg), (False, 0, "Loading"))
        settled(lambda: self.all.describe(arg))
        self.assertEqual(self.all.level(arg), (True, 50, None))
        for action, sent, now in (("+", {"on": True, "bri": 153}, (True, 60, None)), ("=30", {"on": True, "bri": 76}, (True, 30, None)), ("m", {"on": False}, (False, 30, None)), ("-", {"on": False}, (False, 30, None)),
                                  ("+", {"on": True}, (True, 30, None)), ("=0", {"on": False}, (False, 30, None)), ("=200", {"on": True, "bri": 255}, (True, 100, None))):
            self.all.slide(arg, action)
            self.assertEqual((json.loads([a for a in web.asked if a[0] == "POST"][-1][2]), self.all.level(arg)), (sent, now), action)
        self.assertEqual((lights.default_label(arg), tiles.can_hold("light", arg), tiles.can_hold("light", "a/0||x")), ("Shelf", False, True))
        self.assertEqual(lights.after({"on": True, "bright": 50}, "level"), (False, -1))      # as what holding another tile does
        # Told in order, and a light slower than the slider is only told the newest.
        e = engine.Engine(self.config, True)
        e.lights = self.all
        slow[0] = 0.15
        before = len([a for a in web.asked if a[0] == "POST"])
        for n in range(10, 60, 2):
            e._in_turn("p0s0", self.all.slide, arg, "=%d" % n)
        e._in_turn("p0s0", self.all.slide, arg, "m")
        until(lambda: not e.turns)
        told = [json.loads(a[2]) for a in web.asked if a[0] == "POST"][before:]
        self.assertLessEqual(len(told), 4)
        self.assertEqual(told[-2:], [{"on": True, "bri": round(58 * 2.55)}, {"on": False}])

    def test_govee(self):
        lamp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        lamp.bind(("127.0.0.1", 0))
        self.addCleanup(lamp.close)
        told = []

        def run():
            while True:
                try:
                    m = json.loads(lamp.recv(999))["msg"]
                except OSError:
                    return
                told.append((m["cmd"], m["data"].get("value")))
                data = {"scan": {"ip": "127.0.0.1", "device": "1F:80:C5:32:32:36:72:4E", "sku": "H618A"}, "devStatus": {"onOff": 1, "brightness": 60}}.get(m["cmd"])
                if data:
                    lamp.sendto(json.dumps({"msg": {"cmd": m["cmd"], "data": data}}).encode(), ("127.0.0.1", lights.GOVEE_REPLY))
        threading.Thread(target=run, daemon=True).start()
        port = lamp.getsockname()[1]
        with mock.patch.object(lights, "GOVEE_SCAN", port), mock.patch.object(lights, "GOVEE_TELL", port):
            b = lights.at("127.0.0.1")
            self.assertEqual((b["Kind"], b["Name"]), ("govee", "Govee H618A 72:4E"))
            self.all.keep(b)
            self.assertEqual(S(settled(lambda: self.all.describe(b["Id"] + "/0||L"))), "|On, 60%|True")
            self.all.tap(b["Id"] + "/0|75|L")
            until(lambda: told[-2:] == [("turn", 1), ("brightness", 75)])

    def test_multicast_answers(self):
        name = lambda *p: b"".join(bytes([len(x)]) + x.encode() for x in p) + b"\0"
        service, owner, host = name("_elg", "_tcp", "local"), name("Desk", "_elg", "_tcp", "local"), name("desk", "local")
        rr = lambda n, kind, data: n + struct.pack(">HHIH", kind, 1, 120, len(data)) + data
        body = rr(service, 12, owner) + rr(owner, 33, struct.pack(">HHH", 0, 0, 9123) + host) + rr(host, 1, bytes([192, 0, 2, 5]))
        whole = struct.pack(">6H", 0, 0x8400, 0, 3, 0, 0) + body
        every = ["_hue._tcp.local", "_elg._tcp.local"]
        self.assertEqual(lights.answers(whole, "192.0.2.9", every), [("192.0.2.5:9123", "_elg._tcp.local")])
        self.assertEqual(lights.answers(whole[:len(whole) - 20], "192.0.2.9", every), [("192.0.2.9:9123", "_elg._tcp.local")])
        self.assertEqual(lights.answers(lights.question(every), "192.0.2.9", every), [])
        for n in range(len(whole)):       # nothing cut short gets in the way
            lights.answers(whole[:n], "192.0.2.9", every)
        lights.answers(struct.pack(">6H", 0, 0x8400, 0, 1, 0, 0) + b"\xc0\x0c", "192.0.2.9", every)      # goes round in circles


SITE = '{"name":"P","sites":["a.example.com"],%s"tiles":[{"id":"a","name":"A",%s}]}'
SETTINGS = '"settings":[{"id":"key","name":"Key","kind":"secret"},{"id":"box","name":"Box","kind":"address"}],'
OK = '"show":{"url":"https://a.example.com/"}'


def wrong(text):
    try:
        packs.Pack(text)
        return "fine"
    except packs.Bad as e:
        return str(e)


class Reading(unittest.TestCase):
    def test_ours(self):
        names = os.listdir(os.path.join(TOP, "packs")) if os.path.isdir(os.path.join(TOP, "packs")) else self.skipTest("only in the whole repository")
        for n in names:
            path = os.path.join(TOP, "packs", n, packs.FILE_NAME)
            if os.path.exists(path):
                with open(path, encoding="utf-8") as f:
                    p = packs.Pack(f.read())
                self.assertIn("It connects to", p.describe())
        with open(os.path.join(TOP, "docs", "tile-packs.md"), encoding="utf-8") as f:
            packs.Pack(re.search(r"```json\r?\n(.*?)```", f.read(), re.S).group(1))

    def test_what_is_refused(self):
        one = lambda tile, more="": wrong(SITE % (more, tile))
        self.assertEqual(one(OK), "fine")
        for url in ("http://a.example.com/", "https://b.example.com/", "https://a.example.com@evil.com/", "https://a.example.com:81/", "file:///etc/passwd", "{{key}}/x", "https://{{key}}/", "https://a.example.com.evil.com/"):
            self.assertNotEqual(one('"show":{"url":"%s"}' % url, SETTINGS), "fine", url)
        self.assertEqual(one(OK + ',"tap":{"url":"{{box}}/x"}', SETTINGS), "fine")
        for w in ("value", "detail", "label"):
            self.assertIn("would show the secret", one('"show":{"url":"https://a.example.com/","%s":"{{key}}"}' % w, SETTINGS))
        self.assertEqual(one('"show":{"url":"https://a.example.com/?k={{key}}","headers":{"Authorization":"Bearer {{key}}"}}', SETTINGS), "fine")
        for h in ("Host", "Cookie", "Content-Length", "Proxy-Authorization", "X Y", "A:b"):
            self.assertNotEqual(one('"show":{"url":"https://a.example.com/","headers":{"%s":"1"}}' % h), "fine", h)
        self.assertNotEqual(one('"show":{"url":"https://a.example.com/","headers":{"X":"a\\r\\nHost: b"}}'), "fine")
        self.assertIn("{{who}}", one('"show":{"url":"https://a.example.com/{{who}}"}'))
        self.assertIn('"asks"', one('"show":{"url":"https://a.example.com/{{text}}"}'))
        self.assertNotEqual(one('"show":{"url":"https://a.example.com/","method":"DELETE"}'), "fine")
        self.assertNotEqual(one('"show":{"url":"https://a.example.com/","body":"x"}'), "fine")
        self.assertIn("neither", one('"label":"x"'))
        self.assertEqual(wrong((SITE % ("", OK)).replace('["a.example.com"]', '["a.example.com","b.example.com"]')), "no tile uses the site b.example.com")
        for site in ("localhost", "nas.local", "192.168.1.1", "a", "-a.com", "a.com\n", "1.2.3.4", "x.home.arpa"):
            self.assertFalse(packs.is_public(site), site)
        for text in ("", "[]", "{", '{"name":"x"}', "[" * 5000):
            self.assertNotEqual(wrong(text), "fine")

    def test_links(self):
        raw = "https://raw.githubusercontent.com/"
        self.assertEqual(packs.locate("https://github.com/You/Pack.git"), ("you/pack", raw + "You/Pack/HEAD/hobodeck-pack.json"))
        self.assertEqual(packs.locate(" github.com/you/packs/tree/main/a/b/ "), ("you/packs/a/b", raw + "you/packs/main/a/b/hobodeck-pack.json"))
        self.assertEqual(packs.locate("https://github.com/you/packs/blob/main/a/hobodeck-pack.json"), ("you/packs/a", raw + "you/packs/main/a/hobodeck-pack.json"))
        self.assertEqual(packs.locate("/home/me/mine/hobodeck-pack.json"), ("file/mine-hobodeck-pack", "/home/me/mine/hobodeck-pack.json"))
        for s in ("", "https://evil.com/you/pack", "https://github.com.evil.com/a/b", "https://github.com/you", "https://github.com/you/..", "https://github.com/you/p/tree/main/../../x", "https://github.com/you/p?x=1", "p.json"):
            self.assertIsNone(packs.locate(s), s)
        self.assertEqual([packs.address(a) for a in ("192.168.1.20/", "https://hub.local:81", "ftp://x", "http://a@b", "http://a/b?c", "", "a:99999")], ["http://192.168.1.20", "https://hub.local:81"] + [None] * 5)

    def test_who_is_in_the_house(self):
        for ip in ("127.0.0.1", "10.1.2.3", "192.168.1.1", "169.254.1.1", "100.64.0.1", "::1", "fe80::1%eth0", "fd00::1", "::ffff:192.168.1.1", "0.0.0.0", "224.0.0.1"):
            self.assertTrue(packs.in_house(ip), ip)
        self.assertFalse(packs.in_house("1.1.1.1") or packs.in_house("2606:4700:4700::1111"))


PACK = json.dumps({"name": "Test", "about": "About it.", "sites": ["a.example.com"], "settings": [{"id": "box", "name": "Box", "kind": "address"}, {"id": "key", "name": "Key", "kind": "secret"}], "tiles": [
    {"id": "a", "name": "All", "icon": "g:E734", "asks": "a word", "show": {"url": "{{box}}/s/{{text}}?q={{text}}", "headers": {"Authorization": "Bearer {{key}}", "User-Agent": "Mine"}, "label": "[[name]]", "value": "[[n|k]]",
                                                            "detail": "[[t|0.0]] C, [[list[0].name]] {{text}}", "bar": "pc", "lit": "on"}, "tap": {"url": "{{box}}/tap", "body": {"say": "{{text}}"}, "done": "Done it"}},
    {"id": "p", "name": "Plain", "show": {"url": "{{box}}/plain", "value": "[[.]]", "lit": "on"}},
    {"id": "is", "name": "Is", "show": {"url": "{{box}}/is", "detail": "[[gone]]", "lit": {"value": "state", "is": "on"}}},
    {"id": "hot", "name": "Hot", "show": {"url": "{{box}}/hot", "lit": {"value": "t", "above": 30}}}, {"id": "cold", "name": "Cold", "show": {"url": "{{box}}/cold", "lit": {"value": "t", "below": 30}}},
    {"id": "zero", "name": "Zero", "show": {"url": "{{box}}/z", "lit": "zero"}},
    {"id": "away", "name": "Away", "show": {"url": "{{box}}/away"}, "tap": {"url": "{{box}}/no"}}, {"id": "home", "name": "Home", "show": {"url": "https://a.example.com/"}}]})


class Using(WithDeck):
    def setUp(self):
        super().setUp()
        self.p = self.engine.packs
        data = {"n": 1234567, "t": 21.45, "list": [{"name": "first"}], "pc": 250, "on": True, "name": "Resume | x"}
        self.web = Web(lambda m, p, b: data if p.startswith("/s/") else [] if p == "/tap" else {"/plain": b"Hello there\nmore", "/is": {"state": "ON"}, "/hot": {"t": 21}, "/cold": {"t": "21"}, "/z": {"zero": 0},
                                                                                             "/away": (302, {"Location": "/stolen"})}.get(p))
        self.addCleanup(self.web.close)

    def test_everything(self):
        p, look = self.p, lambda a, own=True: S(self.p.describe(a, own))
        self.assertEqual((p.status(), look(""), look("you/p#a|A|"), packs.tappable("you/p#a")), ("None", "|Choose a tile|False", "|Pack not added|False", False))
        p.add("you/p", "https://x", PACK)
        self.assertEqual((p.status(), packs.tappable("you/p#a|A|"), packs.tappable("you/p#p|A|"), packs.icon_for("you/p#a|A|")), ("1 added", True, False, "g:E734"))
        self.assertEqual(icons.resolve(T("pack", "you/p#a|A|")), "g:E734")
        a = 'you/p#a|All|a/../b c&d"\u00e9'
        self.assertEqual((look("you/p#q|A|"), look(a)), ("|Not in the pack|False", "--|Needs its settings|False"))
        p.save_settings("you/p", {"box": "http://" + self.web.address, "key": "s3cret"})
        self.config.flush()
        with open(self.config.path) as f:
            self.assertNotIn("s3cret", f.read())
        self.assertEqual(look("you/p#a|All|"), "--|Fill in its box|False")
        v = settled(lambda: p.describe(a, True))
        self.assertEqual((S(v), v.bar, v.label), ('1.2m|21.5 C, first a/../b c&d"\u00e9|True', 100, "Resume | x"))
        self.assertIsNone(p.describe(a, False).label)
        method, path, _, headers = self.web.asked[0]
        self.assertEqual((method, path, headers["Authorization"], headers["User-Agent"]), ("GET", "/s/a//b%20c%26d%22%C3%A9?q=a//b%20c%26d%22%C3%A9", "Bearer s3cret", "Mine"))
        self.assertEqual(p.tap(a), "Done it")
        method, path, body, headers = [x for x in self.web.asked if x[1] == "/tap"][0]
        self.assertEqual((method, headers["Content-Type"], json.loads(body)), ("POST", "application/json", {"say": 'a/../b c&d"\u00e9'}))
        d = lambda t: S(settled(lambda: p.describe("you/p#%s|L|" % t, True)))
        self.assertEqual([d(t) for t in ("p", "is", "hot", "cold", "zero")], ["Hello there||False", "|--|True", "||False", "||True", "||False"])
        self.assertEqual(d("away"), "|Sent elsewhere|False")
        self.assertFalse([x for x in self.web.asked if "stolen" in x[1]])
        self.assertRaises(OSError, p.tap, "you/p#away||")
        with mock.patch.object(packs.socket, "getaddrinfo", lambda *a, **k: [(2, 1, 6, "", ("192.168.1.1", 443))]):
            self.assertEqual(d("home"), "|Not allowed|False")
        told = packs.Pack(PACK).describe()
        for words in ("  a.example.com\n", "address you type: Box", "asks you for: Key.", "when you tap them: All, Away"):
            self.assertIn(words, told)
        self.assertIn("new.example.com   (NEW)", packs.Pack(PACK.replace("a.example.com", "new.example.com")).describe(packs.Pack(PACK)))
        p.add("you/p", "https://y", PACK.replace('"Test"', '"Test 2"'))
        self.assertEqual((p.all()["you/p"].name, p.settings_of("you/p")["key"], p.list()[1]), ("Test 2", "s3cret", ("you/p#p|Plain|", "Test 2: Plain")))
        self.assertRaises(packs.Bad, p.add, "bad/x", "", "{}")
        p.remove("you/p")
        self.assertEqual((p.status(), look(a), p.settings_of("you/p")), ("None", "|Pack not added|False", {}))

    def test_prusa(self):
        """The Prusa pack, with the answers that Prusa's firmware gives."""
        job, state, on = {"id": 4, "progress": 42.0, "time_remaining": 4830, "time_printing": 526}, "PRINTING", True

        def answer(method, path, body):
            if self.web.asked[-1][3].get("X-Api-Key") != "pass word":
                return (401, {})
            if path == "/api/v1/job":
                return {"id": 4, "state": state, "progress": 42.0, "time_printing": 526, "file": {"name": "BENCHY~1.BGC", "display_name": "Benchy.bgcode"}} if job else (204, {})
            return {"storage": {}, "printer": {"state": state, "temp_nozzle": 214.9, "target_nozzle": 215.0, "temp_bed": 59.5, "target_bed": 60.0, "axis_z": 0.5}, **({"job": job} if job else {})} if path == "/api/v1/status" else None
        self.web.close()
        self.web = Web(answer)
        with open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "packs", "prusa", packs.FILE_NAME), encoding="utf-8") as f:
            self.p.add("p", "x", f.read())
        self.p.save_settings("p", {"printer": "http://" + self.web.address, "password": "pass word"})
        noon = datetime.datetime(2026, 12, 27, 17, 0, 0)

        def look(t):
            v = settled(lambda: self.p.describe("p#%s|x|" % t, True))
            return v.value, v.detail, v.bar, v.lit, v.label
        with mock.patch.object(packs, "datetime", mock.Mock(now=lambda: noon)):
            self.assertEqual(look("progress"), ("42%", "Printing", 42, False, None))
            self.assertEqual(look("ends"), ("18:20", "1h 21m left", -1, False, None))
            self.assertEqual([look(t)[:2] for t in ("elapsed", "nozzle", "bed", "height", "filament")], [("9m", ""), ("215 C", "target 215 C"), ("60 C", "target 60 C"), ("0.5 mm", ""), ("--", "None coming up")])
            self.assertEqual(look("file"), ("", "Printing", -1, False, "Benchy.bgcode"))
            self.assertEqual(len([a for a in self.web.asked if a[1] == "/api/v1/status"]), 1)     # one between them
            job, state = None, "ATTENTION"
            self.p.latest, self.p.shared = {}, {}
            self.assertEqual(look("progress"), ("--", "Attention", -1, True, None))
            self.assertEqual([look(t)[:2] for t in ("ends", "elapsed", "file")], [("--", "No end time"), ("--", "Not printing"), ("", "Not printing")])
        self.p.save_settings("p", {"printer": "http://" + self.web.address, "password": "wrong"})
        self.assertEqual(look("progress")[0], "--")
        for s, words in ((20, "<1m"), (3570, "1h 0m"), (90000, "1d 1h")):
            self.assertEqual(packs.length(s), words)
        self.assertEqual([packs.ends(h * 3600, noon) for h in (1, 9, 24 * 7)], ["18:00", "Mon 02:00", "3 Jan"])

    def test_on_the_deck(self):
        self.p.add("you/p", "https://x", PACK)
        self.p.save_settings("you/p", {"box": "http://" + self.web.address, "key": "s3cret"})
        t = {**T("timer"), "Hold": T("pack", "you/p#a|All|hi")}
        lamp = {"Kind": "wled", "Id": "wled:1", "Name": "Shelf", "Address": self.web.address, "Cert": ""}
        self.config.set(LightBoxes=[lamp])
        auto = {**T("smart", "mic"), "Auto": True, "Sub": [T("light", "wled:1/0||Shelf"), T()]}
        with mock.patch.object(lights.Lights, "read", lambda s, b: [lights.lamp("0", "Shelf", False, 50)]), mock.patch.object(lights.Lights, "write") as write:
            self.begin(page("One", T("pack", "you/p#a||hi"), t, T("light", "wled:1/0||Shelf"), auto))
            until(lambda: self.tile(0).get("value") == "1.2m" and self.tile(0)["label"] == "Resume | x")
            until(lambda: self.tile(2).get("detail") == "Off")
            self.deck.touch("p0s1", "h")
            until(lambda: self.tile(1)["detail"] == "Done it" and self.tile(1)["label"] == "Resume | x")
            until(lambda: self.tile(1)["detail"] == "Tap to start")
            self.deck.touch("p0s2")
            until(lambda: write.call_count == 1 and self.tile(2)["detail"].startswith("On"))
            self.engine.lights._of("wled:1").forget()
            until(lambda: self.tile(2)["detail"] == "Off")
            t0 = self.engine
            with mock.patch("hobodeck.alerts.SETTLE", 0):
                t0.audio.source["mute"] = True
                until(lambda: write.call_count == 2, 12)
            self.assertEqual(write.call_args.args[1:], ("0", True, -1))


if __name__ == "__main__":
    unittest.main()
