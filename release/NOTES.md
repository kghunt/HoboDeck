**Your deck can stay useful while the PC is off.** On both Windows and Linux.

- **[With the PC off](https://github.com/kghunt/HoboDeck/blob/main/README.md#with-the-pc-off)**, on the Settings tab: show a large clock and the date, or one of your pages with the tiles that the deck can run by itself. It is off until you choose something.
- **These tiles work without the PC:** clock, date, WLED and Elgato Key Lights with their brightness controls, and simple `http://` webhooks, such as Home Assistant's own.
- **These do not:** Hue and Govee lights, normal Home Assistant tiles, and webhooks that use `https` or headers. No passwords or tokens for them are put on the deck.
- The deck needs power of its own, such as a USB charger, and lights and webhooks need it to be set up for Wi-Fi. It takes up to half a minute to change over.
- The page, with its lights' and webhooks' addresses, is kept on the deck unencrypted. Choose **Screen off** before you give the deck away.
- Renaming a page on Windows now also updates decks that start on it.

The clock has been used on a real deck. Pages, lights and webhooks with the PC off have not been tried on one yet, so please [say](https://github.com/kghunt/HoboDeck/issues) if one does not work.

**New firmware: 25.** HoboDeck offers it when your deck connects. Everything else works without it.

**To update on Windows:** HoboDeck v1.7 and later offer this update themselves. Coming from v1.24 or earlier, it also downloads its new `.dll` files from this page the first time it starts, and restarts once. You can also open `HoboDeck-Setup.msi`, which needs no admin rights and brings your settings over.

**To update on Linux:** install the newer package below.

- **Ubuntu 24.04, Debian 12, Linux Mint 22 or later:** the `.deb`
- **Fedora and openSUSE Tumbleweed:** the `.rpm`
- **Arch and Manjaro:** the `.pkg.tar.zst`

[HoboDeck on Linux](https://github.com/kghunt/HoboDeck/blob/main/linux/README.md) has the install commands and what differs from Windows.

**Prefer not to install?** Unzip `HoboDeck.zip` into a folder of its own, keep the files together and run `HoboDeck.exe`.

The Windows version needs 64-bit Windows 10 or 11. The Discord page and tiles need the Discord desktop app. HoboDeck is not signed, so Windows may warn about an unknown publisher. `THIRD-PARTY-NOTICES.txt` lists the licences of the libraries.
