"""HoboDeck for Linux: links the deck to this PC. The deck's own protocol is described at the top of HoboDeck.ino."""
import gi

for _name, _version in (("GdkPixbuf", "2.0"), ("Gio", "2.0"), ("GLib", "2.0")):
    gi.require_version(_name, _version)
