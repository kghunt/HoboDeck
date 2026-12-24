**Smart tiles, a macro recorder, and a tile list you can search.**

**Smart tiles, on Windows and Linux**

- A smart tile checks something when you tap it, then does **one thing or another**. For example: if OBS is open, save a replay, otherwise open OBS.
- It can check whether an app is open or in front, a game or music is playing, your microphone or PC sound is muted, you are in a Discord call, OBS is recording or showing a scene, something in Home Assistant is on, or it is between two times.
- The tile shows what a tap would do now, and lights up while the check is true. It only acts when you tap it.

**On Windows**

- **Record keys...** under a macro's or toggle's steps turns what you press into steps, with the pauses if you want them. Mouse clicks are not recorded. Do not type passwords while recording: steps are saved as plain text.
- **The list of what a tile does is in alphabetical order,** with a box at the top to filter it. It finds related words too, such as "music" or "ifttt".

**On both**

- **A new macro step, `hold W 800`,** holds a key down for that many milliseconds.

The Linux list is in order too, but there is no recorder there. The new Linux window has not been tried on a real desktop yet, so if something looks wrong, please [say](https://github.com/kghunt/HoboDeck/issues).

The deck needs no new firmware if it already has 18, from v1.27.

**To update on Windows:** HoboDeck v1.7 and later offer this update themselves. Coming from v1.24 or earlier, it also downloads its new `.dll` files from this page the first time it starts, and restarts once. You can also open `HoboDeck-Setup.msi`, which needs no admin rights and brings your settings over.

**To update on Linux:** install the newer package below.

- **Ubuntu 24.04, Debian 12, Linux Mint 22 or later:** the `.deb`
- **Fedora and openSUSE Tumbleweed:** the `.rpm`
- **Arch and Manjaro:** the `.pkg.tar.zst`

[HoboDeck on Linux](https://github.com/kghunt/HoboDeck/blob/main/linux/README.md) has the install commands and what differs from Windows.

**Prefer not to install?** Unzip `HoboDeck.zip` into a folder of its own, keep the files together and run `HoboDeck.exe`.

The Windows version needs 64-bit Windows 10 or 11. The Discord page and tiles need the Discord desktop app. HoboDeck is not signed, so Windows may warn about an unknown publisher. `THIRD-PARTY-NOTICES.txt` lists the licences of the libraries.
