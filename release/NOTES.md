**Alerts that fill the deck's screen, smart tiles that act by themselves, and Linux catches up.**

**On both Windows and Linux**

- **Alerts:** the deck can tell you that a calendar event is about to start, a Discord message has arrived, a countdown has finished, the PC is too hot, your stream is in trouble, or anything else a smart tile can check. Each has its own colour and words, and can flash or make a sound. Tap it and it goes away.
- **Alert buttons:** give an alert up to three, such as a quick reply in Discord ("gaming brb"), a web address to call, or anything a tile can do.
- **[Alerts from other programs](https://github.com/kghunt/HoboDeck/blob/main/README.md#alerts-from-other-programs):** a script can put its own alert on the deck with `--alert`, and find out which button you tapped.
- **Smart tiles can act by themselves:** turn on **Also act by itself**, and the tile no longer waits for a tap. For example, turn a light off while a game is being played.
- **Swipe** left or right on the deck to change page.
- **Undo and redo** on the Tiles tab, with Ctrl+Z and Ctrl+Y.

**The deck needs firmware 23** for alerts and swiping. HoboDeck offers to install it. If your deck has firmware 13 or later there are no buttons to press.

Discord lets no other app send messages for you, so a quick reply opens the chat, types your words and presses Enter. It has not been tried on a real message yet, so try it with a friend first.

**On Linux**

Linux now has what only Windows had: Wi-Fi, lights, tile packs, game servers, game data, frame rate, Epic Games, stream health and recording a macro. Hold and double tap show what they did, too. Some work differently: Epic games go through Heroic, and frame rate needs MangoHud. See [what is different](https://github.com/kghunt/HoboDeck/blob/main/linux/README.md#what-is-different-from-windows).

This is a lot of new code that has passed its tests with simulated decks, lights and games, but has not been used on a real Linux desktop yet. If something does not work, please [say so](https://github.com/kghunt/HoboDeck/issues).

**To update on Windows:** HoboDeck v1.7 and later offer this update themselves. Coming from v1.24 or earlier, it also downloads its new `.dll` files from this page the first time it starts, and restarts once. You can also open `HoboDeck-Setup.msi`, which needs no admin rights and brings your settings over.

**To update on Linux:** install the newer package below.

- **Ubuntu 24.04, Debian 12, Linux Mint 22 or later:** the `.deb`
- **Fedora and openSUSE Tumbleweed:** the `.rpm`
- **Arch and Manjaro:** the `.pkg.tar.zst`

[HoboDeck on Linux](https://github.com/kghunt/HoboDeck/blob/main/linux/README.md) has the install commands and what differs from Windows.

**Prefer not to install?** Unzip `HoboDeck.zip` into a folder of its own, keep the files together and run `HoboDeck.exe`.

The Windows version needs 64-bit Windows 10 or 11. The Discord page and tiles need the Discord desktop app. HoboDeck is not signed, so Windows may warn about an unknown publisher. `THIRD-PARTY-NOTICES.txt` lists the licences of the libraries.
