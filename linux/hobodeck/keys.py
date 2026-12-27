"""Presses keys, through the kernel's uinput, so it works on Wayland, on X11 and in games.

installing HoboDeck gives you permission to use it. The kernel deals in keys rather than letters, so the keyboard layout in use
is asked which key types what."""
import ctypes
import ctypes.util
import fcntl
import os
import re
import struct
import subprocess
import threading
import time

from .util import Trouble, log

CTRL, SHIFT, ALT, SUPER, ALTGR = 29, 42, 56, 125, 100
# As the Windows app names them, with a few more that people type.
NAMED = {
    "ctrl": CTRL, "control": CTRL, "shift": SHIFT, "alt": ALT, "win": SUPER, "windows": SUPER, "super": SUPER, "meta": SUPER, "altgr": ALTGR,
    "enter": 28, "return": 28, "escape": 1, "esc": 1, "tab": 15, "space": 57, "back": 14, "backspace": 14, "delete": 111, "del": 111,
    "insert": 110, "home": 102, "end": 107, "pageup": 104, "prior": 104, "pagedown": 109, "next": 109, "up": 103, "down": 108, "left": 105, "right": 106,
    "printscreen": 99, "print": 99, "snapshot": 99, "pause": 119, "scroll": 70, "scrolllock": 70, "capslock": 58, "capital": 58, "numlock": 69, "apps": 127, "menu": 127,
    "multiply": 55, "add": 78, "subtract": 74, "divide": 98, "decimal": 83,
    "oemperiod": 52, "oemcomma": 51, "oemminus": 12, "oemplus": 13, "oem1": 39, "oemsemicolon": 39, "oem2": 53, "oemquestion": 53,
    "oem3": 41, "oemtilde": 41, "oem4": 26, "oemopenbrackets": 26, "oem5": 43, "oempipe": 43, "oem6": 27, "oemclosebrackets": 27, "oem7": 40, "oemquotes": 40,
    "volumemute": 113, "volumedown": 114, "volumeup": 115, "medianexttrack": 163, "mediaprevioustrack": 165, "mediastop": 166, "mediaplaypause": 164,
}
NAMED.update({"numpad%d" % n: c for n, c in enumerate((82, 79, 80, 81, 75, 76, 77, 71, 72, 73))})
NAMED.update({"f%d" % n: (58 + n if n < 11 else 76 + n if n < 13 else 170 + n) for n in range(1, 25)})
US = {c: code for row, start in (("1234567890-=", 2), ("qwertyuiop[]", 16), ("asdfghjkl;'`", 30), ("\\zxcvbnm,./", 43)) for code, c in enumerate(row, start)}

_gate = threading.Lock()
_device = None


def layout():
    """The keyboard layout in use, as (layout, variant)."""
    try:
        from gi.repository import Gio
        source = Gio.SettingsSchemaSource.get_default()
        if source and source.lookup("org.gnome.desktop.input-sources", True) and "GNOME" in os.environ.get("XDG_CURRENT_DESKTOP", ""):
            s = Gio.Settings.new("org.gnome.desktop.input-sources")
            for name in ("mru-sources", "sources"):
                for kind, value in s.get_value(name).unpack():
                    if kind == "xkb":
                        return tuple((value.split("+") + [""])[:2])
    except Exception as e:
        log("keyboard layout: %s" % e)
    if os.environ.get("XKB_DEFAULT_LAYOUT"):
        return os.environ["XKB_DEFAULT_LAYOUT"].split(",")[0], os.environ.get("XKB_DEFAULT_VARIANT", "").split(",")[0]
    try:
        out = subprocess.run(["localectl", "status"], capture_output=True, text=True, timeout=3).stdout
        got = [re.search(r"X11 %s: *([^,\n]*)" % k, out) for k in ("Layout", "Variant")]
        return got[0].group(1) if got[0] else "us", got[1].group(1) if got[1] else ""
    except (OSError, subprocess.SubprocessError):
        return "us", ""


def characters(name, variant=""):
    """What each character takes to type on a layout: {character: (key, [keys to hold])}."""
    class Names(ctypes.Structure):
        _fields_ = [(n, ctypes.c_char_p) for n in ("rules", "model", "layout", "variant", "options")]
    found = {}
    try:
        x = ctypes.CDLL(ctypes.util.find_library("xkbcommon") or "libxkbcommon.so.0")
    except OSError:
        return found
    for f in ("xkb_context_new", "xkb_keymap_new_from_names"):
        getattr(x, f).restype = ctypes.c_void_p
    x.xkb_keymap_new_from_names.argtypes = [ctypes.c_void_p, ctypes.POINTER(Names), ctypes.c_int]
    x.xkb_keymap_key_get_syms_by_level.argtypes = [ctypes.c_void_p, ctypes.c_uint32, ctypes.c_uint32, ctypes.c_uint32, ctypes.POINTER(ctypes.POINTER(ctypes.c_uint32))]
    x.xkb_keysym_to_utf32.restype = ctypes.c_uint32
    x.xkb_keymap_unref.argtypes = x.xkb_context_unref.argtypes = [ctypes.c_void_p]
    context = x.xkb_context_new(0)
    keymap = x.xkb_keymap_new_from_names(context, ctypes.byref(Names(b"evdev", b"pc105", name.encode(), variant.encode(), None)), 0)
    if keymap:
        syms = ctypes.POINTER(ctypes.c_uint32)()
        for lev, held in enumerate(([], [SHIFT], [ALTGR], [SHIFT, ALTGR])):
            for key in list(range(2, 58)) + [86]:   # the main block, not the number pad
                if x.xkb_keymap_key_get_syms_by_level(keymap, key + 8, 0, lev, ctypes.byref(syms)) == 1:
                    c = x.xkb_keysym_to_utf32(syms[0])
                    if c >= 32:
                        found.setdefault(chr(c), (key, held))
        x.xkb_keymap_unref(keymap)
    x.xkb_context_unref(context)
    return found


_layouts = {}


def _characters():
    which = layout()
    if which not in _layouts:
        _layouts[which] = characters(*which) or {c: (k, []) for c, k in US.items()}
    return _layouts[which]


def parse(text):
    """The keys of "Ctrl+Shift+M", "Alt+F4" and so on, or None if it cannot be understood."""
    if not text.strip():
        return None
    keys = []
    for part in text.strip().replace("++", "+Plus").split("+"):
        p = part.strip().lower()
        p = p[1] if re.fullmatch(r"d\d", p) else p
        if p in NAMED:
            keys.append(NAMED[p])
        elif p == "plus" or len(p) == 1:
            got = _characters().get("+" if p == "plus" else p) or (US.get(p), [])
            if got[0] is None:
                return None
            keys += [k for k in got[1] if k not in keys] + [got[0]]
        else:
            return None
    return keys


_NICE = {28: "Enter", 1: "Escape", 15: "Tab", 57: "Space", 14: "Back", 111: "Delete", 110: "Insert", 102: "Home", 107: "End", 104: "PageUp", 109: "PageDown",
         103: "Up", 108: "Down", 105: "Left", 106: "Right", 99: "PrintScreen", 119: "Pause", 70: "ScrollLock", 58: "CapsLock", 69: "NumLock", 127: "Menu", 55: "Multiply",
         78: "Add", 74: "Subtract", 98: "Divide", 83: "Decimal", 96: "Enter"}


def name_of(key):
    """What a key is called in a shortcut, or None for one that has no name."""
    if key in _NICE:
        return _NICE[key]
    named = next((n for n, k in NAMED.items() if k == key and re.fullmatch(r"numpad\d|f\d+|volume\w+|media\w+", n)), None)
    if named:
        return named.capitalize()
    c = next((c for c, (k, held) in _characters().items() if k == key and not held), None)
    return "Plus" if c == "+" else c.upper() if c and len(c.upper()) == 1 else c


class Device:
    def __init__(self):
        self.fd = os.open("/dev/uinput", os.O_WRONLY | os.O_NONBLOCK | os.O_CLOEXEC)
        fcntl.ioctl(self.fd, 0x40045564, 1)                          # it has keys
        for key in range(1, 249):
            fcntl.ioctl(self.fd, 0x40045565, key)
        fcntl.ioctl(self.fd, 0x405C5503, struct.pack("<HHHH80sI", 3, 0x1209, 0x4844, 1, b"HoboDeck", 0))
        fcntl.ioctl(self.fd, 0x5501)
        time.sleep(0.7)                                              # the desktop takes a moment to notice a new keyboard

    def emit(self, key, down):
        for kind, code, value in ((1, key, down), (0, 0, 0)):
            os.write(self.fd, struct.pack("llHHi", 0, 0, kind, code, value))
        time.sleep(0.004)


def allowed():
    return os.access("/dev/uinput", os.W_OK)


def prepare():
    """Plugs the pretend keyboard in, so that the first press is not lost."""
    global _device
    with _gate:
        if _device is None:
            try:
                _device = Device()
            except OSError as e:
                log("keyboard: %s" % e)
                raise Trouble("No permission" if isinstance(e, (PermissionError, FileNotFoundError)) else "No keyboard")
        return _device


def press(keys, seconds=0.02):
    d = prepare()
    with _gate:
        try:
            for k in keys:
                d.emit(k, 1)
            time.sleep(seconds)   # some games look only once a frame
        finally:
            for k in reversed(keys):
                d.emit(k, 0)


def send(text, seconds=None):
    keys = parse(text)
    if keys is None:
        log("shortcut not understood: %s" % text)
        raise Trouble("Not understood")
    press(keys, seconds) if seconds else press(keys)


def type_text(text):
    table = _characters()
    prepare()
    missing = 0
    for c in text:
        if c in table:
            press(table[c][1] + [table[c][0]])
        else:
            missing += 1
    if missing:
        log("%d characters are not on this keyboard layout" % missing)
