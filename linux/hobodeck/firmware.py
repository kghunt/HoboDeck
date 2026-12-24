"""The deck's firmware, taken from the Windows release so that there is only ever one build of it.

install.sh and packaging/build.sh run this:  firmware.py <HoboDeck.zip> <HoboDeck.ino> [folder]"""
import functools
import hashlib
import importlib.util
import io
import json
import os
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import zipfile

HERE = os.path.dirname(os.path.abspath(__file__))


def extract(exe):
    """The flash image from address 0, out of HoboDeck.exe. It is found by its partition table and checked by its own hash."""
    at = -1
    while (at := exe.find(b"\xaa\x50", at + 1)) >= 0:
        start = at - 0x8000
        if start < 4 or exe[start + 0x1000:start + 0x1001] != b"\xe9" or exe[start + 0x10000:start + 0x10001] != b"\xe9":
            continue
        image = exe[start:start + struct.unpack("<I", exe[start - 4:start])[0]]
        app = image[0x10000:]
        if len(app) > 32 and hashlib.sha256(app[:-32]).digest() == app[-32:]:
            return image
    raise ValueError("no firmware in there")


@functools.lru_cache(None)
def load():
    """(version, image), or (0, None) when this copy was installed without it."""
    try:
        with open(os.path.join(HERE, "firmware.json")) as f:
            version = json.load(f)["version"]
        with open(os.path.join(HERE, "firmware.bin"), "rb") as f:
            return version, f.read()
    except (OSError, ValueError, KeyError):
        return 0, None


def esptool():
    """How to run it, as distros differ in what they call it."""
    path = shutil.which("esptool") or shutil.which("esptool.py")
    return [path] if path else [sys.executable, "-m", "esptool"] if importlib.util.find_spec("esptool") else None


def install_first(port, image, say):
    """For a new board, through the ESP32's own bootloader. The gap between the two parts holds saved settings."""
    tool = esptool()
    if not tool:
        raise OSError("A new board needs esptool. Install it with your package manager, then try again.")
    with tempfile.TemporaryDirectory() as d:
        parts = []
        for start, end in ((0x1000, 0x9000), (0xE000, len(image))):
            path = os.path.join(d, "%x.bin" % start)
            with open(path, "wb") as f:
                f.write(image[start:end])
            parts += [hex(start), path]
        say("Installing. Do not unplug the deck.")
        p = subprocess.run(tool + ["--chip", "esp32", "--port", port, "--baud", "460800", "--connect-attempts", "40", "write_flash"] + parts,
                           stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=600)
    if p.returncode:
        last = [x for x in p.stdout.strip().split("\n") if x.strip()][-1:]
        raise OSError("The board did not take it. Hold BOOT on the board while you click Install.\n" + "".join(last))


if __name__ == "__main__":
    with zipfile.ZipFile(sys.argv[1]) as z:
        found = extract(z.read("HoboDeck.exe"))
    with io.open(sys.argv[2], encoding="utf-8") as f:
        number = int(re.search(r"FIRMWARE_VERSION\s*=\s*(\d+)", f.read()).group(1))
    out = sys.argv[3] if len(sys.argv) > 3 else HERE
    with open(os.path.join(out, "firmware.bin"), "wb") as f:
        f.write(found)
    with open(os.path.join(out, "firmware.json"), "w") as f:
        json.dump({"version": number}, f)
    print("firmware %d, %d bytes" % (number, len(found)))
