**Pages that fill themselves, and a Discord page you can change.** For both Windows and Linux.

- **[Live pages](https://github.com/kghunt/HoboDeck/blob/main/README.md#live-pages)** show a list that changes, a tile for each thing in it. Under a page's squares, set **Fill empty squares**. Tiles of your own keep their squares, and **More** turns to the rest.
  - **qBittorrent downloads,** with progress, speed and time left. Tap one to stop or start it. It needs the new [qBittorrent tile pack](https://github.com/kghunt/HoboDeck/tree/main/packs) and qBittorrent 5 with its Web UI turned on.
  - **Claude Code sessions** on your PC: which need you, which are ready, and how far the others have got.
  - **Your own:** scripts can fill a page with `--page`, and [tile packs](https://github.com/kghunt/HoboDeck/blob/main/docs/tile-packs.md#lists) can now have lists and log in to things.
- **[The Discord page](https://github.com/kghunt/HoboDeck/blob/main/README.md#the-discord-page)** is now in the list with your other pages. Move it, hide it, and choose whether it has the mic, whisper, game and music tiles. The last square is yours, for any tile or a submenu.
- **New Discord tiles:** stream, camera, deafen and leave call. **Stream** shares the game you are playing, or opens Discord's chooser if there is none.

**New, and not fully tested:** the stream and camera tiles use parts of Discord that it does not document. Sharing a game straight away and the camera tile have not been tried in a real call yet. The Linux window's new settings have only been tested against a simulated one. Please [say how it goes](https://github.com/kghunt/HoboDeck/issues).

**If you already use Discord with HoboDeck,** open **Connections > Discord setup...** and click **Connect** once more, so that Discord allows the new tiles.

**No new firmware** if your deck has firmware 25, which came with v1.39. HoboDeck offers it to older decks.

**To update on Windows:** HoboDeck v1.7 and later offer this update themselves. Coming from v1.24 or earlier, it also downloads its new `.dll` files from this page the first time it starts, and restarts once. You can also open `HoboDeck-Setup.msi`, which needs no admin rights and brings your settings over.

**To update on Linux:** install the newer package below.

- **Ubuntu 24.04, Debian 12, Linux Mint 22 or later:** the `.deb`
- **Fedora and openSUSE Tumbleweed:** the `.rpm`
- **Arch and Manjaro:** the `.pkg.tar.zst`

[HoboDeck on Linux](https://github.com/kghunt/HoboDeck/blob/main/linux/README.md) has the install commands and what differs from Windows.

**Prefer not to install?** Unzip `HoboDeck.zip` into a folder of its own, keep the files together and run `HoboDeck.exe`.

The Windows version needs 64-bit Windows 10 or 11. The Discord page and tiles need the Discord desktop app. HoboDeck is not signed, so Windows may warn about an unknown publisher. `THIRD-PARTY-NOTICES.txt` lists the licences of the libraries.
