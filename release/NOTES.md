**A Windows installer, and a tidier window.**

**On Windows**

- **Installer:** open `HoboDeck-Setup.msi`. It needs no admin rights, adds HoboDeck to the Start menu, and can be removed in Windows' **Settings > Apps**. If you have an unzipped HoboDeck that starts with Windows, it offers to bring your tiles, settings and connections over.
- **A clearer window:** the pages are listed down the left of the **Tiles** tab, and only the settings a tile uses are shown. **Settings**, **Call audio** and **Connections** are grouped to match, with on/off switches.
- **Opening HoboDeck again** shows the window of the one already running.
- The libraries for CPU temperature and fans are now separate `.dll` files beside `HoboDeck.exe`.

**On Linux**

- HoboDeck tells you when a new version is out.

**On both**

- **Mute icons follow their state:** sound, microphone, Discord mic and OBS mute tiles are crossed out only while muted.

**No new firmware** if your deck already has 17, which came with v1.19.

**To update on Windows:** HoboDeck v1.7 and later offer this update themselves. The first time it starts, it downloads the new `.dll` files from this page and restarts once. If you would rather have the installed version, open the installer instead: exit the old HoboDeck when it asks.

**To update on Linux:** install the newer package below.

- **Ubuntu 24.04, Debian 12, Linux Mint 22 or later:** the `.deb`
- **Fedora and openSUSE Tumbleweed:** the `.rpm`
- **Arch and Manjaro:** the `.pkg.tar.zst`

[HoboDeck on Linux](https://github.com/kghunt/HoboDeck/blob/main/linux/README.md) has the install commands and what differs from Windows.

**Prefer not to install?** Unzip `HoboDeck.zip` into a folder of its own, keep the files together and run `HoboDeck.exe`.

The Windows version needs 64-bit Windows 10 or 11. The Discord page and tiles need the Discord desktop app. HoboDeck is not signed, so Windows may warn about an unknown publisher. `THIRD-PARTY-NOTICES.txt` lists the licences of the libraries.
