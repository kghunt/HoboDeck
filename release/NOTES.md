**Your deck can use Wi-Fi, so it only needs a USB charger.**

**On Windows**

- **Set it up once, over USB:** open **Settings**, click **Set up...** beside **Wi-Fi**, pick your network and type its password. Then plug the deck into any USB charger.
- Tiles, pictures and firmware updates work as they do over the cable. Plug the deck back into the PC and it uses the cable again.
- **A symbol in the deck's top bar** shows that it is on Wi-Fi and how strong the signal is.
- **The link is encrypted,** with a key that is only ever sent down the cable.
- The deck can only use **2.4 GHz** networks, and the PC must be on the same home network. A deck works over Wi-Fi with one PC.
- The deck keeps your Wi-Fi password unencrypted. Click **Turn off** before you give a deck away, and it forgets the network.

**This needs firmware 20 on the deck.** HoboDeck offers it once it has updated itself: click the notification with the deck plugged in. There are no buttons to press from firmware 13 onwards.

Wi-Fi is new and has had only a short trial on one deck and one network. If yours drops out or will not come back, please [say](https://github.com/kghunt/HoboDeck/issues). The cable works as before.

**On Linux**

- The app does not have Wi-Fi yet. It works with firmware 20 over the cable, and nothing else has changed.

**To update on Windows:** HoboDeck v1.7 and later offer this update themselves. Coming from v1.24 or earlier, it also downloads its new `.dll` files from this page the first time it starts, and restarts once. You can also open `HoboDeck-Setup.msi`, which needs no admin rights and brings your settings over.

**To update on Linux:** install the newer package below.

- **Ubuntu 24.04, Debian 12, Linux Mint 22 or later:** the `.deb`
- **Fedora and openSUSE Tumbleweed:** the `.rpm`
- **Arch and Manjaro:** the `.pkg.tar.zst`

[HoboDeck on Linux](https://github.com/kghunt/HoboDeck/blob/main/linux/README.md) has the install commands and what differs from Windows.

**Prefer not to install?** Unzip `HoboDeck.zip` into a folder of its own, keep the files together and run `HoboDeck.exe`.

The Windows version needs 64-bit Windows 10 or 11. The Discord page and tiles need the Discord desktop app. HoboDeck is not signed, so Windows may warn about an unknown publisher. `THIRD-PARTY-NOTICES.txt` lists the licences of the libraries.
