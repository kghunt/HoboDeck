# HoboDeck

Touchscreen volume control for everyone in your current Discord call, plus the game you are playing,
and pages of your own tiles: PC readings and buttons.
Runs on an ESP32-2432S028R ("Cheap Yellow Display") over USB, with a small Windows tray app.

![HoboDeck showing a tile for each person in a Discord call and one for the current game](docs/hobodeck.jpg)

## Setting up

Put `HoboDeck.exe` in a folder of its own, because it keeps its settings beside it, and run it.
Everything is in the menu of its tray icon.

1. **Install the firmware.** Choose **Install firmware on deck...** and click **Install**. If it asks, hold
   BOOT on the board, tap RST, then let go of BOOT. This replaces whatever was on the board.
2. **Connect Discord.** The setup window opens on first run. You register a free app in the Discord Developer
   Portal, add the redirect `http://localhost` on its OAuth2 page, and paste in its Client ID and Client Secret.
   Discord only allows this for an app of your own, so each person needs to do it once.
3. **Start with Windows**, if you want it to.

## Using it

- Tap the **top half** of a tile for +10%, the **bottom half** for -10%.
- **Hold** a tile to mute or unmute it. Changing the volume also unmutes.
- A green border means that person is speaking.
- The orange tile at the bottom right is the current game.
- Tap **Whisper** in the top bar to turn everyone in the call down to 10% while you concentrate, and tap
  it again to put them all back. Anyone you adjust while whispering keeps the volume you give them. The
  level is `WhisperVolume` in `hobodeck.json`.
- With more than five people, tap `<` or `>` in the top bar to change page.

Volumes you set on the deck are remembered per person and put back the next time you share a call.
Discord itself undoes them while the tray app is not running.

## Your own tiles

Choose **Tiles...** in the tray menu to set up pages of six tiles. Each square can be:

- **A reading:** CPU, RAM, GPU or GPU memory use, GPU temperature, CPU temperature or a fan's speed, updated every second.
- **Ping:** pings an address you choose every 2 seconds and shows the time, or Timeout.
- **Screenshot:** saves the screen your game is on (or one chosen screen, or all of them) to `Pictures\Screenshots`. **Snip** opens the Windows snipping bar instead.
- **Keyboard shortcut:** sent to whichever window is in front, so it works in games. A list of common ones includes
  Xbox Game Bar's **Record that** (Win+Alt+G, saves the last 30 s), which Windows will not let you record by pressing it.
- **Media control:** play/pause, next, previous, stop, or volume up and down.
- **Mute PC sound** or **Mute microphone:** the tile lights up while muted.
- **Open:** a program, file or web address.
- **Clock** or **date**.
- **Stopwatch** (tap to start, pause and reset) or **countdown** (tap to start; it lights up and beeps at zero).
- **Network speed:** download and upload, in megabits per second.
- **Switch audio output:** each tap moves Windows to the next of the outputs you tick, such as headset and speakers.
- **Macro:** several steps in a row, one per line: `keys Ctrl+C`, `wait 500`, `type some text`, `open notepad`,
  `media Next`, `mute`, `mic`, `screenshot`, `snip`.
- **Toggle:** lit while on; runs the steps before a line of `---` to turn on and those after it to turn off.
- **Value from a web address or file:** line 1 is an `https://` address or a file path, line 2 the JSON path of
  the value (such as `current.temperature_2m`) and line 3 an optional one for the line under it. Without paths it
  shows the first line of the text. Web addresses are fetched every 10 seconds and files read every 2.
- **Webhook:** sends a web request when tapped, for Home Assistant, IFTTT, Node-RED and the like. Write it as
  `POST https://...` (or GET, PUT...), then any headers such as `Authorization: Bearer ...`, a blank line and the
  body. Headers are saved as typed in `hobodeck.json`.

**CPU temperature** and **fan speed** need two extra steps, because Windows only lets a driver read it:
install the free [PawnIO](https://pawnio.eu) driver (the tile editor has a **Get PawnIO** button), then choose **Start as administrator (for CPU temp)** in the tray
menu. HoboDeck then starts with admin rights at sign-in, through a scheduled task instead of the Startup shortcut.
The reading comes from [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor), which
is built into HoboDeck.exe; see `companion/lib/THIRD-PARTY-NOTICES.txt`.

Webhook, macro, toggle, value, open and ping squares have an **Examples...** link above their box with ready-made
ones (Home Assistant, Discord channel webhooks, IFTTT, ntfy, weather, game chat macros and more). Replace the words in
capitals, such as `YOUR_TOKEN`, with your own.

**Game profiles:** under the page list, **Show this page while playing** takes programs such as `SnowRunner.exe`
(or click **Add the current game** while it runs). The deck jumps to that page when one starts and goes back to the
page you were on when it closes.

Tap the page name at the top left of the deck to go to the next page. The window can also turn the
Discord page off, for a deck without Discord.

## Updates

HoboDeck checks GitHub for a new release a minute after it starts and then once a day, and shows a notification
when there is one. Click it, or **Update to ...** in the tray menu, to see what is new and choose **Update now**,
**Later** or **Skip this**. It downloads the release from this repository, checks it against GitHub's checksum,
swaps in the new HoboDeck.exe and restarts; if the deck needs new firmware, it offers that next.
**Check for updates** in the tray menu checks straight away. The only thing sent is an ordinary request for the
latest release.

## Screen

**Screen** in the tray menu switches between landscape and portrait, either way up. If dark colours look
white, toggle **Invert colours**: CYD panels differ. **Brightness** is a
slider in the same menu. The deck remembers all of these.

## Case

![HoboDeck in its printed case](docs/case.jpg)

The [case](case) folder has a snap-fit case and a separate stand for the USB-C version of the board:

- `HoboDeck-front.stl` and `HoboDeck-back.stl`: the case. It needs no screws. Hook the back in along one long
  edge and press the other until it snaps. The two small holes are for pressing BOOT and RST with a paperclip.
- `HoboDeck-stand.stl`: holds the case at an angle, in landscape or in portrait with the cable at the top. Four
  recesses underneath take 10 mm stick-on rubber feet. The stand has not been test printed yet.
- `HoboDeck-case.sc`: the editable design, for [SolidCraft](https://github.com/tangency-labs/solidcraft).

The files are already the right way up for printing and are designed to print without supports. PETG suits the
front and back, because the snap has to flex. The micro-USB port and SD card slot are covered.

## Game detection

The current game is the last foreground app that is in a game library folder (Steam, Epic, Xbox, GOG, Riot,
EA, Ubisoft, Battle.net), or that is playing sound and fills the whole screen without a title bar.
To correct it, exit the tray app and edit `hobodeck.json`: add exe names without `.exe` to `Games` or `NotGames`.

## Building from source

1. Compile `HoboDeck.ino` for "ESP32 Dev Module" into `build\`, with TFT_eSPI (its `User_Setup.h` set
   for the CYD) and XPT2046_Touchscreen.
2. Run `companion\build.ps1`, adding `-Zip` to make `release\HoboDeck.zip`. It uses the compiler built
   into Windows and puts the firmware inside the exe. Exit the tray app first.

`HoboDeck.exe --demo` shows made-up people. Never share `hobodeck.json` (your encrypted Discord keys) or
`hobodeck.log` (Discord user IDs).

## Licence

MIT, see `LICENSE.txt`. The firmware also includes the Arduino core for ESP32 (LGPL 2.1), TFT_eSPI and
XPT2046_Touchscreen, under their own licences. HoboDeck is not affiliated with Discord.
