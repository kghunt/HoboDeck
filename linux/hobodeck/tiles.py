"""What each tile is. Pages are plain dicts with the same names as the Windows app's, so page files work on both."""
import copy
import os
import re
import shlex
import time

# kind, name in the editor, usual colour (0-5: blue, orange, green, red, purple, teal)
KINDS = [
    ("", "Empty", 1),
    ("cpu", "CPU use", 0), ("ram", "RAM use", 5), ("gpu", "GPU use", 3), ("vram", "GPU memory", 4),
    ("gtemp", "GPU temperature", 1), ("ctemp", "CPU temperature", 1), ("fan", "Fan speed", 5),
    ("ping", "Ping an address", 5), ("net", "Network speed", 5), ("clock", "Clock", 0), ("date", "Date", 0),
    ("keys", "Keyboard shortcut", 1), ("media", "Media control", 4), ("playing", "Now playing (song and artist)", 4),
    ("mute", "Mute PC sound", 3), ("mic", "Mute microphone", 3), ("audioout", "Switch audio output", 4),
    ("appvol", "App volume (browser, music...)", 4), ("gamevol", "Game volume", 1),
    ("open", "Open app, file or website", 1), ("screenshot", "Screenshot", 2), ("snip", "Snip (choose an area)", 2),
    ("timer", "Stopwatch", 2), ("countdown", "Countdown timer", 2),
    ("macro", "Macro (several steps)", 1), ("toggle", "Toggle (on / off)", 1),
    ("web", "Value from a web address or file", 5), ("webhook", "Webhook (send a web request)", 2),
    ("sound", "Sound (play a file)", 4), ("soundstop", "Stop all sounds", 3),
    ("submenu", "Submenu (opens more buttons)", 0), ("page", "Change page", 5),
    ("whisper", "Discord: whisper", 1), ("dmic", "Discord: mute my mic", 3), ("callmenu", "Submenu: Discord call volumes", 0),
    ("dcall", "Discord: stream, camera, deafen, leave", 4),
    ("obs", "OBS (stream, record, scenes...)", 3), ("obshealth", "Stream health (from OBS)", 3),
    ("calllive", "Call audio: on / off", 2), ("callmic", "Call audio: my microphone", 5), ("callsnd", "Call audio: sound tiles", 5),
    ("weather", "Weather", 1), ("calendar", "Calendar: next event", 0),
    ("ha", "Home Assistant (lights, scenes...)", 1), ("twitch", "Twitch (viewers, clips, chat...)", 4),
    ("steam", "Steam (play a game, friends...)", 0), ("epic", "Epic Games (play or close a game)", 0), ("server", "Game server (players, map, join)", 2),
    ("fps", "FPS (game frame rate)", 3), ("gamedata", "Game data (speed, health, ammo...)", 1), ("light", "Light (Hue, Elgato, WLED, Govee)", 1), ("pack", "Tile pack (made by others)", 4),
    ("script", "Filled in by a script", 2), ("monitor", "Second screen (apps, pictures...)", 5),
    ("smart", "Smart tile (if..., then...)", 1),
]
KINDS = KINDS[:1] + sorted(KINDS[1:], key=lambda k: k[1].lower())   # as the editor lists them, after Empty
NAMES = {k: n for k, n, c in KINDS}
COLOUR = {k: c for k, n, c in KINDS}
COLOURS = ["Blue", "Orange", "Green", "Red", "Purple", "Teal"]
# What holding a tile can do: things that happen at once, with nothing to show.
HOLD_KINDS = ["", "page", "media", "playing", "mute", "mic", "dmic", "whisper", "keys", "open", "screenshot", "snip", "macro",
              "sound", "soundstop", "audioout", "obs", "calllive", "ha", "twitch", "steam", "epic", "server", "webhook", "light", "pack", "monitor", "dcall"]
HOLD_KINDS = [""] + [k for k in NAMES if k and k in HOLD_KINDS]   # in the same order
VOLUMES = ("appvol", "gamevol", "callmic", "callsnd")
STATS = ("cpu", "ram", "gpu", "vram", "gtemp", "ctemp")
MENUS = ("submenu", "callmenu")
MEDIA = [("PlayPause", "Play / pause"), ("Next", "Next track"), ("Previous", "Previous track"), ("Stop", "Stop"),
         ("VolumeUp", "Volume up"), ("VolumeDown", "Volume down")]
# stream shows the game being played, or without one asks in Discord what to show; game never asks.
DCALL = [("stream", "Start / stop streaming (the game, or choose)", "Stream"), ("game", "Only stream the game being played", "Stream game"),
         ("camera", "Camera on / off", "Camera"), ("deafen", "Deafen (hear nobody)", "Deafen"), ("leave", "Leave the call", "Leave call")]
OBS = [("stream", "Start / stop streaming", "Stream"), ("record", "Start / stop recording", "Record"), ("pause", "Pause recording", "Pause rec"),
       ("replay", "Save replay", "Save replay"), ("buffer", "Replay buffer on / off", "Replay"), ("cam", "Virtual camera on / off", "Camera")]
OBS_HEALTH = [("", "How the stream is doing", "Stream"), ("dropped", "Frames lost on the way", "Lost frames"), ("bitrate", "Upload speed", "Upload"),
              ("fps", "OBS frame rate", "OBS fps"), ("disk", "Disk space left to record", "Disk")]
TWITCH = [("viewers", "Viewers, and time live", "Viewers"), ("followers", "Followers", "Followers"), ("clip", "Make a clip", "Clip"),
          ("marker", "Add a stream marker", "Marker"), ("say|", "Say something in my chat", "Say in chat")]
STEAM = [("game", "Play a game", "Steam game"), ("recent|1", "Last game played", "Last game"), ("recent|2", "The one before that", "Recent game"),
         ("recent|3", "Third last game played", "Recent game"), ("recent|4", "Fourth last game played", "Recent game"),
         ("close", "Close a game", "Close game"), ("players", "People playing a game", "Players"), ("updates", "Updates", "Steam updates"),
         ("open|friends", "Open friends", "Friends"), ("open|library", "Open the library", "Library"), ("open|downloads", "Open downloads", "Downloads"),
         ("open|bigpicture", "Open Big Picture", "Big Picture"), ("status|online", "Show me as online", "Online"),
         ("status|away", "Show me as away", "Away"), ("status|invisible", "Show me as invisible", "Invisible")]
EPIC = [("game", "Play a game", "Epic game"), ("recent|1", "Last game played", "Last game"), ("recent|2", "The one before that", "Recent game"),
        ("recent|3", "Third last game played", "Recent game"), ("close", "Close a game", "Close game"), ("open|library", "Open the library", "Epic library"),
        ("open|store", "Open the store", "Epic store")]
# What a smart tile can look at. The setting is one of these, with a detail after the |: app|obs, time|18:00-23:00, scene|Live.
IFS = [("app|", "An app is open"), ("front|", "An app is in front"), ("game|", "A game is being played"), ("playing|", "Music or a video is playing"),
       ("mic|", "The microphone is muted"), ("mute|", "The PC's sound is muted"), ("time|18:00-23:00", "It is between two times"),
       ("call|", "I am in a Discord call"), ("dmic|", "I am muted in Discord"), ("obs|open", "OBS is open"), ("obs|stream", "OBS is streaming"),
       ("obs|record", "OBS is recording"), ("obs|buffer", "OBS's replay buffer is on"), ("obs|cam", "OBS's virtual camera is on")]
SHAPES = [("line", "Line of 3 (2 buttons)"), ("2x2", "2 x 2 block (3 buttons)"), ("page", "Whole page (5 buttons)")]


def is_level(kind, arg):
    """Is it a light's brightness control, which works like a volume tile?"""
    return kind == "light" and (arg.split("|") + [""])[1] == "level"


def can_hold(kind, arg=""):
    return kind != "" and kind not in VOLUMES and not is_level(kind, arg)   # volume tiles already mute when held


def new_tile(kind="", arg="", label=""):
    """Auto: a smart tile that also acts by itself, whenever its If changes. Flip is for its two parts when it does: Then turns
    things off rather than on, and Otherwise on."""
    return {"Kind": kind, "Label": label, "Arg": arg or {"smart": "app|", "gamedata": "speed", "epic": "game", "dcall": "stream"}.get(kind, ""), "Colour": COLOUR.get(kind, 0), "Icon": "auto" if kind else "", "Hold": None, "Double": None, "Sub": None,
            "Auto": False, "Flip": False}


def normalise_tile(t, inside=False):
    """A tile safe to use, whatever was in the file."""
    t = t if isinstance(t, dict) else {}
    text = lambda k: t.get(k) if isinstance(t.get(k), str) else ""
    n = {"Kind": text("Kind") if text("Kind") in NAMES else "", "Label": text("Label"), "Arg": text("Arg").replace("\r", ""),
         "Colour": t.get("Colour") if t.get("Colour") in range(6) else 0, "Icon": text("Icon") if len(text("Icon")) <= 20000 else "",
         "Hold": None, "Double": None, "Sub": None, "Auto": t.get("Auto") is True and text("Kind") == "smart", "Flip": t.get("Flip") is True}
    if inside and n["Kind"] in MENUS:
        return new_tile()
    for k in ("Hold", "Double"):
        if isinstance(t.get(k), dict) and can_hold(n["Kind"], n["Arg"]):
            second = normalise_tile({**t[k], "Hold": None, "Double": None}, True)
            n[k] = second if second["Kind"] and second["Kind"] in HOLD_KINDS else None
    if n["Kind"] == "submenu":
        sub = t.get("Sub") if isinstance(t.get("Sub"), list) else []
        n["Sub"] = [normalise_tile(x, True) for x in (sub + [None] * 5)[:5]]
    if n["Kind"] == "smart":   # what to do when its If is true, then when it is not
        sub = t.get("Sub") if isinstance(t.get("Sub"), list) and len(t["Sub"]) == 2 else [None] * 2
        parts = [normalise_tile({**x, "Hold": None, "Double": None} if isinstance(x, dict) else None, True) for x in sub]
        n["Sub"] = [x if x["Kind"] in HOLD_KINDS else new_tile() for x in parts]
    return n


def looks_at(t):
    """The part of a smart tile's setting before the |; empty for other tiles."""
    return t["Arg"].split("|")[0] if t["Kind"] == "smart" else ""


def times(text):
    """"18:00-23:00" or "9-17:30" as minutes into the day, or None when it is not two times."""
    m = re.fullmatch(r"\s*(\d{1,2})(?::(\d{1,2}))?\s*-\s*(\d{1,2})(?::(\d{1,2}))?\s*", text, re.ASCII)
    if not m:
        return None
    a, b, c, d = (int(x or 0) for x in m.groups())
    both = (a * 60 + b, c * 60 + d)
    return both if b < 60 and d < 60 and max(both) <= 24 * 60 else None


def between(text, now):
    """The end is not included. An end before the start is on the next day."""
    t = times(text)
    return bool(t) and (t[0] <= now < t[1] if t[0] <= t[1] else now >= t[0] or now < t[1])


def normalise_page(p):
    """Always six squares, in landscape reading order."""
    p = p if isinstance(p, dict) else {}
    tiles = p.get("Tiles") if isinstance(p.get("Tiles"), list) else []
    text = lambda k: p.get(k) if isinstance(p.get(k), str) else ""
    n = {"Name": text("Name").strip() or "Tiles", "Tiles": [normalise_tile(t) for t in (tiles + [None] * 6)[:6]],
         "First": p.get("First") is True, "Profile": text("Profile"), "Games": text("Games"), "OnlyOpen": p.get("OnlyOpen") is True,
         "Discord": p.get("Discord") is True, "Hidden": False, "Without": "",
         "Live": "" if p.get("Discord") is True else text("Live")}      # what fills its empty squares, or nothing: see live.py
    if n["Discord"]:    # the call fills it, but for its last square, which can be any tile
        n.update(Name="Discord", OnlyOpen=False, Hidden=p.get("Hidden") is True, Without=",".join(e for e in EXTRAS if e in text("Without").split(",")),
                 Tiles=[new_tile()] * OWN + n["Tiles"][OWN:])
        n["Tiles"] = copy.deepcopy(n["Tiles"])
    return n


OWN = 5         # the square of the Discord page that is the user's
EXTRAS = ("mic", "whisper", "game", "music")    # what the Discord page can leave out


def discord_page():
    return normalise_page({"Discord": True})


def shows(page, extra):
    return extra not in page["Without"].split(",")


def show(page, extra, on):
    page["Without"] = ",".join(e for e in EXTRAS if (not on if e == extra else not shows(page, e)))


def call_tiles():
    """What a new submenu on the Discord page starts with."""
    return [new_tile("dmic"), new_tile("whisper"), new_tile("dcall", "stream"), new_tile("dcall", "deafen"), new_tile("dcall", "leave")]


def starter_page():
    return normalise_page({"Name": "PC", "Tiles": [new_tile(k) for k in ("cpu", "ram", "playing", "screenshot", "net", "mic")]})


def every_tile(pages):
    """Each tile, with what holding and double tapping do and what is inside submenus."""
    for p in pages:
        stack = list(p["Tiles"])
        while stack:
            t = stack.pop()
            yield t
            stack += [t[k] for k in ("Hold", "Double") if t[k]]
            if t["Kind"] in ("submenu", "smart") and t["Sub"]:
                stack += t["Sub"]


def plays(page, name):
    """Is this program, or game, one the page shows itself for? .exe makes no difference."""
    bare = lambda s: re.sub(r"\.exe$", "", s.strip().lower())
    return bool(name) and bare(name) in [bare(g) for g in page["Games"].split(",") if g.strip()]


def submenu_slots(opener, arg, portrait):
    """The squares a submenu's buttons take while open, in reading order. The one that opened it keeps its place."""
    cols = 2 if portrait else 3
    row, col = divmod(opener, cols)
    shape = arg.split("|")[0]
    first = min(row if portrait else col, 1)
    slots = []
    for s in range(6):
        r, c = divmod(s, cols)
        # The long way across the screen, three squares, is a row in landscape and a column in portrait.
        along, same_line = (r, c == col) if portrait else (c, r == row)
        if s != opener and (same_line if shape == "line" else shape != "2x2" or first <= along <= first + 1):
            slots.append(s)
    return slots


def submenu_closes(arg):
    return arg.endswith("|close")


def lines(arg, n=3):
    """The lines of a tile's setting, missing ones empty."""
    return ([x.strip() for x in arg.split("\n")] + [""] * n)[:n]


def split_open(arg):
    """What an open tile starts, as (target, options). Only a quoted path, or a command, can have options."""
    a = arg.strip()
    if a.startswith('"') and '"' in a[1:]:
        end = a.index('"', 1)
        return a[1:end], a[end + 1:].strip()
    return a.strip('"'), ""


def _after(arg, fallback):
    return arg.split("|", 1)[1] if "|" in arg else fallback


def _of(table, arg, fallback):
    return next((short for key, name, short in table if key == arg), fallback)


def steam_what(arg):
    """The part of a Steam setting that is in STEAM."""
    p = arg.split("|")
    return p[0] if p[0] in ("game", "close", "players", "updates") or len(p) < 2 else p[0] + "|" + p[1]


def steam_id(arg):
    """The game a Steam setting is about, or None. Ids go into links, so they are never anything but a number."""
    p = arg.split("|")
    return p[1] if p[0] in ("game", "close", "players") and len(p) > 1 and re.fullmatch(r"\d{1,10}", p[1], re.ASCII) else None


def epic_id(arg):
    """The game an Epic setting is about, or None. Ids go into links, so nothing but these characters."""
    p = arg.split("|")
    return p[1] if p[0] in ("game", "close") and len(p) > 1 and re.fullmatch(r"[A-Za-z0-9_.\-]{1,64}", p[1]) else None


def default_label(t):
    kind, arg = t["Kind"], t["Arg"]
    fixed = {"cpu": "CPU", "ram": "RAM", "gpu": "GPU", "vram": "GPU RAM", "gtemp": "GPU temp", "ctemp": "CPU temp", "screenshot": "Screenshot",
             "snip": "Snip", "clock": "Time", "timer": "Stopwatch", "countdown": "Countdown", "net": "Network", "audioout": "Output",
             "macro": "Macro", "toggle": "Toggle", "web": "Value", "webhook": "Webhook", "soundstop": "Stop sounds", "mute": "Sound",
             "mic": "Mic", "dmic": "Mic", "whisper": "Whisper", "submenu": "Menu", "callmenu": "Call", "gamevol": "Game",
             "calllive": "Call audio", "callmic": "My mic", "callsnd": "Sounds", "playing": "Now playing", "calendar": "Calendar"}
    if kind in fixed:
        return fixed[kind]
    if kind == "smart":
        return " / ".join(label(x) for x in t["Sub"] or [] if x["Kind"]) or "Smart"
    if kind == "date":
        return time.strftime("%A")
    if kind == "fan":
        return _after(arg, "Fan")
    if kind == "ping":
        return arg.strip() or "Ping"
    if kind == "monitor":
        return "Screen back" if "back" in arg.lower().split("\n") else "2nd screen"
    if kind == "script":
        return arg.strip() or "Script"
    if kind == "keys":
        return arg or "Shortcut"
    if kind == "media":
        return dict(MEDIA).get(arg, "Media")
    if kind == "sound":
        return os.path.splitext(os.path.basename(lines(arg)[0]))[0] or "Sound"
    if kind == "weather":
        return arg.split("|")[0] or "Weather"
    if kind == "ha":
        return _after(arg, "Home")
    if kind == "appvol":
        return _after(arg, "App volume")
    if kind == "twitch":
        return arg[4:] or "Say in chat" if arg.startswith("say|") else _of(TWITCH, arg, "Viewers")
    if kind == "obshealth":
        return _of(OBS_HEALTH, arg, "Stream")
    if kind == "dcall":
        return _of(DCALL, arg, "Stream")
    if kind == "obs":
        return _of(OBS, arg, _after(arg, "OBS"))
    if kind == "steam":
        what, name = steam_what(arg), arg.split("|", 2)[2] if arg.count("|") > 1 else ""
        return ("Close " + name if what == "close" else name) if name and steam_id(arg) else _of(STEAM, what, "Steam")
    if kind == "epic":
        what, name = steam_what(arg), arg.split("|", 2)[2] if arg.count("|") > 1 else ""
        return ("Close " + name if what == "close" else name) if name and epic_id(arg) else _of(EPIC, what, "Epic")
    if kind in ("light", "pack", "server", "fps", "gamedata"):
        from . import fps, gamedata, lights, packs, servers
        if kind in ("fps", "gamedata"):
            return _of(fps.ARGS if kind == "fps" else gamedata.READINGS, arg, "FPS" if kind == "fps" else "Game data")
        return {"light": lights, "pack": packs, "server": servers}[kind].default_label(arg)
    if kind == "page":
        return "Previous" if arg == "prev" else "Discord" if arg == "discord" else arg[3:] if arg.startswith("go|") else "Next"
    if kind == "open":
        if not arg.strip():
            return "Open"
        m = re.match(r"[a-z][a-z0-9+.-]+://([^/:]*)", arg.strip(), re.I)
        if m and m.group(1) and not arg.startswith("steam:"):
            return m.group(1).replace("www.", "")
        target = split_open(arg)[0]
        if " " in target and not arg.strip().startswith('"') and not os.path.exists(os.path.expanduser(target)):
            try:
                target = shlex.split(target)[0]
            except (ValueError, IndexError):
                pass
        name = os.path.basename(target.rstrip("/"))
        name = name.split(".")[-2] if name.endswith(".desktop") and name.count(".") else os.path.splitext(name)[0]
        return name.replace("-", " ").capitalize() if target.endswith(".desktop") else name or target
    return ""


def label(t):
    return t["Label"].strip() or default_label(t)


# What the menu says, the setting, and the tile's label. Words in capitals, such as YOUR_TOKEN, are for the user to fill in.
EXAMPLES = {
    "webhook": [
        ("Home Assistant: toggle a light", "POST http://homeassistant.local:8123/api/services/light/toggle\nAuthorization: Bearer YOUR_LONG_LIVED_TOKEN\n\n{\"entity_id\": \"light.desk\"}", "Desk light"),
        ("Discord: post in a channel", "POST https://discord.com/api/webhooks/YOUR_WEBHOOK_ID/YOUR_WEBHOOK_TOKEN\n\n{\"content\": \"Hopping on, join me!\"}", "Join me"),
        ("IFTTT: trigger an applet", "POST https://maker.ifttt.com/trigger/YOUR_EVENT/with/key/YOUR_KEY\n\n{\"value1\": \"from HoboDeck\"}", "IFTTT"),
        ("Phone notification (ntfy.sh)", "POST https://ntfy.sh/YOUR_TOPIC\nTitle: HoboDeck\n\nGame's on!", "Notify"),
        ("Node-RED: start a flow", "POST http://localhost:1880/hobodeck\n\n{\"button\": \"1\"}", "Node-RED")],
    "monitor": [
        ("Discord, a picture and a web page", "discord\nControls = ~/Pictures/controls.png\nhttps://www.youtube.com/", "2nd screen"),
        ("Back to the one before (for When held)", "back", "Back")],
    "macro": [
        ("Say gg in game chat", "keys Enter\nwait 150\ntype gg wp\nkeys Enter", "gg"),
        ("Pause music and mute mic", "media PlayPause\nmic", "AFK"),
        ("Open Discord and Spotify", "open discord\nwait 2000\nopen spotify", "Apps"),
        ("Skip two tracks", "media Next\nwait 300\nmedia Next", "Skip 2")],
    "toggle": [
        ("Quiet mode: mute mic and pause music, then undo", "mic\nmedia PlayPause\n---\nmic\nmedia PlayPause", "Quiet"),
        ("Discord mute (Ctrl+Shift+M), lit while muted", "keys Ctrl+Shift+M", "Muted")],
    "web": [
        ("Weather now (Open-Meteo; set your latitude and longitude)", "https://api.open-meteo.com/v1/forecast?latitude=51.51&longitude=-0.13&current=temperature_2m,wind_speed_10m\ncurrent.temperature_2m\ncurrent.wind_speed_10m", "Outside"),
        ("GitHub stars of a repository", "https://api.github.com/repos/kghunt/HoboDeck\nstargazers_count\nforks_count", "Stars"),
        ("Battery charge of this laptop", "/sys/class/power_supply/BAT0/capacity", "Battery"),
        ("First line of a text file", "~/hobodeck.txt", "Note")],
    "open": [
        ("OBS, with its replay buffer running", "obs --startreplaybuffer --minimize-to-tray", "OBS"),
        ("Files", "~", "Files"), ("A web page", "https://www.youtube.com/", "YouTube")],
    "ping": [("Cloudflare DNS", "1.1.1.1", "Net"), ("Google DNS", "8.8.8.8", "Google"), ("Your router (often this)", "192.168.1.1", "Router")],
    "keys": [
        ("Steam overlay", "Shift+Tab", "Steam"), ("Switch to the last window", "Alt+Tab", "Switch"), ("Close the window in front", "Alt+F4", "Close"),
        ("Show all windows (GNOME)", "Win", "Windows"), ("Move the window to the other screen (GNOME)", "Win+Shift+Right", "Move"),
        ("Lock the screen", "Win+L", "Lock"), ("Record the screen (GNOME)", "Ctrl+Alt+Shift+R", "Record"),
        ("Copy", "Ctrl+C", "Copy"), ("Paste", "Ctrl+V", "Paste"), ("Undo", "Ctrl+Z", "Undo")],
}


def page_file(pages, leave_out_private):
    """Pages to save as a .hobodeck file."""
    out = copy.deepcopy(pages)
    for p in out:
        p["Profile"] = ""
    if leave_out_private:
        for t in every_tile(out):
            if t["Kind"] in ("webhook", "web", "macro", "toggle", "monitor"):
                t["Arg"] = ""
    return {"HoboDeck": "linux", "Pages": out}


def read_page_file(data):
    pages = data.get("Pages") if isinstance(data, dict) else None
    if not isinstance(pages, list) or not 0 < len(pages) <= 100:
        raise ValueError("not a page file")
    return [normalise_page(p) for p in pages]


def private_tiles(pages):
    return [t for t in every_tile(pages) if t["Kind"] in ("webhook", "web", "macro", "toggle", "monitor") and t["Arg"].strip()]


def acting_tiles(pages):
    return [t for t in every_tile(pages) if t["Kind"] in ("open", "macro", "toggle", "keys", "webhook", "pack", "monitor") and t["Arg"].strip()]


def self_acting(pages):
    return [t for t in every_tile(pages) if t["Kind"] == "smart" and t["Auto"]]


def add_pages(to, pages):
    """Puts pages after the ones there are. A name already taken gets a number, and tiles that go to that page follow."""
    pages = copy.deepcopy([p for p in pages if not p.get("Discord")])     # there is always one already
    taken, names = {p["Name"] for p in to}, {}
    for p in pages:
        name, n = p["Name"], 2
        while name in taken:
            name, n = "%s %d" % (p["Name"], n), n + 1
        taken.add(name)
        names.setdefault(p["Name"], name)
        p["Name"], p["First"] = name, False
    for t in every_tile(pages):
        if t["Kind"] == "page" and t["Arg"].startswith("go|"):
            t["Arg"] = "go|" + names.get(t["Arg"][3:], t["Arg"][3:])
    return to + pages
