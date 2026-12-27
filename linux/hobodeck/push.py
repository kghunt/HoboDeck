"""Lets other programs on this PC put an alert on the deck: hobodeck --alert "Title" "Text" [options]
or fill in a tile, see scripts.py: hobodeck --tile "Name" "Value" "Detail" [options]

That copy hands it over a socket to the one that is running, and with --wait says which button was tapped.
Only the same person's programs can reach the socket. A button never runs anything by itself."""
import json
import os
import socket
import sys
import threading
from urllib.parse import urlsplit

from . import alerts, tiles
from .util import log

USAGE = ('hobodeck --alert "Title" ["Text"] [--colour blue|orange|green|red|purple|teal] [--button "Label"]... '
         '[--button "Label=https://..."]... [--seconds 300] [--sound] [--no-flash] [--wait]')
LONGEST, BUSIEST = 16384, 16


def path():
    folder = os.environ.get("XDG_RUNTIME_DIR") or "/run/user/%d" % os.getuid()
    return os.path.join(folder, "hobodeck.sock")


def parse(args):
    """What the words after --alert ask for. A ValueError says what is wrong with them."""
    p = {"Title": "", "Text": "", "Colour": 3, "Seconds": 300, "Sound": False, "Flash": True, "Wait": False, "Buttons": []}
    words, rest = [], iter(args[args.index("--alert") + 1:])
    for a in rest:
        if not a.startswith("--"):
            words.append(a)
        elif a == "--sound":
            p["Sound"] = True
        elif a == "--no-flash":
            p["Flash"] = False
        elif a == "--wait":
            p["Wait"] = True
        elif a in ("--colour", "--color", "--button", "--seconds"):
            value = next(rest, None)
            if value is None:
                raise ValueError(a + " needs a value after it")
            if a == "--button":
                p["Buttons"].append(value)
            elif a == "--seconds":
                try:
                    p["Seconds"] = int(value)
                except ValueError:
                    raise ValueError("--seconds needs a whole number") from None
            else:
                names = [c.lower() for c in tiles.COLOURS]
                if value.lower() not in names:
                    raise ValueError("The colours are " + ", ".join(names))
                p["Colour"] = names.index(value.lower())
        else:
            raise ValueError("There is no option " + a)
    if len(words) > 2:
        raise ValueError("Put quotes round the title and round the text")
    if not words or not words[0].strip():
        raise ValueError("It needs a title")
    if len(p["Buttons"]) > alerts.MOST_BUTTONS:
        raise ValueError("There is room for %d buttons" % alerts.MOST_BUTTONS)
    p["Title"], p["Text"] = words[0], words[1] if len(words) > 1 else ""
    return p


def _button(b):
    label, _, url = b.partition("=")
    try:
        calls = label.strip() and urlsplit(url).scheme.lower() in ("http", "https") and urlsplit(url).netloc and not set(url) & set("\r\n")
    except ValueError:
        calls = False
    return {**tiles.new_tile(), "Kind": "webhook" if calls else "answer", "Label": (label if calls else b).strip(), "Arg": url if calls else ""}


def rule(p):
    """What was sent, as a rule the alerts can show. Nothing in it is trusted."""
    buttons = p.get("Buttons") if isinstance(p.get("Buttons"), list) else []
    colour = p.get("Colour")
    return {"Id": "program " + p["Title"], "Kind": "program", "Arg": "", "Label": "", "Colour": colour if type(colour) is int and 0 <= colour < 6 else 3, "On": True,
            "Sound": p.get("Sound") is True, "Flash": p.get("Flash") is not False,
            "Buttons": [_button(b) for b in buttons if isinstance(b, str) and b.strip()][:alerts.MOST_BUTTONS]}


# ---- The copy that is running ----

class Listener:
    """show(message, seconds) puts one on the deck and returns it, or raises a ValueError with the reason."""

    def __init__(self, show, where=None, set_=None):
        """set_ fills in a tile, or raises a ValueError with the reason."""
        self.show, self.set, self.where, self.socket = show, set_, where or path(), None
        self.room = threading.Semaphore(BUSIEST)

    def start(self):
        try:
            with socket.socket(socket.AF_UNIX) as s:
                s.settimeout(1)
                s.connect(self.where)
            log("alerts from programs: another copy has them")
            return
        except OSError:
            pass
        s = socket.socket(socket.AF_UNIX)
        try:
            if os.path.exists(self.where):
                os.unlink(self.where)       # left by a copy that did not close
            s.bind(self.where)
            os.chmod(self.where, 0o600)     # its folder is already this person's alone
            s.listen(BUSIEST)
        except OSError as e:
            s.close()
            log("alerts from programs: %s" % e)
            return
        self.socket = s
        threading.Thread(target=self._run, args=(s,), daemon=True, name="pushed alerts").start()

    def stop(self):
        s, self.socket = self.socket, None
        if s:
            try:
                os.unlink(self.where)
            except OSError:
                pass
            try:
                s.shutdown(socket.SHUT_RDWR)      # wakes accept
            except OSError:
                pass
            s.close()

    def _run(self, s):
        while self.socket is s:
            self.room.acquire()
            try:
                c, _ = s.accept()
            except OSError:
                self.room.release()
                if self.socket is s:
                    threading.Event().wait(0.5)
                continue
            threading.Thread(target=self._serve, args=(c,), daemon=True, name="pushed alert").start()

    def _serve(self, c):
        try:
            with c:
                c.settimeout(5)
                try:
                    p = json.loads(_read(c))
                except ValueError:
                    p = None
                if self.set and isinstance(p, dict) and "Tile" in p:
                    try:
                        self.set(p)
                    except ValueError as e:
                        return _say(c, "no\t%s" % e)
                    return _say(c, "ok")
                if not isinstance(p, dict) or not isinstance(p.get("Title"), str) or not p["Title"].strip():
                    return _say(c, "no\tIt needs a title")
                p["Text"] = p.get("Text") if isinstance(p.get("Text"), str) else ""
                seconds = p.get("Seconds") if type(p.get("Seconds")) is int else 300
                seconds = max(3, min(86400, seconds))
                try:
                    a = self.show(p, seconds)
                except ValueError as e:
                    return _say(c, "no\t%s" % e)
                _say(c, "ok")
                if p.get("Wait") is True:
                    a["ended"].wait(seconds + 5)
                    _say(c, "end\t" + a["answer"])
        except OSError as e:
            log("alert from a program: %s" % e)
        finally:
            self.room.release()


# ---- The copy a program starts ----

def run(args, where=None):
    """What to exit with: 0 shown, 1 not shown, 2 asked for wrongly."""
    try:
        p = parse(args)
    except ValueError as e:
        print("%s.\n%s" % (e, USAGE), file=sys.stderr)
        return 2
    return send(p, p["Wait"], where)


def run_tile(args, where=None):
    from . import scripts
    try:
        t = scripts.parse(args)
    except ValueError as e:
        print("%s.\n%s" % (e, scripts.USAGE), file=sys.stderr)
        return 2
    return send(t, False, where)


def send(p, wait, where):
    said = "HoboDeck is not running"
    try:
        with socket.socket(socket.AF_UNIX) as s:
            s.settimeout(5)
            s.connect(where or path())
            said = "HoboDeck did not answer"
            _say(s, json.dumps(p))
            got = _read(s)
            if got == "ok":
                if not wait:
                    return 0
                s.settimeout(None)
                got = _read(s)
                if got.startswith("end\t"):
                    if got[4:]:
                        print(got[4:])
                    return 0
                said = "HoboDeck closed"
            elif got.startswith("no\t"):
                said = got[3:]
    except OSError:
        pass
    print(said + ".", file=sys.stderr)
    return 1


def _say(s, line):
    s.sendall((line.replace("\r", " ").replace("\n", " ") + "\n").encode())


def _read(s):
    got = b""
    while b"\n" not in got and len(got) < LONGEST:
        more = s.recv(4096)
        if not more:
            break
        got += more
    return got.split(b"\n")[0].decode("utf-8", "replace")
