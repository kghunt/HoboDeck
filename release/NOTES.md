**New: OBS tiles.** Control OBS Studio 28 or later from your deck, with no plugin:

- start and stop **streaming** (with a second tap, so a stray press cannot put you on air), with the time on air
- start, stop and pause **recording**, with the time recorded
- save a **replay**, and turn the replay buffer or **virtual camera** on and off
- switch **scenes**, and **mute** any audio source

Tiles show what OBS is really doing, whoever started it. To connect: in OBS, open **Tools > WebSocket Server Settings**, enable the server and copy its password from **Show Connect Info**, then paste it into **Settings > OBS setup...** in HoboDeck. The password is stored encrypted for your Windows account.

This first version was tested against a stand-in that follows OBS's published protocol, not yet with OBS itself. If something does not work, please open an issue.

**New: Game volume tile.** The current game's volume from the Discord page, for any page or submenu.

**No new firmware:** decks with firmware 15, from v1.14, need nothing. Older ones will be offered the update.

**To update:** HoboDeck v1.7 and later offer this update themselves. From older versions, exit HoboDeck, replace `HoboDeck.exe` with the one in the zip and keep `hobodeck.json` beside it.

**New to HoboDeck?** Unzip it into a folder of its own, run `HoboDeck.exe`, and follow the README.

Needs 64-bit Windows. The Discord page and tiles need the Discord desktop app. The exe is not signed, so Windows may warn about an unknown publisher. `THIRD-PARTY-NOTICES.txt` lists the licences of the built-in libraries.
