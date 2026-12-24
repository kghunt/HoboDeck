"""Pictures that fill a whole tile. The deck keeps them itself and asks for each only once. See PIC in the top of the sketch.

As an icon setting one is "f:" and a JPEG in base64, so the file can be moved, and shared pages have it."""
import base64
import io
import struct
import threading
import zlib
from collections import OrderedDict

from PIL import Image

from .util import log

SINCE = 18                          # the first firmware that can show them; an older one gets a small icon
PIECE, COLOURS, MOST = 1500, 256, 14000
# Tiles are 105 by 102 pixels, or 118 by 94 in portrait. Pictures are kept a little larger than either.
TALLEST, WIDEST = 105 / 102, 118 / 94
KEEP_W, KEEP_H = 160, 136
BEHIND = (43, 45, 56)               # the deck's tiles, for see-through pictures

_gate = threading.RLock()
_keys, _specs = {}, {}              # by setting, and back
_made = OrderedDict()


def full(spec):
    return (spec or "").startswith("f:")


def flat(im):
    """Without anything see-through."""
    im = im.convert("RGBA")
    out = Image.new("RGB", im.size, BEHIND)
    out.paste(im, mask=im.getchannel("A"))
    return out


def cover(im, w, h):
    """The middle of a picture, as large as fills this shape."""
    scale = max(w / im.width, h / im.height)
    x, y = (im.width - w / scale) / 2, (im.height - h / scale) / 2
    return im.resize((w, h), Image.LANCZOS, box=(max(0, x), max(0, y), min(im.width, im.width - x), min(im.height, im.height - y)))


def setting(im):
    """A picture as an icon setting."""
    im = flat(im)
    shape = max(TALLEST, min(WIDEST, im.width / im.height))     # only the middle that some way up would show
    h = min(im.height, im.width / shape, max(KEEP_H, KEEP_W / shape))
    im = cover(im, max(1, round(h * shape)), max(1, round(h)))
    for quality in range(92, 20, -8):
        out = io.BytesIO()
        im.save(out, "JPEG", quality=quality)
        if out.tell() <= MOST:
            break
    return "f:" + base64.b64encode(out.getvalue()).decode()


def draw(spec, w, h):
    return cover(Image.open(io.BytesIO(base64.b64decode(spec[2:]))).convert("RGB"), w, h)


def key(spec):
    """The deck asks for a picture by this. Raise the number in it if pictures are ever sent differently, as decks keep them."""
    with _gate:
        if spec not in _keys:
            k = "p%07x" % (zlib.crc32(b"1" + spec.encode("ascii", "replace")) & 0xFFFFFFF)
            try:
                draw(spec, 8, 8)
            except Exception as e:
                log("picture: %s" % e)
                k = ""      # spoilt, so show the label
            if len(_keys) > 400:
                _keys.clear()
                _specs.clear()
            _keys[spec], _specs[k] = k, spec
        return _keys[spec]


def made(k, w, h):
    """256 colours, then a byte for each pixel."""
    with _gate:
        if (k, w, h) not in _made:
            if not k or k not in _specs:
                return None
            q = draw(_specs[k], w, h).quantize(COLOURS, method=Image.Quantize.MEDIANCUT, dither=Image.Dither.NONE)
            pal = ((q.getpalette() or []) + [0] * 768)[:768]
            _made[k, w, h] = struct.pack("<256H", *(pal[i] >> 3 << 11 | pal[i + 1] >> 2 << 5 | pal[i + 2] >> 3 for i in range(0, 768, 3))) + q.tobytes()
            while len(_made) > 24:
                _made.popitem(last=False)
        return _made[k, w, h]


def answer(f):
    """The lines to send for PIC <key> <width> <height> <offset>, or None."""
    try:
        k, w, h, start = f[1], int(f[2]), int(f[3]), int(f[4])
    except ValueError:
        return None
    data = made(k, w, h) if 8 <= w <= 240 and 8 <= h <= 240 else None
    if not data or not 0 <= start < len(data):
        return None
    end = min(len(data), start + PIECE)
    return ["PIC\t%s\t%d\t%d\t%08x" % (k, w, h, zlib.crc32(data))] + \
        ["P\t%s\t%d\t%s" % (k, at, base64.b64encode(data[at:min(end, at + 150)]).decode()) for at in range(start, end, 150)]
