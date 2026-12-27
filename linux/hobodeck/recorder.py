"""Records key presses as macro steps: keys going down and up become "keys Ctrl+C", "type hello", "hold W 1200" and "wait 500"."""
from . import keys

LONG_PRESS, SHORT_WAIT, TYPING_GAP = 400, 100, 1500      # ms
MODIFIERS = {29: "Ctrl", 97: "Ctrl", 42: "Shift", 54: "Shift", 56: "Alt", 100: "AltGr", 125: "Win", 126: "Win"}


class Step:
    def __init__(self, start, end, keys=None, text=None, held=0):
        self.start, self.end, self.keys, self.text, self.held = start, end, keys, text, held


class Recorder:
    """Keys are the kernel's numbers for them, and times are in ms."""

    def __init__(self):
        self.pauses = True
        self.clear()

    def clear(self):
        self.steps, self.down, self.made, self.held, self.alone = [], {}, {}, [], None

    def let_go(self):
        """Another window has the keys now, so nothing will be heard of the ones held."""
        self.down, self.made, self.held, self.alone = {}, {}, [], None

    def key(self, code, is_down, now, text=None):
        """text is what the key types with the ones held now, or None when it types nothing."""
        if code in MODIFIERS:
            self._modifier(code, is_down, now)
        elif is_down:
            self._press(code, now, text)
        else:
            self._up(code, now)

    def _press(self, code, now, text):
        self.alone = None
        if code in self.down:
            return       # the desktop repeating it
        self.down[code] = now
        held = {MODIFIERS[m] for m in self.held}
        shortcut = held & {"Ctrl", "Alt", "Win"}
        types = bool(text) and text >= " " and text != "\x7f" and not shortcut
        last = self.steps[-1] if self.steps else None
        typing = last is not None and last.text is not None and not last.held and (not self.pauses or now - last.end < TYPING_GAP)
        if code == 14 and typing and not shortcut:       # a slip put right while typing leaves no trace
            last.text, last.keys, last.end = last.text[:-1], None, now
            if not last.text:
                self.steps.pop()
            return
        name = keys.name_of(code)
        name = name and "+".join([m for m in ("Ctrl", "Shift", "Alt", "AltGr", "Win") if m in held] + [name])
        if types and typing:
            last.text, last.keys, last.end = last.text + text, None, now
            self.made[code] = last
        elif types or name:
            s = self.made[code] = Step(now, now, None if types and "AltGr" in held else name, text if types else None)
            self.steps.append(s)

    def _up(self, code, now):
        since, s = self.down.pop(code, None), self.made.pop(code, None)
        if since is None or s is None:
            return       # it was down before the recording began
        s.end = max(s.end, now)
        # A key held down, such as one to walk with. A letter among others was only typed slowly.
        if now - since >= LONG_PRESS and s.keys and "+" not in s.keys:
            s.held = now - since

    def _modifier(self, code, is_down, now):
        if is_down:
            if code not in self.held:
                self.held.append(code)
                self.alone, self.down[code] = code if len(self.held) == 1 else None, now
            return
        if code in self.held:
            self.held.remove(code)
        since = self.down.pop(code, None)
        if since is not None and self.alone == code:
            self.alone = None
            self.steps.append(Step(since, now, MODIFIERS[code], held=now - since if now - since >= LONG_PRESS else 0))

    def text(self):
        near = lambda ms: min(60000, max(50, (int(ms) + 25) // 50 * 50))
        out, before = [], None
        for s in self.steps:
            if self.pauses and before and s.start - before.end >= SHORT_WAIT:
                out.append("wait %d" % near(s.start - before.end))
            before = s
            if s.held:
                out.append("hold %s %d" % (s.keys, near(s.held)))
            elif s.keys:
                out.append("keys " + s.keys)
            else:
                # Spaces at the ends of a line would be lost, so they are pressed instead.
                words, first = s.text.strip(" "), len(s.text) - len(s.text.lstrip(" "))
                out += ["keys Space"] * first
                if words:
                    out += ["type " + words] + ["keys Space"] * (len(s.text) - first - len(words))
        return "\n".join(out)
