"""Readings from this PC, the game being played, the window in front, screenshots and opening things."""
import ctypes
import glob
import json
import os
import re
import shlex
import shutil
import signal
import subprocess
import threading
import time

from . import tiles
from .audio import is_volume
from .util import Latest, Trouble, log


def read(path):
    try:
        with open(path, encoding="utf-8", errors="replace") as f:
            return f.read().strip()
    except OSError:
        return None


def number(path):
    try:
        return float(read(path))
    except (TypeError, ValueError):
        return None


# ---- Readings ----

class Stats:
    """Only sampled while a tile that shows them is on show. A reading this PC does not give is None."""

    def __init__(self):
        self.ready = False
        self.cpu = self.ram = self.gpu = self.vram = self.gpu_temp = self.cpu_temp = None
        self.ram_used = self.ram_total = self.vram_used = self.vram_total = 0
        self.last_cpu = self.last_idle = None
        self.nvidia = Latest(self._nvidia, 2, 10, "nvidia") if shutil.which("nvidia-smi") else None

    def sample(self, kinds):
        if "cpu" in kinds:
            f = [int(x) for x in (read("/proc/stat") or "cpu 0").split("\n")[0].split()[1:9]]
            now = (sum(f), sum(f[3:5]))   # idle, and waiting for a disk
            if self.last_cpu and now[0] > self.last_cpu[0]:
                self.cpu = 100 * (1 - (now[1] - self.last_cpu[1]) / (now[0] - self.last_cpu[0]))
            self.last_cpu = now
        if "ram" in kinds:
            m = dict(re.findall(r"^(\w+):\s+(\d+)", read("/proc/meminfo") or "", re.M))
            if "MemAvailable" in m:
                self.ram_total = int(m["MemTotal"]) / 1048576
                self.ram_used = self.ram_total - int(m["MemAvailable"]) / 1048576
                self.ram = 100 * self.ram_used / self.ram_total
        if "ctemp" in kinds:
            self.cpu_temp = cpu_temperature()
        if {"gpu", "vram", "gtemp"} & set(kinds):
            self._gpu()
        self.ready = True

    def _gpu(self):
        if self.nvidia:
            got, _ = self.nvidia.get()
            self.gpu, self.vram_used, self.vram_total, self.gpu_temp = got or (None, 0, 0, None)
        else:
            # The card with the most memory of its own is the graphics card, not the processor's own graphics.
            cards = [os.path.dirname(p) for p in glob.glob("/sys/class/drm/card*/device/gpu_busy_percent")]
            if cards:
                card = max(cards, key=lambda c: number(c + "/mem_info_vram_total") or 0)
                self.gpu = number(card + "/gpu_busy_percent")
                self.vram_total = (number(card + "/mem_info_vram_total") or 0) / 2 ** 30
                self.vram_used = (number(card + "/mem_info_vram_used") or 0) / 2 ** 30
                t = [number(p) for p in glob.glob(card + "/hwmon/hwmon*/temp1_input")]
                self.gpu_temp = t[0] / 1000 if t and t[0] else None
            else:
                self.gpu = self._intel()
        self.vram = min(100, 100 * self.vram_used / self.vram_total) if self.vram_total else None

    def _intel(self):
        """Intel counts how long the graphics have been asleep, so the rest is how busy they are."""
        for pattern in ("/sys/class/drm/card*/gt/gt0/rc6_residency_ms", "/sys/class/drm/card*/device/tile0/gt0/gtidle/idle_residency_ms"):
            for path in glob.glob(pattern):
                now, idle = time.monotonic(), number(path)
                if idle is None:
                    continue
                last, self.last_idle = self.last_idle, (now, idle)
                if not last or now <= last[0]:
                    return self.gpu
                return max(0, min(100, 100 - (idle - last[1]) / (now - last[0]) / 10))
        return None

    @staticmethod
    def _nvidia():
        out = subprocess.run(["nvidia-smi", "--query-gpu=utilization.gpu,memory.used,memory.total,temperature.gpu", "--format=csv,noheader,nounits"],
                             capture_output=True, text=True, timeout=6).stdout
        rows = [[float(x) for x in r.split(",")] for r in out.strip().split("\n") if re.fullmatch(r"[\d., ]+", r)]
        if not rows:
            raise Trouble("No reading")
        r = max(rows, key=lambda r: r[2])
        return r[0], r[1] / 1024, r[2] / 1024, r[3]


def cpu_temperature():
    best = None
    for h in glob.glob("/sys/class/hwmon/hwmon*"):
        name = read(h + "/name")
        if name not in ("coretemp", "k10temp", "zenpower", "cpu_thermal"):
            continue
        for p in sorted(glob.glob(h + "/temp*_input")):
            t = number(p)
            if t is None:
                continue
            if (read(p.replace("_input", "_label")) or "").startswith(("Package", "Tdie")):
                return t / 1000
            best = max(best or 0, t / 1000)
    if best is None:
        zones = [number(z + "/temp") for z in glob.glob("/sys/class/thermal/thermal_zone*") if read(z + "/type") in ("x86_pkg_temp", "acpitz")]
        best = max([z / 1000 for z in zones if z] or [0]) or None
    return best


def fans():
    """Every fan this PC reports: (setting, name)."""
    found = []
    for p in sorted(glob.glob("/sys/class/hwmon/hwmon*/fan*_input")):
        chip, fan = read(os.path.dirname(p) + "/name") or "", os.path.basename(p)[:-6]
        title = read(p.replace("_input", "_label")) or "%s %s" % (chip, fan)
        found.append(("%s/%s|%s" % (chip, fan, title.replace("|", " ")), "%s (%d rpm)" % (title, number(p) or 0)))
    return found


def fan(arg):
    """(rpm, percent), either of which may be None."""
    chip, _, name = arg.split("|")[0].partition("/")
    if not re.fullmatch(r"fan\d+", name):
        return None, None
    for h in glob.glob("/sys/class/hwmon/hwmon*"):   # their numbers can change each time the PC starts
        if read(h + "/name") == chip and os.path.exists(h + "/%s_input" % name):
            pwm = number(h + "/pwm" + name[3:])
            return number(h + "/%s_input" % name), None if pwm is None else 100 * pwm / 255
    return None, None


class NetSpeed:
    """Bytes per second in and out, over every real network adapter."""

    def __init__(self):
        self.last = None
        self.down = self.up = None

    def sample(self):
        now, down, up = time.monotonic(), 0, 0
        for line in (read("/proc/net/dev") or "").split("\n")[2:]:
            name, _, rest = line.partition(":")
            f = rest.split()
            if len(f) > 8 and os.path.exists("/sys/class/net/%s/device" % name.strip()):
                down, up = down + int(f[0]), up + int(f[8])
        if self.last and now > self.last[0]:
            self.down = max(0, down - self.last[1]) / (now - self.last[0])
            self.up = max(0, up - self.last[2]) / (now - self.last[0])
        self.last = (now, down, up)


class Pinger:
    """Pings each address on a ping tile in the background, every 2 seconds while it is asked for."""

    def __init__(self):
        self.hosts = {}

    def latest(self, host):
        """(ms, None), or (None, why), or (None, None) before the first reply."""
        host = host.strip()
        if not host:
            return None, "No address"
        if not re.fullmatch(r"[A-Za-z0-9_:][A-Za-z0-9_.:%-]*", host):
            return None, "Bad address"
        if host not in self.hosts:
            self.hosts[host] = Latest(lambda: self.ping(host), 2, 0, "ping")
        return self.hosts[host].get()

    @staticmethod
    def ping(host):
        p = subprocess.run(["ping", "-n", "-c", "1", "-W", "2", host], capture_output=True, text=True, timeout=8, env={**os.environ, "LC_ALL": "C"})
        m = re.search(r"time[=<]([\d.]+) ms", p.stdout)
        if m:
            return float(m.group(1))
        raise Trouble("Not found" if p.returncode == 2 else "Timeout")


# ---- Games and windows ----

NOT_GAMES = {"explorer", "services", "winedevice", "plugplay", "svchost", "rpcss", "tabtip", "steam", "steamwebhelper", "wineboot", "start", "conhost",
             "epicgameslauncher", "epicwebhelper", "galaxyclient", "battle.net", "agent", "riotclientservices", "eadesktop", "ealauncher", "upc",
             "ubisoftconnect", "iexplore", "wusa", "msiexec", "rundll32", "crashreportclient", "unitycrashhandler64", "unitycrashhandler32", "xalia"}


def processes():
    """pid: (parent's pid, command line), of this user's programs."""
    all_, me = {}, os.getuid()
    for pid in os.listdir("/proc"):
        if not pid.isdigit():
            continue
        try:
            if os.stat("/proc/" + pid).st_uid != me:
                continue
            with open("/proc/%s/cmdline" % pid, "rb") as f:
                cmd = f.read().decode("utf-8", "replace").rstrip("\0").split("\0")
            with open("/proc/%s/stat" % pid, encoding="utf-8", errors="replace") as f:
                parent = int(f.read().rpartition(")")[2].split()[1])
            all_[int(pid)] = (parent, cmd)
        except (OSError, ValueError, IndexError):
            pass   # it has just gone
    return all_


def below(procs, top):
    """A process's children, theirs, and so on."""
    children, found, stack = {}, set(), [top]
    for pid, (parent, _) in procs.items():
        children.setdefault(parent, []).append(pid)
    while stack:
        for c in children.get(stack.pop(), []):
            if c not in found:
                found.add(c)
                stack.append(c)
    return found


def exe_of(cmd):
    return cmd[0].replace("\\", "/").rsplit("/", 1)[-1] if cmd and cmd[0] else ""


def steam_game(procs):
    """(id, pids) of the game Steam is running, or None. Steam starts every game through "reaper SteamLaunch AppId=..."."""
    for pid, (_, cmd) in sorted(procs.items()):
        if "SteamLaunch" in cmd[1:3]:
            m = next((m for m in (re.fullmatch(r"AppId=(\d+)", c) for c in cmd[1:6]) if m), None)
            if m:
                return m.group(1), below(procs, pid)
    return None


class Games:
    """The game being played: one Steam started, a Windows game run by Wine or Proton, or a program listed in Games."""

    def __init__(self, config, audio, steam_name):
        self.config, self.audio, self.steam_name = config, audio, steam_name
        self.current = None       # name, exe, volume (None before it makes a sound), muted
        self.steam = None         # the id of the Steam game being played
        self.streams = []
        self.gate = threading.RLock()

    def poll(self):
        """True when what the deck shows has changed."""
        procs = processes()
        found = steam_game(procs)
        game, listed = None, {n.lower() for n in self.config["Games"]}
        no = NOT_GAMES | {n.lower() for n in self.config["NotGames"]}
        if found:
            exes = [exe_of(procs[p][1]) for p in found[1]]
            game = {"name": self.steam_name(found[0]) or "Game", "pids": found[1],
                    "exe": next((e for e in exes if e.lower().endswith(".exe") and e.lower()[:-4] not in no), exes[-1] if exes else "")}
        else:
            for pid, (_, cmd) in sorted(procs.items()):
                exe = exe_of(cmd)
                name = re.sub(r"\.exe$", "", exe, flags=re.I)
                wine = exe.lower().endswith(".exe") and not re.match(r"c:[\\/]windows[\\/]", cmd[0], re.I) and not cmd[0].startswith("/mnt")
                if name.lower() in listed or (wine and name.lower() not in no):
                    game = {"name": name, "exe": exe, "pids": {pid} | below(procs, pid)}
                    break
        with self.gate:
            before = self.current
            self.steam = found[0] if found else None
            if game:
                self.streams = self.audio.of(game.pop("pids"), {re.sub(r"\.exe$", "", game["exe"].lower())})
                s = self.streams[0] if self.streams else None
                game.update(volume=s["volume"] if s else None, muted=s["muted"] if s else False)
            self.current = game
            return game != before

    def apply(self, action):
        with self.gate:
            if self.current and self.current["volume"] is not None and is_volume(action):
                self.audio._change(self.streams, self.current, action)


def close_game(force):
    """Asks the Steam game's programs to stop, or makes them. Returns the pids of those it reached."""
    found, sent = steam_game(processes()), set()
    for pid in found[1] if found else ():
        try:
            os.kill(pid, signal.SIGKILL if force else signal.SIGTERM)
            sent.add(pid)
        except OSError:
            pass
    return sent


def game_has(pids):
    """Is any of these still one of the Steam game's programs?"""
    found = steam_game(processes()) if pids else None
    return bool(found and found[1] & pids)


def running(name):
    """Is a program with this name running? It may be typed with its folder or .exe."""
    bare = lambda s: re.sub(r"\.exe$", "", re.split(r"[/\\]", s.strip().strip('"'))[-1].lower())
    name = bare(name)
    if not name:
        return False
    for pid in filter(str.isdigit, os.listdir("/proc")):
        try:
            with open("/proc/%s/comm" % pid) as f:
                comm = f.read().strip().lower()
            # comm stops at 15 letters, and is a script's interpreter for some.
            if comm == name:
                return True
            with open("/proc/%s/cmdline" % pid, "rb") as f:
                if name in [bare(a) for a in f.read().decode(errors="replace").split("\0")[:2] if a]:
                    return True
        except OSError:
            pass   # it has just closed
    return False


def open_apps():
    """The names of all programs running now. Unlike on Windows, one that only has an icon by the clock counts, as Wayland will not say which have windows."""
    names = set()
    for pid in filter(str.isdigit, os.listdir("/proc")):
        try:
            with open("/proc/%s/comm" % pid) as f:
                names.add(f.read().strip().lower())
            with open("/proc/%s/cmdline" % pid, "rb") as f:
                names.update(re.split(r"[/\\]", a)[-1].lower() for a in f.read().decode(errors="replace").split("\0")[:2] if a)
        except OSError:
            pass   # it has just closed
    return names


def front_app():
    """The program of the window in front, or None where the desktop will not say.

    Sway, Hyprland and X11 do. GNOME and KDE on Wayland only do for X11 apps, which most games are."""
    try:
        if os.environ.get("HYPRLAND_INSTANCE_SIGNATURE"):
            m = re.search(r'"pid":\s*(\d+)', _run("hyprctl", "activewindow", "-j"))
        elif os.environ.get("SWAYSOCK"):
            tree = _run("swaymsg", "-t", "get_tree", "-r")
            m = next((re.search(r'"pid":\s*(\d+)', tree[f.end():]) for f in re.finditer(r'"focused":\s*true', tree)), None)
        elif os.environ.get("DISPLAY") and shutil.which("xprop"):
            w = re.search(r"# (0x[0-9a-f]+)", _run("xprop", "-root", "_NET_ACTIVE_WINDOW"))
            if not w or int(w.group(1), 16) == 0:
                return None
            m = re.search(r"= (\d+)", _run("xprop", "-id", w.group(1), "_NET_WM_PID"))
        else:
            return None
        if not m:
            return None
        with open("/proc/%s/cmdline" % m.group(1), "rb") as f:
            cmd = f.read().decode("utf-8", "replace").split("\0")
        name = exe_of(cmd)
        # A script is known by its own name rather than python's.
        return exe_of(cmd[1:]) if re.match(r"python|node$|perl$|bash$|sh$", name) and len(cmd) > 1 and cmd[1][:1] != "-" and cmd[1] else name
    except (OSError, subprocess.SubprocessError):
        return None


# ---- Windows, for sending a reply. An id is only good for these. ----

def _sway(node):
    yield node
    for part in ("nodes", "floating_nodes"):
        for n in node.get(part) or []:
            yield from _sway(n)


def _windows():
    """(id, the app's name in small letters, whether it is in front) for each window, as far as the desktop says."""
    if os.environ.get("HYPRLAND_INSTANCE_SIGNATURE"):
        front = json.loads(_run("hyprctl", "activewindow", "-j") or "{}").get("address")
        for w in json.loads(_run("hyprctl", "clients", "-j") or "[]"):
            yield w["address"], (w.get("class") or "").lower(), w["address"] == front
    elif os.environ.get("SWAYSOCK"):
        for n in _sway(json.loads(_run("swaymsg", "-t", "get_tree", "-r"))):
            name = n.get("app_id") or (n.get("window_properties") or {}).get("class")
            if name:
                yield n["id"], name.lower(), bool(n.get("focused"))
    elif os.environ.get("DISPLAY") and shutil.which("xprop"):
        found = _run("xprop", "-root", "_NET_CLIENT_LIST", "_NET_ACTIVE_WINDOW")
        front = re.search(r"_NET_ACTIVE_WINDOW.*# (0x[0-9a-f]+)", found)
        for w in re.findall(r"0x[0-9a-f]+", found.split("_NET_ACTIVE_WINDOW")[0]):
            name = re.search(r'= "([^"]*)"', _run("xprop", "-id", w, "WM_CLASS"))
            yield int(w, 16), name.group(1).lower() if name else "", bool(front) and int(front.group(1), 16) == int(w, 16)


def _find(test):
    try:
        return next((w for w, name, front in _windows() if test(name, front)), None)
    except (OSError, ValueError, KeyError, subprocess.SubprocessError) as e:
        log("windows: %s" % e)
        return None


def front_window():
    return _find(lambda name, front: front)


def find_window(*names):
    return _find(lambda name, front: name.startswith(names))


def bring(window):
    """Brings a window to the front. True once it is."""
    try:
        if os.environ.get("HYPRLAND_INSTANCE_SIGNATURE"):
            _run("hyprctl", "dispatch", "focuswindow", "address:%s" % window)
        elif os.environ.get("SWAYSOCK"):
            _run("swaymsg", "[con_id=%s] focus" % window)
        else:
            _x_activate(window)
    except (OSError, subprocess.SubprocessError) as e:
        log("windows: %s" % e)
        return False
    end = time.monotonic() + 1.5
    while time.monotonic() < end:
        if front_window() == window:
            return True
        time.sleep(0.05)
    return False


def _x_activate(window):
    x_ask(window, ("_NET_ACTIVE_WINDOW", [2]))      # from a taskbar or the like, which window managers obey


def x_ask(window, *messages):
    """Asks the window manager for things, as a taskbar does. Each is its name and numbers, or names that stand for numbers."""
    class Message(ctypes.Structure):
        _fields_ = [("type", ctypes.c_int), ("serial", ctypes.c_ulong), ("send_event", ctypes.c_int), ("display", ctypes.c_void_p), ("window", ctypes.c_ulong),
                    ("message_type", ctypes.c_ulong), ("format", ctypes.c_int), ("data", ctypes.c_long * 5), ("room", ctypes.c_long * 24)]
    x = ctypes.CDLL("libX11.so.6")
    x.XOpenDisplay.restype, x.XOpenDisplay.argtypes = ctypes.c_void_p, [ctypes.c_char_p]
    x.XDefaultRootWindow.restype, x.XDefaultRootWindow.argtypes = ctypes.c_ulong, [ctypes.c_void_p]
    x.XInternAtom.restype, x.XInternAtom.argtypes = ctypes.c_ulong, [ctypes.c_void_p, ctypes.c_char_p, ctypes.c_int]
    x.XSendEvent.argtypes = [ctypes.c_void_p, ctypes.c_ulong, ctypes.c_int, ctypes.c_long, ctypes.c_void_p]
    x.XCloseDisplay.argtypes = [ctypes.c_void_p]
    d = x.XOpenDisplay(None)
    if not d:
        raise OSError("no X display")
    try:
        for name, data in messages:
            m = Message(type=33, send_event=1, window=window, message_type=x.XInternAtom(d, name.encode(), 0), format=32)     # 33: ClientMessage
            for i, n in enumerate(data):
                m.data[i] = x.XInternAtom(d, n.encode(), 0) if isinstance(n, str) else n
            x.XSendEvent(d, x.XDefaultRootWindow(d), 0, 1 << 20 | 1 << 19, ctypes.byref(m))     # SubstructureRedirect and SubstructureNotify
    finally:
        x.XCloseDisplay(d)          # which sends it first


def _run(*cmd):
    return subprocess.run(cmd, capture_output=True, text=True, timeout=2).stdout


# ---- Doing things ----

def launch(cmd, cwd=None):
    subprocess.Popen(cmd, cwd=cwd, start_new_session=True, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


def open_it(arg):
    """Opens an app (org.gnome.Calculator.desktop), a file, folder or address, or runs a command with its options."""
    arg = arg.strip()
    if not arg:
        return None
    target, options = tiles.split_open(arg)
    if re.fullmatch(r"[^/\s]+\.desktop", target):
        from gi.repository import Gio
        try:
            app = Gio.DesktopAppInfo.new(target)
        except TypeError:
            return "No such app"
        app.launch([], None)
        return None
    path = os.path.expanduser(os.path.expandvars(target))
    if os.path.isabs(path) and os.path.exists(path):
        if os.path.isfile(path) and os.access(path, os.X_OK):
            launch([path] + shlex.split(options), os.path.dirname(path))
        else:
            launch(["xdg-open", path])
        return None
    if re.match(r"[a-z][a-z0-9+.-]*:", target, re.I) and not options:
        launch(["xdg-open", target])
        return None
    try:
        words = shlex.split(arg)
    except ValueError:
        return "Check the quotes"
    if words and shutil.which(words[0]):
        launch(words)
        return None
    return "Not found"


def screenshot_folder():
    from gi.repository import GLib
    return os.path.join(GLib.get_user_special_dir(GLib.UserDirectory.DIRECTORY_PICTURES) or os.path.expanduser("~"), "Screenshots")


def screenshot(choose):
    """Through the desktop's own screenshot service, so it works on Wayland. The first time, the desktop asks for permission."""
    from gi.repository import Gio, GLib
    context = GLib.MainContext.new()
    context.push_thread_default()
    try:
        address = Gio.dbus_address_get_for_bus_sync(Gio.BusType.SESSION, None)
        bus = Gio.DBusConnection.new_for_address_sync(address, Gio.DBusConnectionFlags.AUTHENTICATION_CLIENT | Gio.DBusConnectionFlags.MESSAGE_BUS_CONNECTION, None, None)
        token = "hobodeck%d" % time.monotonic_ns()
        path = "/org/freedesktop/portal/desktop/request/%s/%s" % (bus.get_unique_name()[1:].replace(".", "_"), token)
        got = []
        bus.signal_subscribe("org.freedesktop.portal.Desktop", "org.freedesktop.portal.Request", "Response", path, None, Gio.DBusSignalFlags.NONE,
                             lambda *a: got.append(a[5].unpack()))
        bus.call_sync("org.freedesktop.portal.Desktop", "/org/freedesktop/portal/desktop", "org.freedesktop.portal.Screenshot", "Screenshot",
                      GLib.Variant("(sa{sv})", ("", {"handle_token": GLib.Variant("s", token), "interactive": GLib.Variant("b", choose)})),
                      None, Gio.DBusCallFlags.NONE, 10000, None)
        end = time.monotonic() + (300 if choose else 60)
        while not got and time.monotonic() < end:
            if not context.iteration(False):
                time.sleep(0.02)
        bus.close_sync(None)
    except GLib.Error as e:
        log("screenshot: %s" % e.message)
        return "Not available"
    finally:
        context.pop_thread_default()
    if not got or got[0][0] != 0:
        return None if choose or (got and got[0][0] == 1) else "Failed"
    taken = GLib.filename_from_uri(got[0][1]["uri"])[0]
    folder = screenshot_folder()
    os.makedirs(folder, exist_ok=True)
    if os.path.dirname(taken) != folder:
        shutil.move(taken, os.path.join(folder, time.strftime("HoboDeck %Y-%m-%d %H-%M-%S.png")))
    return "Saved"
