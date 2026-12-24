"""Small things every other module uses: the log, text for the deck, and answers fetched in the background."""
import json
import os
import re
import threading
import time
import unicodedata
import urllib.error
import urllib.parse
import urllib.request

CONFIG_DIR = os.path.join(os.environ.get("XDG_CONFIG_HOME") or os.path.expanduser("~/.config"), "hobodeck")
STATE_DIR = os.path.join(os.environ.get("XDG_STATE_HOME") or os.path.expanduser("~/.local/state"), "hobodeck")

_log_gate = threading.Lock()


def log(text):
    line = time.strftime("%Y-%m-%dT%H:%M:%S  ") + str(text)
    if os.environ.get("HOBODECK_VERBOSE"):
        print(line, flush=True)
    with _log_gate:
        try:
            os.makedirs(STATE_DIR, mode=0o700, exist_ok=True)
            path = os.path.join(STATE_DIR, "hobodeck.log")
            if os.path.exists(path) and os.path.getsize(path) > 500000:
                os.remove(path)
            with open(path, "a", encoding="utf-8") as f:
                f.write(line + "\n")
        except OSError:
            pass


def ascii_text(s):
    """The deck's fonts are ASCII only: strip accents, drop emoji and the rest."""
    s = unicodedata.normalize("NFKD", s or "")
    return re.sub(" +", " ", "".join(c for c in s if " " <= c <= "~")).strip()


def field(s, most):
    return ascii_text(s)[:most]


def spawn(work, *args, name=None):
    t = threading.Thread(target=work, args=args, daemon=True, name=name)
    t.start()
    return t


class Trouble(Exception):
    """Something to tell the user, in words that fit a tile."""


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *a, **k):
        return None


def http(method, url, body=None, headers=None, limit=16 << 20):
    """Sends a request and returns the bytes of the answer. body may be bytes, or anything else to send as JSON."""
    if urllib.parse.urlsplit(url).scheme not in ("http", "https"):
        raise Trouble("Bad address")
    h = {"User-Agent": "HoboDeck"}
    if body is not None and not isinstance(body, bytes):
        body = json.dumps(body).encode()
        h["Content-Type"] = "application/json"
    if body is None and method in ("POST", "PUT"):
        body = b""
    h.update(headers or {})
    # A token must never follow a redirect to somewhere else.
    opener = urllib.request.build_opener(_NoRedirect) if headers else urllib.request.build_opener()
    with opener.open(urllib.request.Request(url, data=body, method=method, headers=h), timeout=8) as r:
        return r.read(limit)


def why(e):
    """Why something failed, short enough for a tile."""
    if isinstance(e, Trouble):
        return str(e)
    if isinstance(e, urllib.error.HTTPError):
        return "Not allowed" if e.code in (401, 403) else "Not found" if e.code == 404 else "Error %d" % e.code
    if isinstance(e, TimeoutError) or isinstance(getattr(e, "reason", None), TimeoutError):
        return "Timeout"
    if isinstance(e, (urllib.error.URLError, ConnectionError)):
        return "Offline"
    return "Failed"


class Latest:
    """The answer to a question that is asked again now and then, in the background, while it is wanted."""

    def __init__(self, ask, every, keep, name="latest"):
        self.ask, self.every, self.keep, self.name = ask, every, keep, name
        self.gate = threading.Lock()
        self.round = 0
        self.forget()

    def forget(self):
        with self.gate:
            self.round += 1
            self.value = self.error = None
            self.busy = False
            self.next = self.got = 0

    def again(self):
        with self.gate:
            self.next = 0

    def get(self):
        """(value, None), or (None, why). why is None too while the first answer is on its way."""
        with self.gate:
            now = time.monotonic()
            if not self.busy and now >= self.next:
                self.busy = True
                spawn(self._run, self.round)
            # An answer outlives a failure or two, but not for long.
            if self.value is not None and self.error and now - self.got > self.keep:
                self.value = None
            return self.value, (self.error if self.value is None else None)

    def _run(self, mine):
        value = failed = None
        try:
            value = self.ask()
        except Exception as e:
            failed = why(e)
            if failed != self.error:
                log("%s: %s%s" % (self.name, failed, " (%s: %s)" % (type(e).__name__, e) if failed == "Failed" else ""))
        with self.gate:
            if mine != self.round:
                return   # about somewhere that is no longer wanted
            self.busy = False
            self.error = failed
            self.next = time.monotonic() + (self.every if failed is None else min(self.every, 30))
            if failed is None:
                self.value = value
                self.got = time.monotonic()


def number(n, places):
    """1.50 as 1.5, and 2.0 as 2."""
    s = "%.*f" % (places, n)
    return s.rstrip("0").rstrip(".") if "." in s else s
