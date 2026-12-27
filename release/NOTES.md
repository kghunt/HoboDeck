**See how your 3D print is getting on.** On both Windows and Linux.

- **[Prusa printers](https://github.com/kghunt/HoboDeck/blob/main/README.md#prusa-printers):** a ready-made page with the print's progress, end time, time so far, temperatures and file name. It comes up by itself with PrusaSlicer. Add it with **Open... > Ready-made pages... > Prusa printer**, then type in the printer's address and PrusaLink password.
- It reads the printer over your own network with PrusaLink, on printers such as the MK4, MINI, XL and CORE One. It does not use Prusa Connect, and it only shows things: it cannot start, pause or stop a print.
- **[Tile packs](https://github.com/kghunt/HoboDeck/blob/main/docs/tile-packs.md)** can now show how long something will take, the time it will end, and different words when there is nothing to show. Tiles that need the same answer now ask for it once between them.
- **Ready-made pages** can now offer the tile pack they need when you add them.

The page has been used with a real printer on Windows, but not with every model. If yours does not work, please [say so](https://github.com/kghunt/HoboDeck/issues) and which model it is.

**No new firmware** if your deck has firmware 24, which came with v1.35. HoboDeck offers it to older decks.

**To update on Windows:** HoboDeck v1.7 and later offer this update themselves. Coming from v1.24 or earlier, it also downloads its new `.dll` files from this page the first time it starts, and restarts once. You can also open `HoboDeck-Setup.msi`, which needs no admin rights and brings your settings over.

**To update on Linux:** install the newer package below.

- **Ubuntu 24.04, Debian 12, Linux Mint 22 or later:** the `.deb`
- **Fedora and openSUSE Tumbleweed:** the `.rpm`
- **Arch and Manjaro:** the `.pkg.tar.zst`

[HoboDeck on Linux](https://github.com/kghunt/HoboDeck/blob/main/linux/README.md) has the install commands and what differs from Windows.

**Prefer not to install?** Unzip `HoboDeck.zip` into a folder of its own, keep the files together and run `HoboDeck.exe`.

The Windows version needs 64-bit Windows 10 or 11. The Discord page and tiles need the Discord desktop app. HoboDeck is not signed, so Windows may warn about an unknown publisher. `THIRD-PARTY-NOTICES.txt` lists the licences of the libraries.
