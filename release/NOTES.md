**Stream health, lights, and tile packs you can add from a GitHub link.**

**On Windows**

- **Hold and double tap show what they did.** The tile turns into that action for a moment, with its name, icon and result, so you no longer have to remember what you set.
- **Stream health:** says whether your OBS stream or recording is losing frames, and whether it is your internet, the encoder or the graphics card. It can also show dropped frames, upload speed, frame rate or free disk space.
- **Lights:** switch and dim Philips Hue, Elgato Key Light, WLED and Govee lights. Find them once with **Connections > Lights setup...**.
- **Tile packs:** add tiles other people have made by pasting a GitHub link. You see what a pack connects to before you add it. Packs have no code in them: they cannot run programs, press keys or read your files. Two to start with are for [GitHub](https://github.com/kghunt/HoboDeck/tree/main/packs/github) and [Minecraft servers](https://github.com/kghunt/HoboDeck/tree/main/packs/minecraft), and you can [make your own](https://github.com/kghunt/HoboDeck/blob/main/docs/tile-packs.md).
- Searching the **Help** tab finds the right page more often.

The deck needs no new firmware for any of this.

Lights have only been tested with simulated ones, and stream health has not been seen during a live stream yet. If something does not work for you, please [say so](https://github.com/kghunt/HoboDeck/issues), with the make of light.

**On Linux**

- Nothing has changed in this version. The new tiles are only on Windows for now.

**To update on Windows:** HoboDeck v1.7 and later offer this update themselves. Coming from v1.24 or earlier, it also downloads its new `.dll` files from this page the first time it starts, and restarts once. You can also open `HoboDeck-Setup.msi`, which needs no admin rights and brings your settings over.

**To update on Linux:** install the newer package below.

- **Ubuntu 24.04, Debian 12, Linux Mint 22 or later:** the `.deb`
- **Fedora and openSUSE Tumbleweed:** the `.rpm`
- **Arch and Manjaro:** the `.pkg.tar.zst`

[HoboDeck on Linux](https://github.com/kghunt/HoboDeck/blob/main/linux/README.md) has the install commands and what differs from Windows.

**Prefer not to install?** Unzip `HoboDeck.zip` into a folder of its own, keep the files together and run `HoboDeck.exe`.

The Windows version needs 64-bit Windows 10 or 11. The Discord page and tiles need the Discord desktop app. HoboDeck is not signed, so Windows may warn about an unknown publisher. `THIRD-PARTY-NOTICES.txt` lists the licences of the libraries.
