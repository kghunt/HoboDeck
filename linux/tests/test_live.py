"""Live pages: lists from tile packs with a login, Claude Code's sessions and scripts, and how they fill a page on the deck."""
import http.server
import json
import os
import sys
import tempfile
import threading
import time
import unittest
import urllib.parse
from unittest import mock

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, ".."))
from test_hobodeck import T, WithDeck, page, until

from hobodeck import config, live, packs, scripts, tiles

PASSWORD = "t&st=p%ss 1"
QB = os.path.join(HERE, "..", "..", "packs", "qbittorrent", packs.FILE_NAME)
HEAD = {"name": "P", "settings": [{"id": "at", "name": "At", "kind": "address"}, {"id": "pass", "name": "Pass", "kind": "secret", "optional": True}]}


def listed(tap=None, **show):
    o = {"id": "l", "name": "List", "show": {"url": "{{at}}/x", "key": "id", "label": "[[name]]", **show}}
    if tap:
        o["tap"] = tap
    return json.dumps({**HEAD, "lists": [o]})


class Web(http.server.BaseHTTPRequestHandler):
    """Answers as qBittorrent does, login and all."""
    def log_message(self, *a):
        pass

    def answer(self, code, text, *headers):
        self.send_response(code)
        for h in headers:
            self.send_header(*h)
        self.end_headers()
        self.wfile.write(text.encode())

    def do_GET(self):
        s = self.server
        if self.headers.get("Cookie") != s.cookie:
            return self.answer(403, "Forbidden")
        self.answer(200, json.dumps(s.torrents if "filter=downloading" in self.path else [] if "info?" in self.path else {"dl_info_speed": 1572864}))

    def do_POST(self):
        s = self.server
        body = self.rfile.read(int(self.headers["Content-Length"])).decode()
        form = dict(urllib.parse.parse_qsl(body))
        if self.path == "/api/v2/auth/login":
            s.logins += 1
            if form != {"username": "tester", "password": PASSWORD}:
                return self.answer(200, "Fails.")
            s.cookie = "SID=abc%d" % s.logins
            return self.answer(200, "Ok.", ("Set-Cookie", s.cookie + "; HttpOnly; path=/"))
        if self.headers.get("Cookie") != s.cookie:
            return self.answer(403, "Forbidden")
        s.posts.append((self.path, body))
        for t in s.torrents:
            if t.get("hash") == form.get("hashes"):
                t["state"] = "stoppedDL" if self.path.endswith("stop") else "downloading"
        self.answer(200, "")


def serve(test):
    s = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Web)
    s.cookie, s.logins, s.posts = "none yet", 0, []
    s.torrents = [{"hash": "aa", "name": "{{password}} [[hash]]", "progress": 0.999, "dlspeed": 1572864, "eta": 5400, "state": "downloading"},
                  {"hash": "b&b", "name": "Two", "progress": 0, "dlspeed": 0, "eta": 8640000, "state": "stoppedDL"},
                  {"hash": "aa", "name": "again"}, {"name": "no hash"}]
    threading.Thread(target=s.serve_forever, daemon=True).start()
    test.addCleanup(s.server_close)
    test.addCleanup(s.shutdown)
    return s


def add_qb(all_, server, user="tester", password=PASSWORD):
    with open(QB, encoding="utf-8") as f:
        all_.add("k/qb", "x", f.read())
    all_.save_settings("k/qb", {"address": "http://127.0.0.1:%d" % server.server_port, "user": user, "password": password})


def seen(items):
    return [(i.label, i.value, i.detail, i.bar, i.colour, i.lit) for i in items]


class Lists(unittest.TestCase):
    def setUp(self):
        self.config = config.Config(tempfile.mkdtemp())
        self.packs = packs.Packs(self.config)

    def settle(self, name="downloads"):
        def ready():
            items, why = self.packs.items("k/qb#%s*" % name)
            return (items, why) if items or why != "Loading" else None
        return until(ready)

    def test_mistakes(self):
        packs.Pack(listed())
        for word, text in (("full", listed(full=0)), ("colour", listed(colour="pink")), ("lit", listed(when=[{"value": "a", "show": {"lit": "a"}}])), ("value", listed(when=[{}])),
                           ("secret", listed(detail="{{pass}}")), ("secret", listed(when=[{"value": "a", "show": {"detail": "{{pass}}"}}])), ("evil.com", listed({"url": "https://evil.com/[[id]]"})),
                           ("key", listed(key=None)), ("label", listed(label=None)), ("no tiles", json.dumps({**HEAD, "lists": []}))):
            with self.assertRaises(packs.Bad, msg=word) as e:
                packs.Pack(text)
            self.assertIn(word, str(e.exception))
        with self.assertRaises(packs.Bad):
            packs.Pack(listed({"url": "[[id]]/x"}))
        self.assertIn("Live pages: List", packs.Pack(listed()).describe(None))

    def test_downloads(self):
        web = serve(self)
        self.assertEqual(self.packs.items("k/qb#downloads*"), ([], "Pack not added"))
        add_qb(self.packs, web)
        self.assertEqual(self.packs.all_lists()[0], ("k/qb#downloads*", "qBittorrent: Downloads"))
        items, _ = self.settle()
        self.assertEqual(seen(items), [("{{password}} [[hash]]", "99%", "1.5 MB/s, 1h 30m", 99, -1, False), ("Two", "0%", "Stopped", 0, 4, False)])
        self.assertEqual((items[0].tap(), items[1].tap()), ("Stopping", "Starting"))
        self.assertEqual(web.posts, [("/api/v2/torrents/stop", "hashes=aa"), ("/api/v2/torrents/start", "hashes=b%26b")])
        until(lambda: [i.detail for i in self.packs.items("k/qb#downloads*")[0]][:1] == ["Stopped"])
        self.assertEqual((self.settle("seeding"), web.logins), (([], "Nothing seeding"), 1))
        web.cookie = "gone"
        self.assertEqual((items[0].tap(), web.logins), ("Stopping", 2))
        self.config.flush()
        with open(self.config.path, encoding="utf-8") as f:
            self.assertNotIn("abc", f.read())
        until(lambda: self.packs.describe("k/qb#down|x|", "").value == "1.5 MB")

    def test_logins_that_fail(self):
        web = serve(self)
        add_qb(self.packs, web, "", "")
        self.assertEqual((self.settle(), web.logins), (([], "Needs a login"), 0))
        add_qb(self.packs, web, password="wrong")
        self.assertEqual(self.settle(), ([], "Login refused"))
        for _ in range(3):
            with self.assertRaises(Exception):
                self.packs._ask("k/qb#downloads*", False)
        self.assertEqual(web.logins, 1)

    def test_sizes(self):
        self.assertEqual([packs.bytes_as(n) for n in (0, 999, 1000, 10240, 1e6, 1.5e9, 3e13)], ["0 B", "999 B", "1.0 KB", "10 KB", "977 KB", "1.4 GB", "27 TB"])


def use(tool, o, **more):
    return json.dumps({"isSidechain": False, "message": {"role": "assistant", "content": [{"type": "text", "text": "x"}, {"type": "tool_use", "name": tool, "input": o}]}, "type": "assistant", **more},
                      separators=(",", ":")) + "\n"


def says(turn):
    return '{"promptId":"%s","type":"user","message":{"role":"user","content":"hello"}}\n' % turn


class Claude(unittest.TestCase):
    def setUp(self):
        self.home = tempfile.mkdtemp()
        self.sessions = live.Sessions(self.home, lambda pid: pid != 4, lambda: None)
        os.makedirs(os.path.join(self.home, "sessions"))
        os.makedirs(os.path.join(self.home, "projects", "-work"))
        self.file = os.path.join(self.home, "projects", "-work", "aaaaaaaa-1111.jsonl")

    def session(self, pid, i, name, status, **more):
        with open(os.path.join(self.home, "sessions", "%d.json" % pid), "w", encoding="utf-8") as f:
            json.dump({"pid": pid, "sessionId": i, "cwd": "/work/thing", "startedAt": pid, "name": name, "status": status, "statusUpdatedAt": (time.time() - 330) * 1000, **more}, f)

    def now(self):
        self.sessions.latest.forget()
        until(lambda: self.sessions.items()[1] != "Loading")
        return seen(self.sessions.items()[0])

    def add(self, *lines):
        with open(self.file, "a", encoding="utf-8") as f:
            f.write("".join(lines))

    def test_sessions(self):
        self.assertEqual((self.now(), self.sessions.items()[1]), ([], "No Claude sessions"))
        self.session(1, "aaaaaaaa-1111", "Fix the bug", "busy")
        self.session(2, "bbbbbbbb-2222", None, "waiting", waitingFor="permission prompt")
        self.session(3, "cccccccc-3333", "Idle one", "idle")
        self.session(4, "dddddddd-4444", "Dead", "busy")
        for name, text in (("5.json", '{"pid":5,'), ("x.json", "{}"), ("6.json", "[]"), ("1.abc.key", "secret")):
            with open(os.path.join(self.home, "sessions", name), "w") as f:
                f.write(text)
        self.assertEqual(self.now(), [("thing", "Needs you", "Permission prompt", -1, 1, True), ("Fix the bug", "Working", "5m", -1, 0, False), ("Idle one", "Ready", "for 5m", -1, 2, False)])

    def test_steps(self):
        self.session(1, "aaaaaaaa-1111", "A", "busy")
        step = lambda: self.now()[0][1:4]
        plan = "mcp__ccd_turn__update_plan"
        self.add(says("t1"), use(plan, {"items": [{"content": n, "status": s} for n, s in (("One", "in_progress"), ("Two", "pending"), ("Three", "pending"))]}))
        self.assertEqual(step(), ("0/3", "One", 0))
        self.add(use(plan, {"advance": True}), use(plan, {"advance": True}, isSidechain=True), use(plan, {"advance": True}, type="api-request-blob"))
        self.assertEqual(step(), ("1/3", "Two", 33))
        self.add(use(plan, {"done": [2], "start": 3}))
        self.assertEqual(step(), ("2/3", "Three", 66))
        self.add(use("mcp__ccd_turn__wrap_up", {"recap": "x"}))
        self.assertEqual(step(), ("Working", "5m", -1))
        self.add(use("TaskCreate", {"subject": "First"}), use("TaskCreate", {"subject": "Second"}), use("TaskUpdate", {"taskId": "1", "status": "completed"}),
                 use("TaskUpdate", {"taskId": "2", "status": "in_progress"}), says("t2"))
        self.assertEqual(step(), ("1/2", "Second", 50))
        self.add(use("TaskUpdate", {"taskId": "2", "status": "completed"}), says("t3"))
        self.assertEqual(step(), ("Working", "5m", -1))
        self.add(use("TodoWrite", {"todos": [{"content": "T", "status": "completed"}, {"content": "U", "status": "pending"}]}))
        self.assertEqual(step(), ("1/2", "Working", 50))

    def test_half_a_line(self):
        whole = use("mcp__ccd_turn__update_plan", {"items": [{"content": "é", "status": "completed"}]})
        self.add(whole[:40])
        t = live.Transcript(self.file)
        t.read()
        self.assertEqual(t.steps, [])
        self.add(whole[40:])
        t.read()
        t.read()
        self.assertEqual([s["name"] for s in t.steps], ["é"])


class FromScripts(unittest.TestCase):
    def test_pages(self):
        parse = lambda *a: scripts.parse(["--tile", *a])
        for wrong in (("x", "--page"), ("--page", "B")):
            with self.assertRaises(ValueError):
                parse(*wrong)
        c = config.Config(tempfile.mkdtemp())
        s = scripts.Scripts(c)
        s.set(parse("Disk", "loose"))
        self.assertEqual(s.items("Backups"), ([], "Nothing sent yet"))
        for a in (("Disk", "40%", "--page", "Backups", "--bar", "40"), ("Box", "--page", "backups", "--seconds", "60"), ("Else", "--page", "Other")):
            s.set(parse(*a))
        self.assertEqual(seen(s.items("Backups")[0]), [("Box", "", "", -1, -1, False), ("Disk", "40%", "", 40, -1, False)])
        self.assertEqual((s.heard(), s.describe("Disk").value), (["Disk"], "loose"))
        with mock.patch.object(scripts.time, "time", return_value=time.time() + 100):
            self.assertEqual([i.label for i in s.items("Backups")[0]], ["Disk"])
        s.set(parse("--page", "Backups", "--clear"))
        self.assertEqual((s.items("Backups")[0], len(s.items("Other")[0]), s.describe("Disk").value), ([], 1, "loose"))


class OnTheDeck(WithDeck):
    def squares(self):
        return {s: t["label"] for s, t in self.deck.shown["tiles"].items()}

    def test_turns(self):
        self.assertEqual([live.turn(6, 6, 3), live.turn(7, 6, 1), live.turn(7, 6, 2), live.turn(4, 1, 2), live.turn(3, 2, 2)], [(0, 6, 0, 1), (5, 5, 1, 2), (0, 5, 0, 2), (0, 1, 0, 1), (2, 1, 2, 3)])
        for n in range(1, 30):
            for squares in range(2, 7):
                turns = live.turn(n, squares, 0)[3]
                shown = [i for t in range(turns) for first, each, _, _ in [live.turn(n, squares, t)] for i in range(first, min(n, first + each))]
                self.assertEqual(shown, list(range(n)))

    def test_scripts_fill_it_round_the_users_own(self):
        self.begin(page("Jobs", T(), T("clock"), Live="script"))
        until(lambda: self.squares() == {0: "Jobs", 1: "Clock"} or self.tile(0).get("detail") == "Nothing sent yet")
        for i in range(1, 8):
            self.engine.scripts.set(scripts.parse(["--tile", "J%d" % i, "%d0%%" % i, "--page", "Jobs"]))
        clock = self.squares()[1]
        until(lambda: self.squares() == {0: "J1", 1: clock, 2: "J2", 3: "J3", 4: "J4", 5: "More"})
        self.deck.touch("livemore")
        until(lambda: self.squares() == {0: "J5", 1: clock, 2: "J6", 3: "J7", 5: "More"})
        self.deck.touch("livemore")
        until(lambda: self.squares().get(0) == "J1")

    def test_a_tap_follows_the_item(self):
        web = serve(self)
        add_qb(self.engine.packs, web)
        self.begin(page("Downloads", Live="pack:k/qb#downloads*"))
        until(lambda: self.squares().get(1) == "Two")
        tile = live.id_of("pack:k/qb#downloads*", "b&b")
        self.assertLessEqual(len(tile), 23)
        self.deck.touch(tile)
        until(lambda: self.tile(1).get("detail") == "Starting")
        self.assertEqual(web.posts, [("/api/v2/torrents/start", "hashes=b%26b")])
        self.deck.touch("live:0123456789abcdef")
        until(lambda: self.tile(1).get("detail") != "Starting")
        self.assertEqual(len(web.posts), 1)

    def test_only_pages_of_tiles(self):
        self.assertEqual(tiles.normalise_page({"Name": "D", "Discord": True, "Live": "claude"})["Live"], "")
        self.assertEqual(tiles.normalise_page({"Name": "D", "Live": "claude"})["Live"], "claude")


if __name__ == "__main__":
    unittest.main()
