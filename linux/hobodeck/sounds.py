"""The soundboard: plays sound files with GStreamer, on up to two outputs and into calls."""
import os
import threading
import time

from . import tiles
from .util import log, spawn


def parse(arg):
    """(file, volume, what a second tap does: "" stops it, "restart" starts it over, "loop" repeats until tapped)"""
    f, volume, again = tiles.lines(arg)
    try:
        volume = max(0, min(100, int(volume)))
    except ValueError:
        volume = 100
    return os.path.expanduser(f.strip('"')), volume, again if again in ("restart", "loop") else ""


class Playing:
    def __init__(self):
        self.stop = False
        self.left = 0


class SoundBoard:
    def __init__(self, config, call, changed):
        self.config, self.call, self.changed = config, call, changed
        self.gate = threading.Lock()
        self.playing = {}

    def is_playing(self, tile):
        with self.gate:
            return bool(self.playing.get(tile))

    def stop(self, tile):
        with self.gate:
            for p in self.playing.pop(tile, []):
                p.stop = True

    def stop_all(self):
        with self.gate:
            for all_ in self.playing.values():
                for p in all_:
                    p.stop = True
            self.playing.clear()

    def tap(self, tile, arg):
        """Plays or stops a tile's sound. Returns a short note for the tile if it cannot, or None."""
        path, volume, again = parse(arg)
        was = self.is_playing(tile)
        if was:
            self.stop(tile)
            if again != "restart":
                return None
        if not path:
            return "No file"
        if not os.path.isfile(path):
            return "No such file"
        outputs = [(self.config["SoundOutput"], volume)]
        if self.config["SoundAlso"] and self.config["SoundAlso"] != self.config["SoundOutput"]:
            outputs.append((self.config["SoundAlso"], volume))
        if self.call.on:
            outputs.append((self.call.SINK, volume * self.call.sound_level() / 100))
        p = Playing()
        p.left = len(outputs)
        with self.gate:
            self.playing.setdefault(tile, []).append(p)
        for device, level in outputs:
            spawn(self._play, tile, p, path, device, level, again == "loop", name="sound")
        return None

    def _play(self, tile, p, path, device, level, loop):
        try:
            play(path, device, level, loop, lambda: p.stop)
        except Exception as e:
            log("sound: %s" % e)
        with self.gate:
            p.left -= 1
            if p.left == 0 and p in self.playing.get(tile, []):
                self.playing[tile].remove(p)
                if not self.playing[tile]:
                    del self.playing[tile]
        self.changed()


def play(path, device, level, loop, stopped):
    import gi
    gi.require_version("Gst", "1.0")
    from gi.repository import Gst
    if not Gst.is_initialized():
        Gst.init(None)
    player, sink = Gst.ElementFactory.make("playbin"), Gst.ElementFactory.make("pulsesink")
    if not player or not sink:
        raise OSError("GStreamer's good plugins are not installed")
    if device:
        sink.set_property("device", device)
    sink.set_property("client-name", "HoboDeck")
    sink.set_property("stream-properties", Gst.Structure.new_from_string("props,application.id=io.github.kghunt.HoboDeck,media.role=event"))
    player.set_property("audio-sink", sink)
    player.set_property("flags", 0x2 | 0x10)   # sound, with a volume; never a picture
    player.set_property("volume", (level / 100) ** 3)   # as the desktop's own sliders do, so 50% sounds half as loud
    player.set_property("uri", Gst.filename_to_uri(os.path.abspath(path)))
    bus = player.get_bus()
    player.set_state(Gst.State.PLAYING)
    try:
        while not stopped():
            m = bus.timed_pop_filtered(50 * Gst.MSECOND, Gst.MessageType.EOS | Gst.MessageType.ERROR)
            if m is None:
                continue
            if m.type == Gst.MessageType.ERROR:
                raise OSError(m.parse_error()[0].message)
            if not loop:
                break
            player.seek_simple(Gst.Format.TIME, Gst.SeekFlags.FLUSH, 0)
    finally:
        player.set_state(Gst.State.NULL)


def beep():
    for name in ("complete", "bell", "message"):
        path = "/usr/share/sounds/freedesktop/stereo/%s.oga" % name
        if os.path.exists(path):
            for _ in range(3):
                try:
                    play(path, "", 100, False, lambda: False)
                except Exception as e:
                    log("beep: %s" % e)
                    return
                time.sleep(0.2)
            return
