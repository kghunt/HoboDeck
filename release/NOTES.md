**Cycle your second monitor from the deck.** A new tile for both Windows and Linux.

- **[Second screen](https://github.com/kghunt/HoboDeck/blob/main/README.md#second-screen)** steps through a list on another monitor, one thing for each tap: apps such as Discord, a picture of your controls, a web page. Your game keeps the focus.
- **Add an open app...** and **Add a file...** fill in the list for you, and each thing can have a name of its own for the tile to show.
- It works under **When held** and **Double tap** too, on any tile. A line that says `back` goes the other way.
- An app that is not open yet is opened first, which can take the focus for a moment before the game gets it back.

**On Linux,** pictures are for every desktop. Apps and web pages need X11, Hyprland or Sway, as GNOME and KDE on Wayland do not let one program move another's windows. This part has only been tested against simulated desktops, so please [say how it goes](https://github.com/kghunt/HoboDeck/issues).

**No new firmware** if your deck has firmware 25, which came with v1.39. HoboDeck offers it to older decks.

**To update on Windows:** HoboDeck v1.7 and later offer this update themselves. Coming from v1.24 or earlier, it also downloads its new `.dll` files from this page the first time it starts, and restarts once. You can also open `HoboDeck-Setup.msi`, which needs no admin rights and brings your settings over.

**To update on Linux:** install the newer package below.

- **Ubuntu 24.04, Debian 12, Linux Mint 22 or later:** the `.deb`
- **Fedora and openSUSE Tumbleweed:** the `.rpm`
- **Arch and Manjaro:** the `.pkg.tar.zst`

[HoboDeck on Linux](https://github.com/kghunt/HoboDeck/blob/main/linux/README.md) has the install commands and what differs from Windows.

**Prefer not to install?** Unzip `HoboDeck.zip` into a folder of its own, keep the files together and run `HoboDeck.exe`.

The Windows version needs 64-bit Windows 10 or 11. The Discord page and tiles need the Discord desktop app. HoboDeck is not signed, so Windows may warn about an unknown publisher. `THIRD-PARTY-NOTICES.txt` lists the licences of the libraries.
