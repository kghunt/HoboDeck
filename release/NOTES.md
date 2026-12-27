**Let your own scripts fill in tiles.** On both Windows and Linux.

- **[Tiles from scripts](https://github.com/kghunt/HoboDeck/blob/main/README.md#tiles-from-scripts):** choose **Filled in by a script** for a square, give it a name, and have your script run HoboDeck with `--tile`, that name and what to show. It can add a bar, a colour or light the tile up, and the tile can tell you when a script has gone quiet.
- **[Scripts on other devices](https://github.com/kghunt/HoboDeck/blob/main/README.md#scripts-on-other-devices):** Home Assistant, a Raspberry Pi or anything else on your network can fill in tiles and show alerts too. Turn it on under **Connections > Scripts setup...**, which also has the settings to copy into Home Assistant.
- That is off until you turn it on. Only devices on your own network that have the key can use it, and they can only show things: they cannot run programs, press keys or read anything. The key is not hidden from others on the network, so only use it on one you trust.

Tiles from a script on the same PC have been used on a real deck. Sending from other devices has only been tested from the same PC, not yet from Home Assistant itself. If something does not work, please [say so](https://github.com/kghunt/HoboDeck/issues).

**No new firmware** if your deck has firmware 24, which came with v1.35. HoboDeck offers it to older decks.

**To update on Windows:** HoboDeck v1.7 and later offer this update themselves. Coming from v1.24 or earlier, it also downloads its new `.dll` files from this page the first time it starts, and restarts once. You can also open `HoboDeck-Setup.msi`, which needs no admin rights and brings your settings over.

**To update on Linux:** install the newer package below.

- **Ubuntu 24.04, Debian 12, Linux Mint 22 or later:** the `.deb`
- **Fedora and openSUSE Tumbleweed:** the `.rpm`
- **Arch and Manjaro:** the `.pkg.tar.zst`

[HoboDeck on Linux](https://github.com/kghunt/HoboDeck/blob/main/linux/README.md) has the install commands and what differs from Windows.

**Prefer not to install?** Unzip `HoboDeck.zip` into a folder of its own, keep the files together and run `HoboDeck.exe`.

The Windows version needs 64-bit Windows 10 or 11. The Discord page and tiles need the Discord desktop app. HoboDeck is not signed, so Windows may warn about an unknown publisher. `THIRD-PARTY-NOTICES.txt` lists the licences of the libraries.
