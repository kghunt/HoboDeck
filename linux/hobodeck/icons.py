"""Tile icons: symbols from the desktop's icon theme, or pictures, turned into the small images the deck draws.

A tile's icon setting is empty for none, "auto" for the usual one for what it does, "g:E720" for a symbol, "s:2600" for a
weather sign, or "i:" and a small PNG in base64. One that fills the tile is "f:" and a JPEG: see pictures.py. The codes are Windows' own, so that page files look right on both."""
import base64
import glob
import io
import os
import struct
import threading
import zlib
from collections import OrderedDict

from PIL import Image, ImageOps

from . import pictures, tiles
from .util import log

SIZE = 40
SYMBOLS = [
    ("E768", "Play", "media-playback-start"), ("E769", "Pause", "media-playback-pause"), ("E71A", "Stop", "media-playback-stop"),
    ("E892", "Previous", "media-skip-backward"), ("E893", "Next", "media-skip-forward"), ("E767", "Volume", "audio-volume-high"),
    ("E74F", "Mute", "audio-volume-muted"), ("E720", "Microphone", "audio-input-microphone"), ("E7F6", "Headphones", "audio-headphones"),
    ("EC4F", "Music", "emblem-music folder-music audio-x-generic"), ("E714", "Video", "camera-video"), ("E722", "Camera", "camera-photo"),
    ("E7C8", "Record", "media-record"), ("EB9F", "Picture", "image-x-generic"), ("E8B2", "Film", "video-x-generic"),
    ("E7FC", "Game", "input-gaming applications-games"), ("E7F4", "Screen", "video-display"), ("E977", "Computer", "computer"),
    ("E765", "Keyboard", "input-keyboard"), ("E962", "Mouse", "input-mouse"), ("E8B7", "Folder", "folder"), ("E8E5", "Open", "document-open"),
    ("E8A5", "Document", "x-office-document text-x-generic"), ("E80F", "Home", "go-home user-home"), ("E713", "Settings", "emblem-system preferences-system"),
    ("E721", "Search", "edit-find system-search"), ("E774", "Web", "web-browser"), ("E71B", "Link", "insert-link"), ("E715", "Mail", "mail-unread"),
    ("E8BD", "Chat", "chat-message-new user-available"), ("E716", "People", "system-users"), ("E77B", "Person", "avatar-default"),
    ("E717", "Phone", "call-start"), ("E787", "Calendar", "x-office-calendar"), ("E823", "Clock", "preferences-system-time"),
    ("E916", "Stopwatch", "alarm"), ("EA8F", "Bell", "preferences-system-notifications"), ("E735", "Star", "starred"),
    ("EB52", "Heart", "emote-love"), ("E7C1", "Flag", "emoji-flags"), ("E718", "Pin", "view-pin"), ("E72E", "Lock", "changes-prevent system-lock-screen"),
    ("E785", "Unlock", "changes-allow"), ("E7E8", "Power", "system-shutdown"), ("E72C", "Refresh", "view-refresh"),
    ("E74E", "Save", "media-floppy document-save"), ("E74D", "Bin", "user-trash"), ("E8C6", "Cut", "edit-cut"), ("E8C8", "Copy", "edit-copy"),
    ("E77F", "Paste", "edit-paste"), ("E7A7", "Undo", "edit-undo"), ("E710", "Plus", "list-add"), ("E73E", "Tick", "object-select emblem-ok"),
    ("E711", "Cross", "window-close"), ("E70F", "Pencil", "document-edit"), ("EA80", "Light bulb", "emoji-objects"),
    ("E945", "Lightning", "thunderbolt weather-storm"), ("E706", "Sun", "weather-clear display-brightness"), ("E708", "Moon", "weather-clear-night"),
    ("E753", "Cloud", "weather-overcast"), ("E896", "Download", "folder-download document-save"), ("E898", "Upload", "document-send network-transmit"),
    ("E707", "Map", "mark-location find-location"), ("E804", "Car", "emoji-travel"), ("E709", "Aeroplane", "airplane-mode"),
    ("E719", "Shop", "system-software-install"), ("E76E", "Smile", "face-smile"), ("E740", "Full screen", "view-fullscreen"),
    ("E8AB", "Switch", "object-flip-horizontal media-playlist-repeat"), ("E7A8", "Crop", "applets-screenshooter edit-cut"),
    ("EA86", "Puzzle", "application-x-addon preferences-other"), ("E701", "Wi-Fi", "network-wireless"), ("E702", "Bluetooth", "bluetooth-active bluetooth"), ("E749", "Printer", "printer"),
    ("E790", "Palette", "preferences-color color-select"), ("E943", "Code", "utilities-terminal"), ("E8EF", "Calculator", "accessories-calculator"),
    ("E90F", "Spanner", "applications-engineering"), ("E8F1", "Library", "accessories-dictionary view-grid"), ("E76B", "Left", "go-previous"), ("E76C", "Right", "go-next"),
]
WEATHER = {"2601": "weather-overcast", "2600": "weather-clear", "1F319": "weather-clear-night", "1F32B": "weather-fog",
           "26A1": "weather-storm", "2744": "weather-snow", "1F327": "weather-showers"}
THEMES = {**{code: names.split() for code, title, names in SYMBOLS}, **{c: [n, "weather-overcast"] for c, n in WEATHER.items()},
          "F781": ["microphone-disabled", "microphone-sensitivity-muted"]}     # only for a muted microphone

_gate = threading.RLock()
_made = {}                 # by setting
_keys = OrderedDict()      # by key, for when the deck asks; album art comes and goes, so only the latest are kept


class IconData:
    """40 by 40 pixels, two to a byte: 16 strengths of white, or 15 colours and see-through."""

    def __init__(self, values, palette=None):
        self.mask = palette is None
        self.palette = (palette or []) + [0] * (16 - len(palette or []))
        self.pixels = bytes(values[i] << 4 | values[i + 1] for i in range(0, len(values), 2))
        # The deck asks for an icon by this, so the same picture is only ever sent once.
        self.key = "%08x" % zlib.crc32(bytes([self.mask]) + struct.pack("<16H", *self.palette) + self.pixels)

    def lines(self):
        """As the deck's ICON and I lines. See the top of the sketch."""
        yield "ICON\t%s\t%s\t%s" % (self.key, "M" if self.mask else "P", "".join("%04x" % c for c in self.palette))
        for at in range(0, len(self.pixels), 150):
            yield "I\t%s\t%d\t%s" % (self.key, at, base64.b64encode(self.pixels[at:at + 150]).decode())


def by_key(key):
    with _gate:
        return _keys.get(key)


def remember(d):
    with _gate:
        _keys[d.key] = d
        _keys.move_to_end(d.key)
        while len(_keys) > 400:
            _keys.popitem(last=False)
    return d


def _theme_file(name):
    data = [os.path.expanduser("~/.local/share")] + (os.environ.get("XDG_DATA_DIRS") or "/usr/local/share:/usr/share").split(":") + ["/usr/share"]
    for theme in ("Adwaita", "breeze", "Yaru", "gnome", "hicolor"):
        for d in data:
            for depth in ("*/*", "*"):
                found = glob.glob(os.path.join(d, "icons", theme, depth, name + "-symbolic.svg"))
                if found:
                    return found[0]
    return None


def _symbol(code):
    """The symbol's shape, as strengths of white, or None when the desktop has nothing like it."""
    from gi.repository import GdkPixbuf
    for name in THEMES.get(code, []):
        path = _theme_file(name)
        if not path:
            continue
        p = GdkPixbuf.Pixbuf.new_from_file_at_size(path, 160, 160)
        im = Image.frombytes("RGBA", (p.get_width(), p.get_height()), p.get_pixels(), "raw", "RGBA", p.get_rowstride())
        alpha = im.getchannel("A")
        box = alpha.getbbox()
        if box:
            return fit(alpha.crop(box), round(SIZE * 0.86), "L")
    return None


def fit(im, inner, mode="RGBA"):
    """As large as fits, in the middle of a square."""
    scale = inner / max(im.size)
    im = im.convert(mode).resize([max(1, round(n * scale)) for n in im.size], Image.LANCZOS)
    out = Image.new(mode, (SIZE, SIZE), 0)
    out.paste(im, ((SIZE - im.width) // 2, (SIZE - im.height) // 2))
    return out


def image(spec):
    """A picture of the setting, 40 pixels square, for the deck or the window: L for a symbol, RGBA for a picture."""
    if len(spec) < 3:
        return None
    if pictures.full(spec):
        return pictures.draw(spec, SIZE, SIZE).convert("RGBA")
    if spec.startswith("i:"):
        return fit(Image.open(io.BytesIO(base64.b64decode(spec[2:]))), SIZE)
    return _symbol(spec[2:].upper())


def colours(im):
    """A picture in the 15 colours that suit it best."""
    im = fit(im, SIZE)
    solid = [a >= 128 for a in im.getchannel("A").tobytes()]
    if not any(solid):
        return IconData([0] * (SIZE * SIZE), [0])
    rgb = im.convert("RGB")
    raw = rgb.tobytes()
    px = [tuple(raw[i:i + 3]) for i in range(0, len(raw), 3)]
    # See-through pixels should not use up colours.
    some = px[solid.index(True)]
    rgb.putdata([p if s else some for p, s in zip(px, solid)])
    q = rgb.quantize(15, method=Image.Quantize.MEDIANCUT, dither=Image.Dither.NONE)
    pal = (q.getpalette() or [])[:45]
    palette = [0] + [pal[i] >> 3 << 11 | pal[i + 1] >> 2 << 5 | pal[i + 2] >> 3 for i in range(0, len(pal) - 2, 3)]
    return IconData([v + 1 if s else 0 for v, s in zip(q.tobytes(), solid)], palette[:16])


def get(spec):
    if not spec:
        return None
    with _gate:
        if spec in _made:
            d = _made[spec]
        else:
            d = None
            try:
                im = image(spec)
                if im is not None:
                    d = colours(im) if im.mode == "RGBA" else IconData([a * 15 // 255 for a in im.tobytes()])
            except Exception as e:
                log("icon: %s" % e)
            if len(_made) > 200:
                _made.clear()
            _made[spec] = d
        return remember(d) if d else None


def from_file(path, fill=False):
    """A picture file as a setting. It is kept in the settings, so the file can be moved, and shared pages have it."""
    size = 320 if fill else SIZE
    if path.lower().endswith((".svg", ".svgz")):
        from gi.repository import GdkPixbuf
        p = GdkPixbuf.Pixbuf.new_from_file_at_size(path, size, size)
        im = Image.frombytes("RGBA" if p.get_has_alpha() else "RGB", (p.get_width(), p.get_height()), p.get_pixels(), "raw",
                             "RGBA" if p.get_has_alpha() else "RGB", p.get_rowstride())
    else:
        im = ImageOps.exif_transpose(Image.open(path))      # phones save pictures sideways, with a note of which way up they go
    if fill:
        return pictures.setting(im)
    out = io.BytesIO()
    fit(im, SIZE).save(out, "PNG")
    return "i:" + base64.b64encode(out.getvalue()).decode()


def muted(kind, on):
    """The icon of a tile that mutes, when what it mutes is muted; otherwise None, for its usual one."""
    return get("g:F781" if kind in ("mic", "dmic") else "g:E74F") if on else None


def usual(t):
    """The usual icon for what a tile does."""
    kind, arg = t["Kind"], t["Arg"]
    fixed = {"screenshot": "E722", "snip": "E7A8", "keys": "E765", "mute": "E767", "mic": "E720", "dmic": "E720", "audioout": "E7F6",
             "macro": "E945", "toggle": "E7E8", "monitor": "E7F4", "smart": "E8AB", "webhook": "E71B", "sound": "EC4F", "soundstop": "E71A", "whisper": "E767", "submenu": "E8B7",
             "callmenu": "E716", "calllive": "E717", "calendar": "E787", "playing": "EC4F", "light": "EA80"}
    if kind == "weather":
        return "s:2601"
    if kind == "pack":
        from . import packs
        return packs.icon_for(arg)
    if kind == "media":
        code = {"Next": "E893", "Previous": "E892", "Stop": "E71A", "VolumeUp": "E767", "VolumeDown": "E767"}.get(arg, "E768")
    elif kind == "open":
        code = "E774" if arg.startswith("http") else "E7FC" if arg.startswith("steam:") else "E8E5"
    elif kind == "page":
        code = {"prev": "E76B", "discord": "E8BD", "": "E76C"}.get(arg, "E8AB")
    elif kind == "dcall":
        code = {"camera": "E714", "deafen": "E7F6", "leave": "E711"}.get(arg, "E7F4")
    elif kind == "obs":
        code = {"record": "E7C8", "pause": "E769", "replay": "E74E", "buffer": "E72C", "cam": "E722"}.get(arg) or \
               ("E767" if arg.startswith("mute|") else "E7F4" if arg.startswith("scene|") else "E714")
    elif kind == "steam":
        from . import steam
        what, own = tiles.steam_what(arg), steam.picture(tiles.steam_id(arg))
        if own and what != "close":
            return own
        code = {"close": "E711", "updates": "", "players": "", "open|friends": "E716", "open|library": "E8F1", "open|downloads": "E896",
                "open|bigpicture": "E7F4", "status|online": "E77B", "status|away": "E708", "status|invisible": "E72E"}.get(what, "E7FC")
    elif kind == "epic":
        code = {"close": "E711", "open|library": "E8F1", "open|store": "E719"}.get(tiles.steam_what(arg), "E7FC")
    elif kind == "ha":
        domain = arg.split(".")[0]
        code = {"light": "EA80", "lock": "E72E", "scene": "E945", "script": "E945"}.get(domain, "" if "sensor" in domain else "E7E8")
    elif kind == "twitch":
        code = {"clip": "E8B2", "marker": "E7C1"}.get(arg, "E8BD" if arg.startswith("say|") else "")
    else:
        code = fixed.get(kind, "")
    return "g:" + code if code else ""


def resolve(t):
    return usual(t) if t["Icon"] == "auto" else t["Icon"]
