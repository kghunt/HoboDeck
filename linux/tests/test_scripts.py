"""Tiles that scripts fill in, from this PC and over the network."""
import io
import json
import os
import socket
import sys
import tempfile
import time
import unittest
from contextlib import redirect_stderr
from http.client import HTTPConnection
from unittest import mock

sys.path[:0] = [os.path.dirname(os.path.dirname(os.path.abspath(__file__)))]
from hobodeck import engine, push, scripts, tiles


class FakeConfig:
    def __init__(self):
        self.d, self.key, self.path = {"ScriptsOn": False}, "k" * 32, os.path.join(tempfile.mkdtemp(), "hobodeck.json")

    def __getitem__(self, name):
        return self.d[name]

    def secret(self, name):
        return self.key if name == "scripts" else ""


def shown(v):
    return v.value, v.detail, v.bar, v.lit, v.colour


class Scripts(unittest.TestCase):
    def setUp(self):
        self.config, self.alerts, self.deck = FakeConfig(), [], True
        self.s = scripts.Scripts(self.config, show=self.show, port=0)
        self.addCleanup(self.s.stop)

    def show(self, p, seconds):
        if not self.deck:
            raise ValueError("No deck is connected")
        self.alerts.append((p, seconds))

    def test_from_this_pc(self):
        where = os.path.join(tempfile.mkdtemp(), "s")
        listener = push.Listener(self.show, where, self.s.set)

        def run(*args):
            err = io.StringIO()
            with redirect_stderr(err):
                return push.run_tile(["hobodeck", "--tile", *args], where), err.getvalue().split("\n")[0]
        self.assertEqual(run("x"), (1, "HoboDeck is not running."))
        listener.start()
        self.addCleanup(listener.stop)
        for args, words in (((), "It needs the tile's name."), (("a", "b", "c", "d"), "Put quotes round the name, the value and the detail."), (("a", "--bar", "x"), "--bar needs a number from 0 to 100."),
                            (("a", "--colour", "pink"), "The colours are blue, orange, green, red, purple, teal."), (("a", "--run"), "There is no option --run."), (("a", "--bar"), "--bar needs a value after it."),
                            (("a", "--seconds", "-1"), "--seconds needs a whole number.")):
            self.assertEqual(run(*args), (2, words))
        self.assertEqual(shown(self.s.describe("Backup")), ("--", "Nothing sent yet", -1, False, -1))
        self.assertEqual(run("Backup", "OK", "12 GB copied", "--colour", "Green"), (0, ""))
        self.assertEqual(shown(self.s.describe(" backup ")), ("OK", "12 GB copied", -1, False, 2))
        self.assertEqual(run("backup", "-5", "--bar", "64%", "--lit"), (0, ""))
        self.assertEqual(shown(self.s.describe("Backup")), ("-5", "", 64, True, -1))
        self.assertEqual(run("n" * 61), (1, "That name is too long."))
        run("BACKUP", "--clear")
        self.assertEqual(self.s.describe("Backup").value, "--")
        self.assertEqual(push.run(["hobodeck", "--alert", "Hi"], where), 0)      # alerts still work
        self.assertEqual(self.alerts[0][0]["Title"], "Hi")

    def test_kept_and_stale(self):
        self.s.set({"Tile": "Old", "Value": "1", "Seconds": 60})
        self.s.save()
        again = scripts.Scripts(self.config)
        self.assertEqual((again.heard(), again.describe("old").value), (["Old"], "1"))
        self.assertEqual(os.stat(again.file).st_mode & 0o777, 0o600)
        with mock.patch.object(scripts.time, "time", lambda at=time.time(): at + 90):
            self.assertEqual(again.describe("Old").detail, "No news lately")
        for bad in ("nonsense", "5", "[5]", '{"a": 1}'):
            with open(again.file, "w") as f:
                f.write(bad)
            self.assertEqual(scripts.Scripts(self.config).heard(), [])
        for i in range(105):
            self.s.set({"Tile": "t%d" % i})
        self.assertEqual(len(self.s.heard()), 100)
        self.s.set({"Tile": "odd", "Value": None, "Detail": "x" * 5000, "Bar": 900, "Colour": True, "Seconds": -4})
        v = self.s.describe("odd")
        self.assertEqual((len(v.detail), v.bar, v.colour), (100, 100, -1))

    def post(self, path, body, key="k" * 32, method="POST"):
        c = HTTPConnection("127.0.0.1", self.port, timeout=5)
        c.request(method, path, body if isinstance(body, str) else json.dumps(body), {"Authorization": "Bearer " + key} if key is not None else {})
        r = c.getresponse()
        got = r.status, json.loads(r.read() or b"{}")
        c.close()
        return got

    def test_from_the_network(self):
        self.s.listen()
        self.assertIsNone(self.s.server)        # off until it is turned on
        self.config.d["ScriptsOn"] = True
        self.s.listen()
        self.port = self.s.server.server_address[1]
        ok = (200, {"ok": True})
        self.assertEqual(self.post("/tile", {"Name": "Print", "value": 64.5, "detail": "caf\u00e9", "bar": "64.4", "color": "RED", "lit": "True", "seconds": ""}), ok)
        self.assertEqual(shown(self.s.describe("print")), ("64.5", "caf\u00e9", 64, True, 3))
        for key in (None, "", "x", "k" * 33, "k" * 31):
            self.assertEqual(self.post("/tile", {"name": "Print", "value": "bad"}, key), (401, {"error": "The key is missing or wrong"}))
        self.assertEqual(self.s.describe("print").value, "64.5")
        self.assertEqual(self.post("/tile/", {"name": "Print", "bar": -1, "lit": False, "x": {}}), ok)
        self.assertEqual(shown(self.s.describe("print")), ("", "", -1, False, -1))
        self.assertEqual([self.post("/run", {})[0], self.post("/tile", "", method="GET")[0], self.post("/tile", "x" * 20000)[0]], [404, 405, 413])
        for bad in ("", "[]", "5", "nonsense", {}, {"name": [1]}, {"name": "a", "bar": "x"}, {"name": "a", "colour": "pink"}, {"name": "a", "seconds": -1}, {"name": "a", "seconds": 1e99}):
            self.assertEqual(self.post("/tile", bad)[0], 400, bad)
        self.assertEqual(self.post("/alert", {"title": "Print finished", "colour": "green", "flash": "", "buttons": ["Yes"]}), ok)
        p, seconds = self.alerts[-1]
        self.assertEqual((p["Title"], p["Colour"], p["Flash"], p["Sound"], p["Buttons"], seconds), ("Print finished", 2, True, False, ["Yes"], 300))
        self.assertEqual(self.post("/alert", {})[0], 400)
        self.deck = False
        self.assertEqual(self.post("/alert", {"title": "x"}), (503, {"error": "No deck is connected"}))
        idle = [socket.create_connection(("127.0.0.1", self.port)) for _ in range(16)]
        time.sleep(0.3)
        with self.assertRaises(OSError):
            self.post("/tile", {"name": "a"})
        for s in idle:
            s.close()
        time.sleep(0.5)
        self.assertEqual(self.post("/tile", {"name": "a"}), ok)
        self.config.key = ""
        self.assertEqual(self.post("/tile", {"name": "a"}, "")[0], 401)      # no key saved is not a way in
        self.config.d["ScriptsOn"] = False
        self.s.listen()
        with self.assertRaises(OSError):
            self.post("/tile", {"name": "a"})

    def test_who_is_near(self):
        self.assertTrue(all(map(scripts.near, ("127.0.0.1", "10.1.2.3", "172.31.0.1", "192.168.1.9", "100.100.1.1"))))
        self.assertFalse(any(map(scripts.near, ("8.8.8.8", "172.32.0.1", "100.128.0.1", "192.169.0.1"))))

    def test_kind(self):
        t = {**tiles.new_tile("script"), "Arg": " Print "}
        self.assertEqual((tiles.label(t), tiles.can_hold("script", "")), ("Print", True))
        self.assertIn("script", engine.SERVICES)
        self.assertNotIn("script", tiles.HOLD_KINDS)

    def test_home_assistant(self):
        """What is copied is good YAML, and its templates make JSON that is understood."""
        text = scripts.for_home_assistant("http://192.168.1.50:47802", "KEY")
        try:
            import jinja2
            import yaml
        except ImportError:
            self.skipTest("no yaml or jinja2 here")
        c = yaml.safe_load(text)["rest_command"]
        self.assertEqual((c["hobodeck_tile"]["url"], c["hobodeck_tile"]["headers"]), ("http://192.168.1.50:47802/tile", {"authorization": "Bearer KEY"}))
        env = jinja2.Environment()
        env.filters["to_json"] = json.dumps
        self.s.take("/tile", env.from_string(c["hobodeck_tile"]["payload"]).render(name="Wash \"it\"", value="42.0", lit=True))
        self.assertEqual(shown(self.s.describe('wash "it"')), ("42.0", "", -1, True, -1))
        self.s.take("/alert", env.from_string(c["hobodeck_alert"]["payload"]).render(title="Done", flash=False))
        self.assertEqual((self.alerts[-1][0]["Flash"], self.alerts[-1][1]), (False, 300))


if __name__ == "__main__":
    unittest.main()
