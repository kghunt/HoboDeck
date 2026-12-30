"""Ready-made pages for well-known apps. They are in the pages folder of HoboDeck's repository, so new ones need no new version."""
import json
import re

from . import packs, tiles

WHERE = "https://raw.githubusercontent.com/kghunt/HoboDeck/main/pages/"      # or a folder, to try pages out


def read(text):
    """The list: [{"Name", "File", "About", "Pack"}...], without those only for Windows.

    "linux 2" is one that versions before 1.38 cannot use, and they leave it out. Pack is the link of the tile pack its tiles are from."""
    data = json.loads(text)
    pages = data.get("Pages") if isinstance(data, dict) else None
    if not isinstance(pages, list):
        raise ValueError("not a list of pages")
    ok = lambda p: isinstance(p, dict) and isinstance(p.get("Name"), str) and p["Name"].strip() and isinstance(p.get("File"), str) \
        and re.fullmatch(r"[a-z0-9-]{1,60}\.hobodeck", p["File"]) and (p.get("On") is None or "linux" in p["On"] or "linux 2" in p["On"]) \
        and (p.get("Pack") is None or isinstance(p["Pack"], str) and re.fullmatch(r"https://github\.com/kghunt/HoboDeck/tree/main/packs/[a-z0-9-]{1,60}", p["Pack"]))
    return [{"Name": p["Name"], "File": p["File"], "About": p["About"] if isinstance(p.get("About"), str) else "", "Pack": p.get("Pack")} for p in pages if ok(p)]


def listed():
    return read(packs.fetch(WHERE + "index.json"))


def get(entry):
    pages = tiles.read_page_file(json.loads(packs.fetch(WHERE + entry["File"])))
    for t in tiles.self_acting(pages):
        t["Auto"] = False       # nothing acts by itself unless you say so
    return pages


def describe(pages):
    """Everything the tiles do, a line for each."""
    lines = []

    def tell(t, before):
        if not t or not t["Kind"]:
            return
        kind = t["Kind"]
        does = t["Arg"] if kind == "keys" else "opens these" if kind == "submenu" else "from the tile pack" if kind == "pack" else tiles.NAMES[kind]
        if kind in ("open", "macro", "toggle", "webhook", "web", "monitor"):
            does += ": " + t["Arg"].replace("\n", "; ")
        lines.append(before + tiles.label(t) + ": " + does)
        tell(t["Hold"], before + "    held, ")
        tell(t["Double"], before + "    tapped twice, ")
        for s in t["Sub"] or []:
            tell(s, before + "    ")
    for p in pages:
        if len(pages) > 1:
            lines.append(p["Name"].upper())
        for t in p["Tiles"]:
            tell(t, "")
        if p.get("Live"):
            lines.append("Empty squares: filled by " + ("your Claude Code sessions" if p["Live"] == "claude" else "your scripts" if p["Live"] == "script" else "the tile pack's list"))
    return "\n".join(lines)


def before(yours, p):
    """One of your pages that already comes up with an app of this one, as only the first does."""
    return next((y for g in p["Games"].split(",") if g.strip() for y in yours if tiles.plays(y, g)), None)


def choose(window):
    """Asks which to add. Everything is fetched in the background."""
    from gi.repository import Gtk

    from . import setups, ui
    got = {}

    def show(entries, error):
        if not entries:
            window.toast("The list of ready-made pages could not be fetched")
            return
        now = [entries[0]]
        about, does = ui.label("", "dim-label"), ui.label("")
        scroll = Gtk.ScrolledWindow(min_content_height=220, min_content_width=360, child=does)
        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=10)

        def pick(name):
            now[0] = e = next(x for x in entries if x["File"] == name)
            about.set_label(e["About"])
            d.set_response_enabled("yes", name in got)
            does.set_label(describe(got[name]) if name in got else "Getting it...")
            if name in got:
                return

            def came(pages, error):
                if pages:
                    got[name] = pages
                if now[0] is e:
                    if pages:
                        pick(name)
                    else:
                        does.set_label("It could not be fetched.")
            ui.in_background(lambda: get(e), came)

        def add():
            window.put_pages(got[now[0]["File"]])
            if now[0]["Pack"]:
                setups.offer_pack(window, now[0]["Pack"])
        for w in (ui.group("", ui.choice("App", [(e["File"], e["Name"]) for e in entries], now[0]["File"], pick)), about, scroll):
            box.append(w)
        d = window.ask("Ready-made pages", "Each comes up on the deck by itself while its app is in front, and is yours to change once added.", "Add", add, extra=box, show=False)
        pick(now[0]["File"])
        d.present()
    ui.in_background(listed, show)
