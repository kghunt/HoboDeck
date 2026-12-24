**Cut the start and end off a sound.**

**On Windows**

- **Sound tiles show the shape of the sound,** with a handle at each end. Drag a handle inwards to cut that end, and click **Test** to hear it. The arrow keys move a handle in small steps.
- **The volume slider has a label** that shows its percentage. Each sound tile has its own volume, as before.

**On Linux**

- **Start at** and **Stop at,** in seconds, do the same.
- This has not been tried on Linux yet: no sound has been played there with this version. If one does not play, or is cut in the wrong place, please [say](https://github.com/kghunt/HoboDeck/issues).

Your sound files are not changed. The cuts belong to the tile, so two tiles can play different parts of one file. They also apply to loops and to sounds sent into a call.

The deck needs no new firmware if it already has 18, from v1.27.

**To update on Windows:** HoboDeck v1.7 and later offer this update themselves. Coming from v1.24 or earlier, it also downloads its new `.dll` files from this page the first time it starts, and restarts once. You can also open `HoboDeck-Setup.msi`, which needs no admin rights and brings your settings over.

**To update on Linux:** install the newer package below.

- **Ubuntu 24.04, Debian 12, Linux Mint 22 or later:** the `.deb`
- **Fedora and openSUSE Tumbleweed:** the `.rpm`
- **Arch and Manjaro:** the `.pkg.tar.zst`

[HoboDeck on Linux](https://github.com/kghunt/HoboDeck/blob/main/linux/README.md) has the install commands and what differs from Windows.

**Prefer not to install?** Unzip `HoboDeck.zip` into a folder of its own, keep the files together and run `HoboDeck.exe`.

The Windows version needs 64-bit Windows 10 or 11. The Discord page and tiles need the Discord desktop app. HoboDeck is not signed, so Windows may warn about an unknown publisher. `THIRD-PARTY-NOTICES.txt` lists the licences of the libraries.
