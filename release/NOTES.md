**New tiles** (no firmware update needed if you have v1.5):

- **Fan speed:** pick any fan your motherboard or graphics card reports. Shows its rpm, with how hard it is being driven as the bar. Needs PawnIO and admin start, like CPU temperature.
- **Clock** and **date**.
- **Stopwatch:** tap to start, pause and reset.
- **Countdown:** set a length such as `5:00`, `90` or `10m`; tap to start. It lights up and beeps at zero.
- **Network speed:** download and upload in Mb/s.
- **Switch audio output:** each tap moves Windows to the next output you tick, such as headset and speakers.
- **Macro:** several steps in a row, one per line: `keys Ctrl+C`, `wait 500`, `type some text`, `open notepad`, `media Next`, `mute`, `mic`, `screenshot`, `snip`.
- **Toggle:** lit while on; runs one set of steps to turn on and another to turn off.
- **Value from a web address or file:** shows a value from an `https://` address (JSON paths such as `current.temperature_2m`) or from a text file, refreshed automatically.

**Common shortcuts:** keyboard shortcut tiles have a list of ready-made ones, including AMD **Save Instant Replay** (Ctrl+Shift+S) and Xbox Game Bar **Record that** (Win+Alt+G), which Windows will not let you record by pressing them.

**Fixed:** a setting's caption could be missing for the first square shown in the tile editor.

**To update from an earlier version**

1. Exit HoboDeck from its tray icon and replace `HoboDeck.exe` with the one in the zip. Keep `hobodeck.json` beside it, as it holds your settings. If you turned on **Start as administrator**, exit it from the tray icon (or end it in Task Manager) before replacing the file.
2. Run it. If you are coming from v1.4 or earlier, choose **Install firmware on deck...** from the tray menu.

**New to HoboDeck?** Unzip it into a folder of its own, run `HoboDeck.exe`, and follow the README.

Needs 64-bit Windows. The Discord page needs the Discord desktop app. The exe is not signed, so Windows may warn about an unknown publisher. `THIRD-PARTY-NOTICES.txt` lists the licences of the built-in libraries.
