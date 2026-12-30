"""Settings, in ~/.config/hobodeck/hobodeck.json, with the same names as the Windows app's. Passwords and tokens go
in the desktop's keyring; where there is none, in a file only this user can read."""
import base64
import binascii
import copy
import json
import os
import threading

from . import alerts, lights, tiles
from .util import CONFIG_DIR, log

SCREEN = {"Rotation": 1, "Brightness": 100, "Gamma": 0, "VolumeStyle": 0, "Invert": True, "Name": "", "Start": "", "FollowApps": True, "Offline": "", "OfflineStay": True, "Profile": "", "WifiAddress": ""}
DEFAULTS = {
    "ClientId": "", "Volumes": {}, "Games": [], "NotGames": [], "Screens": {}, "SoundOutput": "", "SoundAlso": "",
    "CallOn": False, "CallMic": "", "CallMicLevel": 100, "CallSoundLevel": 100, "CallMicMuted": False, "CallSoundsMuted": False,
    "WhisperVolume": 10, "ObsHost": "127.0.0.1:4455", "HaHost": "", "TwitchId": "", "Profiles": [], "Pages": [], "Alerts": [], "Secrets": [], "UpdateTold": "",
    "LightBoxes": [], "Packs": [], "EpicPlayed": [], "ScriptsOn": False,
}


class Secrets:
    """discord, discord-access, discord-refresh, obs, ha, twitch-access, twitch-refresh, calendar and scripts; and light-, pack- and wifi- with the id
    of what they are for."""

    def __init__(self, folder):
        self.path = os.path.join(folder, "secrets.json")
        self.cache = {}
        self.keyring = None
        if os.environ.get("HOBODECK_NO_KEYRING"):
            return
        try:
            import gi
            gi.require_version("Secret", "1")
            from gi.repository import Secret
            self.keyring = Secret
            self.schema = Secret.Schema.new("io.github.kghunt.HoboDeck", Secret.SchemaFlags.NONE, {"name": Secret.SchemaAttributeType.STRING})
        except (ImportError, ValueError):
            pass

    def _file(self):
        try:
            with open(self.path, encoding="utf-8") as f:
                return json.load(f)
        except (OSError, ValueError):
            return {}

    def get(self, name):
        if name not in self.cache:
            value = self._file().get(name)
            if value is None and self.keyring:
                try:
                    value = self.keyring.password_lookup_sync(self.schema, {"name": name}, None)
                except Exception as e:
                    log("keyring: %s" % e)
                    return ""   # perhaps only locked, so ask again next time
            self.cache[name] = value or ""
        return self.cache[name]

    def set(self, name, value):
        self.cache[name] = value or ""
        kept = False
        if self.keyring:
            try:
                if value:
                    kept = self.keyring.password_store_sync(self.schema, {"name": name}, None, "HoboDeck " + name, value, None)
                else:
                    self.keyring.password_clear_sync(self.schema, {"name": name}, None)
            except Exception as e:
                log("keyring: %s" % e)
        all_ = self._file()
        if (all_.pop(name, None) is None and not value) or (kept and not os.path.exists(self.path)):
            return
        if value and not kept:
            all_[name] = value
        write_private(self.path, all_)


def write_private(path, data):
    """Written whole or not at all, and only for this user to read."""
    os.makedirs(os.path.dirname(path), mode=0o700, exist_ok=True)
    fresh = path + ".new"
    with open(os.open(fresh, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600), "w", encoding="utf-8") as f:
        json.dump(data, f, indent=1)
        f.flush()
        os.fsync(f.fileno())
    os.replace(fresh, path)


class Config:
    def __init__(self, folder=CONFIG_DIR):
        self.path = os.path.join(folder, "hobodeck.json")
        self.gate = threading.RLock()
        self.saving = None
        self.secrets = Secrets(folder)
        self.is_new = not os.path.exists(self.path)
        self.d = copy.deepcopy(DEFAULTS)
        if not self.is_new:
            try:
                with open(self.path, encoding="utf-8") as f:
                    got = json.load(f)
                for k, v in DEFAULTS.items():
                    if isinstance(got.get(k), type(v)):
                        self.d[k] = got[k]
            except (OSError, ValueError, AttributeError) as e:
                # Never write over settings that could not be read.
                log("settings: %s" % e)
                os.replace(self.path, self.path + ".unreadable")
        d = self.d
        d["Pages"] = [tiles.normalise_page(p) for p in d["Pages"]]
        d["LightBoxes"] = [b for b in map(lights.normalise, d["LightBoxes"]) if b]
        d["Packs"] = [p for p in d["Packs"] if isinstance(p, dict) and all(isinstance(p.get(k), str) for k in ("Id", "Source", "Json"))]
        d["EpicPlayed"] = [i for i in d["EpicPlayed"] if isinstance(i, str)]
        d["Alerts"] = [r for r in map(alerts.normalise, d["Alerts"]) if r]
        d["Profiles"] = [{"Name": p["Name"], "Discord": p.get("Discord", True) is True} for p in d["Profiles"] if isinstance(p, dict) and p.get("Name")]
        d["Screens"] = {k: {**SCREEN, **{n: v for n, v in s.items() if type(v) is type(SCREEN.get(n))}} for k, s in d["Screens"].items() if isinstance(s, dict)}
        if not d["Profiles"]:
            d["Profiles"] = [{"Name": "Default", "Discord": True}]
        names = [p["Name"] for p in d["Profiles"]]
        for p in d["Pages"]:
            if p["Profile"] not in names:
                p["Profile"] = names[0]
        self.add_discord_pages()
        if not any(not p["Hidden"] and (d["ClientId"] or not p["Discord"]) for p in d["Pages"]):
            self.set_pages(names[0], [tiles.starter_page()])

    def __getitem__(self, name):
        with self.gate:
            return self.d[name]

    def set(self, **values):
        with self.gate:
            self.d.update(values)
            if "ClientId" in values:
                self.add_discord_pages()
            self.save()

    # ---- Saving. Sliders change things many times a second, so the file is written once they pause. ----

    def save(self):
        with self.gate:
            if self.saving:
                self.saving.cancel()
            self.saving = threading.Timer(0.4, self.flush)
            self.saving.daemon = True
            self.saving.start()

    def flush(self):
        with self.gate:
            if self.saving:
                self.saving.cancel()
                self.saving = None
            try:
                write_private(self.path, self.d)
            except OSError as e:
                log("settings not saved: %s" % e)

    # ---- Secrets ----

    def secret(self, name):
        return self.secrets.get(name) if self.has(name) else ""

    def has(self, name):
        return name in self["Secrets"]

    def set_secret(self, name, value):
        self.secrets.set(name, value)
        with self.gate:
            self.set(Secrets=sorted(set(self.d["Secrets"]) - {name} | ({name} if value else set())))

    # ---- Pages. The list is replaced, never changed in place, so readers can keep the one they got. ----

    @property
    def discord_ready(self):
        return bool(self["ClientId"])

    def add_discord_pages(self):
        """Once Discord is set up every deck has a page for it, first in its list until it is moved."""
        with self.gate:
            for p in self.d["Profiles"] if self.d["ClientId"] else ():
                if not any(x["Discord"] and x["Profile"] == p["Name"] for x in self.d["Pages"]):
                    self.set_pages(p["Name"], [{**tiles.discord_page(), "Hidden": not p["Discord"]}] + self.pages_copy(p["Name"]))

    def _has(self, profile, page):
        return page["Profile"] == profile and (not page["Discord"] or bool(self.d["ClientId"]))

    def pages_copy(self, profile):
        with self.gate:
            return copy.deepcopy([p for p in self.d["Pages"] if self._has(profile, p)])

    def place_of(self, profile, page):
        """Where a profile's page is in the whole list, or None."""
        with self.gate:
            its = [i for i, p in enumerate(self.d["Pages"]) if self._has(profile, p)]
            return its[page] if page < len(its) else None

    def set_pages(self, profile, pages):
        """Pages keep their places in the whole list, as the tiles' ids on the deck are made from those. The Discord page stays
        whatever the list says, and there is never a second one."""
        with self.gate:
            fresh = [{**tiles.normalise_page(p), "Profile": profile} for p in pages]
            had = next((p for p in self.d["Pages"] if p["Discord"] and p["Profile"] == profile), None)
            its = next((p for p in fresh if p["Discord"]), None)
            fresh = [p for p in fresh if not p["Discord"] or p is its]
            if had and not its:
                its = had
                fresh.insert(0, had)
            if its:     # for versions from before there was such a page
                self._profile(profile)["Discord"] = not its["Hidden"]
            out = []
            for p in self.d["Pages"]:
                if p["Profile"] != profile:
                    out.append(p)
                elif fresh:
                    out.append(fresh.pop(0))
            self.set(Pages=out + fresh)

    def set_alerts(self, rules):
        """Like the pages, the list is replaced and never changed in place."""
        self.set(Alerts=[r for r in map(alerts.normalise, copy.deepcopy(rules)) if r])

    def send_page(self, page, deck):
        """Puts a copy of a page after another deck's own. Returns the name it has there. A Discord page is already there, so it
        only takes on this one's settings and square."""
        with self.gate:
            profile = self.profile_of(deck)
            if page["Discord"]:
                self.set_pages(profile, [{**page, "First": p["First"]} if p["Discord"] else p for p in self.pages_copy(profile)])
                return page["Name"]
            theirs = tiles.add_pages(self.pages_copy(profile), [copy.deepcopy(page)])
            self.set_pages(profile, theirs)
            return theirs[-1]["Name"]

    def _profile(self, name):
        return next((p for p in self.d["Profiles"] if p["Name"] == name), self.d["Profiles"][0])

    def profile_of(self, deck):
        with self.gate:
            return self._profile(self.screen(deck)["Profile"])["Name"]

    def pages_of(self, deck, always_discord=False):
        """What a deck can show: [(place in the whole list, page)...], without its Discord page if that is hidden."""
        with self.gate:
            name = self._profile(self.screen(deck)["Profile"])["Name"]
            its = [(i, p) for i, p in enumerate(self.d["Pages"]) if p["Profile"] == name
                   and (not p["Discord"] or always_discord or (self.discord_ready and not p["Hidden"]))]
            if always_discord and not any(p["Discord"] for _, p in its):
                its.insert(0, (len(self.d["Pages"]), tiles.discord_page()))    # only for show, so after everybody's and never saved
            return its

    def discord_in(self, profile):
        with self.gate:
            return self.discord_ready and any(p["Discord"] and not p["Hidden"] and p["Profile"] == profile for p in self.d["Pages"])

    def set_discord_in(self, profile, on):
        with self.gate:
            self._profile(profile)["Discord"] = on
            self.add_discord_pages()
            self.set(Pages=[{**p, "Hidden": not on} if p["Discord"] and p["Profile"] == profile else p for p in self.d["Pages"]])

    # ---- Decks ----

    def screen(self, deck):
        with self.gate:
            return dict(self.d["Screens"].get(deck) or SCREEN)

    def change_screen(self, deck, **values):
        with self.gate:
            if deck:
                self.d["Screens"][deck] = {**self.screen(deck), **values}
                self.save()

    def screen_line(self, deck):
        s = self.screen(deck)
        return "CFG\t%d\t%d\t%d\t%d\t%d" % (s["Rotation"], s["Invert"], s["Brightness"], s["Gamma"], s["VolumeStyle"])

    def use_deck(self, hello):
        """A deck has said hello: CYDDECK, firmware version, id, rotation, invert, brightness, gamma. Returns its id."""
        if len(hello) < 7 or not hello[2]:
            return None
        deck = hello[2]
        with self.gate:
            if deck not in self.d["Screens"]:
                s = dict(SCREEN)   # one not seen before keeps what it remembers itself
                try:
                    s.update(Rotation=int(hello[3]) & 3, Invert=hello[4] == "1", Brightness=min(100, max(5, int(hello[5]))), Gamma=int(hello[6]))
                except ValueError:
                    pass
                self.d["Screens"][deck] = s
            s = self.d["Screens"][deck]
            if not any(p["Name"] == s["Profile"] for p in self.d["Profiles"]):
                # The first deck has the pages already here, and any other starts with a copy of those.
                first = self.d["Profiles"][0]
                taken = any(o["Profile"] == first["Name"] for o in self.d["Screens"].values())
                s["Profile"] = deck if taken else first["Name"]
                if taken:
                    self.d["Profiles"].append({"Name": deck, "Discord": first["Discord"]})
                    self.set_pages(deck, self.pages_copy(first["Name"]))
                self.save()
            return deck

    # ---- Wi-Fi. The key is shared with the deck when it is set up; the network's password is never kept. ----

    def paired(self):
        """The decks set up for Wi-Fi with this PC: (id, where it was last, key)."""
        with self.gate:
            all_ = [(i, s.get("WifiAddress", "")) for i, s in self.d["Screens"].items() if self.has("wifi-" + i)]
        for i, address in all_:
            try:
                key = base64.b64decode(self.secret("wifi-" + i))
            except binascii.Error:
                continue
            if len(key) == 32:
                yield i, address, key

    def set_wifi(self, deck, key):
        """key: None when it is turned off."""
        self.set_secret("wifi-" + deck, base64.b64encode(key).decode() if key else "")
        self.change_screen(deck, WifiAddress="")

    def moved(self, deck, address):
        if self.has("wifi-" + deck) and self.screen(deck)["WifiAddress"] != address:
            self.change_screen(deck, WifiAddress=address)

    def save_volume(self, person, volume, only_if_saved=False):
        with self.gate:
            if not only_if_saved or person in self.d["Volumes"]:
                self.d["Volumes"][person] = volume
                self.save()
