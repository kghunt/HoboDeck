"""Looks for a newer HoboDeck on GitHub. It only says so: the package is installed by the user, with their own software app."""
import json
import os
import re

from . import util

HERE = os.path.dirname(os.path.abspath(__file__))
LATEST = "https://api.github.com/repos/kghunt/HoboDeck/releases/latest"
PAGES = "https://github.com/kghunt/HoboDeck/releases/"
PACKAGES = (".deb", ".rpm", ".pkg.tar.zst")


def _own():
    """This copy's version: from a file when installed, or from the Windows app's source when run from the repository."""
    for path, pattern in ((os.path.join(HERE, "version"), r"([\d.]+)"),
                          (os.path.join(HERE, "../../companion/Updater.cs"), r'const string Version = "([\d.]+)"')):
        try:
            with open(path, encoding="utf-8") as f:
                found = re.search(pattern, f.read())
        except OSError:
            continue
        if found:
            return found[1]
    return ""


VERSION = _own()


def parse(tag):
    """v1.24 as (1, 24), and the same for 1.24.0. None for anything else, such as a test release."""
    if not isinstance(tag, str) or not re.fullmatch(r"[vV]?\d+(\.\d+)*", tag):
        return None
    n = [int(x) for x in tag.lstrip("vV").split(".")]
    while len(n) > 1 and n[-1] == 0:
        n.pop()
    return tuple(n)


def look():
    """(tag, page) of the latest release if it is newer than this copy and has packages for Linux, or None."""
    data = json.loads(util.http("GET", LATEST, limit=1 << 20))
    tag, page = data.get("tag_name"), data.get("html_url")
    new, own = parse(tag), parse(VERSION)
    if not new or not own or new <= own or not any(str(a.get("name")).endswith(PACKAGES) for a in data.get("assets") or []):
        return None
    return tag, page if str(page).startswith(PAGES) else PAGES + "latest"
