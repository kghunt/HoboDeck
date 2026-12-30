# HoboDeck

**A programmable touchscreen control panel for your PC, built on a cheap ESP32 display.**

Set up pages of tiles that show live readings from your PC and run anything at a tap: shortcuts, media keys,
mute, screenshots, apps, timers, macros, toggles and webhooks, the song playing, the weather, your next event and
your smart lights. Pages can switch by themselves to suit the app or game in use, and a Discord page sets the volume of everyone in your call and of
the game you are playing. It runs on an ESP32-2432S028R ("Cheap Yellow Display") over USB or Wi-Fi, with a small Windows
tray app or a [Linux app](linux/README.md), and needs no account or subscription.

<p>
  <img src="docs/main-page.jpg" width="49%" alt="A Main page of icon tiles that open other pages, with a back button named Discord and a forward button named Stats at the top">
  <img src="docs/stats-page.jpg" width="49%" alt="A Stats page: CPU, GPU and GPU memory use, CPU and GPU temperature, and RAM, each with a bar">
</p>

![The Discord page: a tile for each person in the call and one for the current game](docs/hobodeck.jpg)

<p>
  The Windows app, where you set it all up:<br>
  <img src="docs/app-tiles.png" width="49%" alt="The Tiles tab: a list of pages, the six squares of the Main page, and a smart tile being set up to check whether OBS is open">
  <img src="docs/app-settings.png" width="49%" alt="The Settings tab: the deck's name, start page and Wi-Fi, the screen, sounds, starting up and versions">
</p>

**At a glance**

- Pages of six tiles, set up in a simple editor, with ready-made **examples** for the harder ones.
- **Live readings:** CPU, GPU and RAM use, CPU and GPU temperature, fan speeds, ping, network speed, clock and
  date, and values from any web address or file.
- **Buttons:** keyboard shortcuts (including Game Bar and AMD clip saving), media keys, PC and microphone mute,
  screenshots, opening apps and links, stopwatch and countdown, and switching audio output.
- **Soundboard:** your own sound files, on any output, with a volume for each, and into your calls.
- **Icons:** 80 built in, or your own pictures, small or filling the whole tile. **Hold** a tile for a second action, and **double-tap** it for a third.
- **Now playing** with album art, **weather**, and your **next calendar event**.
- **Home Assistant:** lights, switches, scenes and sensors, picked from a list.
- **Twitch:** viewers, followers, clips, stream markers and chat messages.
- **Automation:** smart tiles that do one thing or another (if OBS is open, save a replay, otherwise open it), macros you can record, on/off toggles and webhooks for IFTTT, Discord and more.
- **Pages for apps and games** that show themselves when one is in use, with [ready-made ones](https://github.com/kghunt/HoboDeck/tree/main/pages) to add.
- **Lights** from Philips Hue, Elgato, WLED and Govee, switched and dimmed from a tile.
- **Tiles from scripts:** let your own scripts or Home Assistant fill in tiles and show alerts.
- **Live pages** that fill themselves: your qBittorrent downloads, your Claude Code sessions and how far each has got, or anything a script or tile pack lists.
- **Tile packs:** add tiles other people have made from a GitHub link, or [make your own](https://github.com/kghunt/HoboDeck/blob/main/docs/tile-packs.md).
- **Page files** to back up your pages, move to another PC or share one with a friend.
- **Several decks** at once, each with its own pages.
- **Wi-Fi:** put the deck anywhere with a USB charger, with an encrypted link to your PC (Windows app).
- **OBS:** stream, record, save replays, switch scenes and mute sources, with live status and stream health.
- **Discord:** call volumes, mute and a one-tap **Whisper**, plus the current game's volume, with your volumes
  remembered per person.
- Updates itself from this repository, including the deck's firmware.
- A snap-fit printed case and stand.

## What you need

- An **ESP32-2432S028R**, often sold as the "Cheap Yellow Display" or CYD: a 2.8-inch 320x240 touchscreen with
  an ESP32 on the back. For example, [this USB-C one on Amazon UK](https://www.amazon.co.uk/dp/B0F24X83FC), the board HoboDeck was
  built and tested on, which fits the printed [case](#case). The case is made for the **USB-C** version.
- A USB cable that carries data, not just power.
- A Windows 10 or 11 PC (64-bit), or a Linux PC (see [HoboDeck on Linux](linux/README.md)).

## Setting up

This is for Windows. On Linux, follow [HoboDeck on Linux](linux/README.md) instead.

1. Download `HoboDeck-Setup.msi` from the [latest release](../../releases/latest) and open it. It installs HoboDeck for you
   alone, with no admin rights needed, adds it to the Start menu and starts it; it lives in the tray, by the clock.
   Windows may warn about an unknown publisher, because HoboDeck is not signed. If you had an unzipped HoboDeck that starts
   with Windows, it offers to bring your tiles and settings over. If you would rather not install anything, unzip
   `HoboDeck.zip` into a folder of its own instead and run `HoboDeck.exe`; keep the `.dll` files beside it.
2. **Install the firmware.** Plug in the deck, open **Settings** and choose **Install firmware on deck...**, then click
   **Install**. If it asks, hold BOOT on the board, tap RST, then let go of BOOT. This replaces whatever was on
   the board. Only the first install needs the buttons: from firmware 13, the deck updates itself over USB.
3. **Connect your other apps** (optional) on the **Connections** tab: [Discord](#setting-up-discord), [OBS](#obs), [Home
   Assistant](#home-assistant), [Twitch](#twitch) and your [calendar](#calendar). Until Discord is set up, the deck simply
   has no Discord page.
4. Turn on **Start with Windows** in **Settings** if you want it to start at sign-in.

## The app window

Open HoboDeck from the Start menu or double-click its icon in the tray, or right-click it and choose **Tiles...** or **Settings...**. The
right-click menu also shows the deck's port, Discord's state and the current game, **Update to v...** when a new
release is out, and **Exit** (Discord puts its own volumes back while HoboDeck is not running).

The **Tiles** tab sets up [your tiles](#your-own-tiles). The **Alerts** tab has [things for the deck to tell you](#alerts). The **Call audio** tab [sends
sound tiles into calls](#call-audio). The **Connections** tab sets up Discord, [OBS](#obs), [Home
Assistant](#home-assistant), [Twitch](#twitch) and your [calendar](#calendar), and shows how each is doing. The
**Help** tab has these instructions, with a search box; press F1 on a tile to go to the part about it. The **Settings**
tab has:

| Section | What it does |
| --- | --- |
| **Screen** | Landscape or portrait, either way up, brightness, **Invert colours** and a fix for pale colours (see [Screen](#screen)). |
| **Sounds** | Which output [sound tiles](#sounds) play through, and a second one if you want it. **Volume tiles** chooses how the deck's volumes work, sliders included (see [Volumes and sliders](#volumes-and-sliders)). |
| **Deck** | Which deck you are setting up if you have several, its name, the page it starts on, whether it follows your apps (see [Several decks](#several-decks)), and [Wi-Fi](#wi-fi). |
| **Versions** | The HoboDeck you have, and **Check for updates...** to ask GitHub straight away. **Install firmware on deck...** puts the firmware that came with this version on it. |
| **Starting up** | **Start with Windows**, and **Start as administrator**, needed for CPU temperature and fan tiles (see [below](#cpu-temperature-and-fans)). |

When the deck needs newer firmware, a notification says so; click it to install. From firmware 13 there are no
buttons to press: the deck takes the update over USB or Wi-Fi, checks it and restarts. If it is interrupted, the deck keeps
the firmware it had.

## The Discord page

- Tap the **top half** of a tile for +10%, the **bottom half** for -10%.
- **Hold** a tile to mute or unmute it. Changing the volume also unmutes. If you would rather have a slider, see [Volumes and sliders](#volumes-and-sliders).
- A green border means that person is speaking.
- The orange tile at the bottom right is the current game.
- In a call, free squares show **Whisper** and **Mic**, which mutes you in Discord itself. As people join they give
  up their squares: first **Whisper**, which moves to the top bar, and **Mic** last. With no game running, **Mic** always has room.
- While a browser or music app plays, a free square shows its volume, so you can turn YouTube down without touching
  the game or your friends. It works like the game's tile, and stays for two minutes after you pause.
- Tap **Whisper** to turn everyone in the call down to 10% while you concentrate, and tap
  it again to put them all back. Anyone you adjust while whispering keeps the volume you give them. The
  level is `WhisperVolume` in `hobodeck.json`.
- With more than five people, tap the call's name in the top bar, which
  then has a number such as 1/2 beside it, to see the next of them.

Volumes you set on the deck are remembered per person and put back the next time you share a call.

### Changing the Discord page

Once Discord is set up, **Discord** is in the list of pages on the **Tiles** tab. You can move it up or down, but not rename or delete it. Choose it to see its settings:

| Setting | What it does |
| --- | --- |
| **Show it on the deck** | Turn it off to hide the page. Your Discord tiles on other pages still work. |
| **Mic mute tile**, **Whisper tile**, **Game volume**, **Music or browser volume** | Turn off the ones you do not want in the free squares. Without its tile, **Whisper** is in the top bar. |
| **Start on this page**, **Show with these apps** | The same as on [your own pages](#your-own-tiles). |

The call fills the first five squares. **The last square is yours**: click it and give it any tile. Choose **Submenu** and it
starts with mic, whisper, stream, deafen and leave, which you can change with **Edit its buttons...**. While your square is empty, the
game being played goes there; otherwise the game takes the next free one.

### Streaming, camera, deafen and leaving

The **Discord: stream, camera, deafen, leave** tile works on any page, in a submenu, or when a tile is held:

| Choice | What a tap does |
| --- | --- |
| **Start / stop streaming** | Shows the game you are playing to the call. With no game running, Discord opens so you can choose what to show. Tap again to stop. |
| **Only stream the game being played** | The same, but does nothing when there is no game. |
| **Camera on / off** | Turns your camera on or off in the call. |
| **Deafen** | You hear nobody, and nobody hears you, until you tap again. |
| **Leave the call** | Leaves it straight away. |

The first tap on one of the streaming or camera tiles asks you in Discord to allow it, once. If you say no, everything else works as before.
Discord does not list these in its documents for app makers, so an update to Discord could stop the streaming and camera ones working.

### Volumes and sliders

**Volume tiles** on the **Settings** tab chooses how the volumes on a deck work: the people in a call, the game, app volumes, call
audio, and a [light](#lights) set to **Brightness control**. Each deck has its own choice. All but the first need firmware 24, which HoboDeck offers to install.

| Volume tiles | On the deck |
| --- | --- |
| **Tap top or bottom, hold mutes** | Tap the top half for +10%, the bottom half for -10%. Hold to mute. |
| **Hold repeats, middle mutes** | The same taps, and holding the top or bottom keeps going until you let go. Tap the middle to mute. |
| **Vertical slider** | A tap opens an upright slider that fills the screen. Hold the tile to mute without opening it. |
| **Horizontal slider** | The same, with the slider lying down. |

On a slider, slide or tap to set the level. It has buttons for **Mute** and **Done**, and closes by itself after 5 seconds. Where a volume goes up to 200%, a line marks 100%.

### Setting up Discord

Discord only lets an app registered to you change volumes, so each person does this once. It is free, and needs the
Discord desktop app.

1. Open the [Discord Developer Portal](https://discord.com/developers/applications) and click **New Application**. Any
   name will do.
2. On its **OAuth2** page, add the redirect `http://localhost` and save.
3. Copy the **Client ID** and **Client Secret** from that page.
4. In HoboDeck, open **Connections > Discord setup...**, paste them in and click **Connect**.
5. Click **Authorise** in the Discord window that appears.

A **Discord** page then appears on the **Tiles** tab. See [Changing the Discord page](#changing-the-discord-page).

## Your own tiles

Open the **Tiles** tab. Changes go to the deck straight away. With more than one deck, choose which one you are working
on at the top left; each has [its own pages](#several-decks).

![The list of what a tile can do, filtered by the word music](docs/app-list.png)

- **Pages:** they are listed on the left. The buttons under the list add, rename, move up, move down and delete. The buttons at
  the top left and right of the deck go back and forward a page and name the page they go to, with the page you are on
  (or your Discord call) between them. After the last page comes the first
  again. The back button needs firmware 17. From firmware 22 you can also swipe left or right anywhere on the screen.
- **Change page:** a **Change page** square goes to the next page, the previous one, Discord or a page you choose. It
  works inside a submenu too.
- **Submenus:** a **Submenu** square opens more buttons over the squares around it, and tapping it again closes them.
  Choose a line of 3, a 2 x 2 block or the whole page, then click **Edit its buttons...** to fill it in, and click the
  lit square to go back. Turn on **Close once a button is pressed** to have it close by itself; volume tiles leave it open.
- **Discord in a submenu:** **Submenu: Discord call volumes** opens everyone in your call the same way, with **Mic** and
  **Whisper** in spare squares and **More** when they do not all fit. It works with the Discord page turned off.
- **Start on this page:** marks the page, with a star in the list, that the deck shows when HoboDeck starts or the deck is plugged in. A
  [page for an app](#pages-for-apps-and-games) still takes over while that app is in use.
- **Squares:** click one of the six squares, then choose what it does when tapped. The list is in alphabetical order, and typing in the box at
  its top filters it, also by related words such as "music". Drag one onto another to swap them, or onto
  a page's name in the list to move it to that page. The arrows above the squares, or Ctrl+Z and Ctrl+Y, undo and redo what you change. Each square also has a
  **Label** (blank uses the default), a **Colour** and an **Icon**. In portrait, the squares run two to a row.
- **Icons:** new squares get the usual icon for what they do. Click the **Icon** button for another, for none, or for
  a small picture of your own above the label. **Give this page's tiles their usual icons** gives them to every square of a
  page made before there were icons. Volume tiles have no room for one.
- **A picture that fills the tile:** click the **Icon** button and choose **Fill the tile...**. It covers the whole tile, with no label. The
  middle of the picture is used, so nearly square ones work best. A tile that shows a reading, such as a clock, has it in a strip along
  the bottom, which also says what a tap has just done. While the tile is lit, it has a border in its colour.
  The first time, each takes a second or two to appear; after that the deck keeps it. This needs firmware 18, and until then the
  deck shows a small picture and the label.
- **Hold:** click **When held** to choose a second thing for a tile to do when you hold it for a moment, such as **Next
  track** on **Now playing**. The deck marks those tiles in the corner. Volume tiles already mute when held.
- **Double tap:** click **Double tap** to choose one more thing, for two quick taps. The deck marks those tiles with two dots. On such a tile, a single tap takes about a third of a second to act, while the deck waits to see if another follows. Other tiles stay instant.
- When you hold or double-tap a tile, it shows the name and icon of what that did for a moment.
- Icons and hold need firmware 16, and double tap needs firmware 21, which this version offers to install.
- **Examples...:** webhook, macro, toggle, value, open and ping squares have a link above their box with
  ready-made settings (Home Assistant, Discord channel webhooks, IFTTT, ntfy, weather, game chat macros and
  more). Replace the words in capitals, such as `YOUR_TOKEN`, with your own.

On the deck, a **reading** shows its label, a large value, a line under it and, for some, a bar. A **button**
shows its label large with a hint under it, and lights up while it is on (muted, toggled on, a countdown at
zero).

### Readings

| Square | Shows |
| --- | --- |
| **CPU use**, **RAM**, **GPU use**, **GPU memory** | Percent, with the amount used for memory. Updated every second. |
| **GPU temperature** | The graphics card in use, as Task Manager shows it. |
| **CPU temperature**, **Fan speed** | From the processor and motherboard, as HWiNFO reads them. Needs [two extra steps](#cpu-temperature-and-fans). Pick the fan from a list; the bar shows how hard it is driven. |
| **Ping an address** | The time to an address you choose (such as `1.1.1.1`, your router or a game server), every 2 seconds, or Timeout. |
| **Network speed** | Download and upload, download only or upload only, in megabits per second. |
| **Clock**, **Date** | 24-hour or 12-hour clock. |
| **Weather** | The temperature now, and today's high and low. Type a town, click **Find place** and pick it. In Celsius or Fahrenheit, from [Open-Meteo](https://open-meteo.com), with no account. |
| **Calendar: next event** | Your next event and when it starts, lit when it is about to. See [Calendar](#calendar). |
| **Game server** | How many people are on a server and which map it is running. Tap to join. See [Game servers](#game-servers). |
| **FPS** | The frame rate of the game you are playing, its 1% low, or the time each frame takes. See [Frame rate](#frame-rate). |
| **Game data** | Speed, gear, fuel, health, ammo, score and more, from games that share them. See [Game data](#game-data). |
| **Stream health** | Whether your stream is losing frames and why, from OBS. See [OBS](#obs). |
| **Value from a web address or file** | Line 1: an `https://` address or a file path. Line 2: the JSON path of the value, such as `current.temperature_2m` or `players[0].score`. Line 3 (optional): one for the line under it. With no paths it shows the first line of the text. Web addresses are fetched every 10 seconds, files read every 2. |

### Buttons

| Square | Does |
| --- | --- |
| **Keyboard shortcut** | Click the box, then press the shortcut (Backspace clears it). It goes to the window in front, so it works in games. The list under it has common ones Windows will not let you record by pressing them: Xbox Game Bar's **Record that** (Win+Alt+G, the last 30 s), recording and screenshots, AMD **Save Instant Replay** (Ctrl+Shift+S), the Steam overlay, Alt+Tab, Task Manager, clipboard history and more. |
| **Media control** | Play/pause, next, previous, stop, volume up or down. |
| **Now playing** | The song or video from Spotify, YouTube and most other players and browsers, with its picture. Tap to pause or play. |
| **Mute PC sound**, **Mute microphone** | Lit while muted, and the usual icon is then crossed out. |
| **App volume** | One app's volume: tap the top half for louder, the bottom for quieter, hold to mute, or use a [slider](#volumes-and-sliders). Choose an app, or let it follow whichever browser or music app is playing. A browser has one volume for all its tabs. |
| **Game volume** | The game you are playing, as on the Discord page: tap the top half for louder, the bottom for quieter, hold to mute. |
| **OBS** | Streaming, recording, pause, replay buffer, virtual camera, a scene or an audio source's mute. See [OBS](#obs). |
| **Light** | Switches or dims a Philips Hue, Elgato, WLED or Govee light. See [Lights](#lights). |
| **Filled in by a script** | Whatever your own script or Home Assistant sends it. See [Tiles from scripts](#tiles-from-scripts). |
| **Tile pack** | A tile made by someone else, added from a GitHub link. See [Tile packs](#tile-packs). |
| **Home Assistant** | A light, switch, scene, script or sensor. See [Home Assistant](#home-assistant). |
| **Twitch** | Viewers, followers, a clip, a marker or a chat message. See [Twitch](#twitch). |
| **Steam** | Plays or closes a game you pick from a list, and shows your last games, updates, friends and more. See [Steam](#steam). |
| **Epic Games** | Plays or closes an Epic game you pick from a list, or starts the last one you played. See [Epic Games](#epic-games). |
| **Discord: whisper**, **Discord: mute my mic** | The Discord page's call buttons, for any page. They work with the Discord page turned off, once Discord is set up. |
| **Discord: stream, camera, deafen, leave** | Goes live in your call, turns your camera on, deafens you or leaves. See [Streaming, camera, deafen and leaving](#streaming-camera-deafen-and-leaving). |
| **Screenshot** | Saves the screen your game is on, one chosen screen or all of them, to `Pictures\Screenshots`. |
| **Snip** | Opens the Windows snipping bar. |
| **Open app, file or website** | A program, file, folder, web address or link such as `spotify:` or `ms-settings:sound`. To start a program with options, put quotes around its path and the options after: `"C:\Games\game.exe" -windowed`. |
| **Stopwatch** | Tap to start, pause and reset. |
| **Countdown timer** | Set a length such as `5:00`, `90` or `10m`. Tap to start or cancel; it lights up and beeps at zero. |
| **Switch audio output** | Each tap moves Windows to the next of the outputs you tick, such as headset and speakers. Shows the one in use. |
| **Macro** | Several steps, one per line: `keys Ctrl+C`, `wait 500` (ms), `type some text`, `open notepad`, `media Next`, `hold W 800` (hold a key down, in ms), `mute`, `mic`, `screenshot`, `snip`. Click **Record keys...** to [record them](#recording-a-macro) instead. The editor points out a line it does not understand. |
| **Second screen** | Each tap shows the next of your apps, pictures or web pages on another monitor. See [Second screen](#second-screen). |
| **Smart tile** | Looks at something on your PC, then does one thing or another. See [Smart tiles](#smart-tiles). |
| **Toggle** | Lit while on. The steps before a line of `---` turn it on, those after it turn it off; without `---`, the same steps run both ways. |
| **Webhook** | Sends a web request: line 1 is `POST https://...` (or GET, PUT...), then any headers such as `Authorization: Bearer ...`, a blank line, and the body (JSON is sent as JSON). The tile shows **Sent**, or **Error 401**, **Timeout** or **Offline**, for a moment. |

### Second screen

A **Second screen** tile steps through a list on another monitor, such as Discord, a picture of your controls and a web page.
Your game keeps the focus. List one thing to a line:

```
Discord.exe
Controls = C:\Users\you\Pictures\controls.png
Map = https://www.example.com/map
```

- **Add an open app...** lists the apps you have open, and **Add a file...** finds a picture or program. The name before
  ` = ` is what the tile shows, and you can leave it out.
- **Apps** that are open are brought up on that monitor, filling it unless they were there already. Others are opened first,
  which can take the focus for a moment. Store apps only work while they are open.
- **Pictures** can be PNG, JPG, BMP or GIF. They fill the monitor above the taskbar. Click one to put it away.
- **Web pages** get a browser window of their own. Coming round to one again shows the same window.
- **Hold** or **Double tap** can be a **Second screen** too, on this tile or any other. A line that says `back` goes the other
  way. On its own it goes back through whatever was shown last, so a tile's **When held** only needs that one word.
- With more than two monitors, add a line such as `screen 3`. Screens are numbered from left to right. Without it, HoboDeck uses
  the first one that is not your main one.

### Smart tiles

A smart tile checks something each time you tap it, then does one of two things. For example: *if OBS is open, save a
replay, otherwise open OBS*. Choose **Smart tile** for a square, then set its parts with the buttons above the list:

- **If:** what to check. It can be whether an app is open or in front, a game is being played, music is playing, your
  microphone or PC sound is muted, it is between two times, you are in a Discord call or muted in it, OBS is open, streaming, recording, has
  its replay buffer on or is showing a scene, or something in Home Assistant is on.
- **Then:** what a tap does when that is true.
- **Otherwise:** what it does when it is not. Either can be left as **Nothing**.
- **Held** and **Double:** what holding or double-tapping it does, whatever the If says.

Then and Otherwise can be anything a tile can do when held: shortcuts, macros, opening things, sounds, pages, OBS, Discord,
Steam, webhooks and more. The tile shows what a tap would do now, with its icon, and is lit while the If is true.
**Examples...** has three to start from.

Turn on **Also act by itself** and it does not wait for a tap: it does Then as soon as the If becomes true, and Otherwise when it stops. For example:
*while a game is being played, turn the desk light off*, with the same light under both.

- Things that are on or off, such as a light, the replay buffer or your microphone, are turned on by Then and off by Otherwise, and left alone if they are that way
  already. Each has a switch to do it the other way round.
- One tile does one thing each way. For two, such as starting the replay buffer *and* dimming a light, use two smart tiles.
- It works from any page of a deck that is connected, not only the one on show.
- Nothing happens for the first 5 seconds after HoboDeck starts or you change the tile, or when the If changes for less than a second.
- It never goes live or closes a game by itself. A tile that sets itself off again and again is stopped, and the deck says so.
- A page file from someone else can hold such tiles, so HoboDeck asks before it lets them act by themselves.

### Alerts

An alert fills the deck's screen, whatever page it is on, and flashes for 8 seconds unless you turn that off. Tap it and it goes away. Open the **Alerts** tab, click **Add an alert...** and
choose what to be told of. This needs firmware 22, and 23 for one that does not flash. HoboDeck offers to install the newest.

| Alert | When |
| --- | --- |
| **A calendar event is about to start** | As many minutes before as you choose. Needs your [calendar](#calendar). |
| **A Discord message arrives** | When Discord would notify you, or only for [the messages you choose](#which-discord-messages). Needs [Discord set up](#setting-up-discord), and Discord asks you once to allow it. |
| **A countdown finishes** | For a countdown tile, on any page. |
| **The CPU** or **the graphics card gets too hot** | At the temperature you choose, held for 10 seconds. |
| **My stream or recording is in trouble** | When [OBS](#obs) is losing frames, with the reason. |
| **Something else happens...** | Anything a [smart tile](#smart-tiles) can check, such as an app opening. |

Each has its own words, colour, flashing and sound if you want them, and **Show it now** to see how it looks. A message stays for 45 seconds and other alerts for 5 minutes.

### Which Discord messages

The alert says who wrote, and the server and channel it was in. Two settings choose which messages you are told of:

- **Tell me about:** all that Discord notifies you of, mentions and direct messages, only mentions, or only direct messages.
- **Only from:** the names of servers, channels or people, with commas between, such as *My server, general, Sam*. Part of a name is enough. Leave it blank for all.

A mention is your name, *@everyone*, *@here* or any role. Discord does not tell HoboDeck which roles are yours, so a mention of somebody else's role counts too if Discord notifies you of it.
HoboDeck only hears of messages that Discord itself notifies you of, so a server you have muted there stays quiet here. For different colours or buttons, add more than one of these alerts.

**Buttons.** An alert can have up to three buttons, each doing one of these. Without any, a tap anywhere dismisses it.

- **Reply in Discord** with words you set beforehand, such as *gaming brb*. Discord lets no other app send messages for you, so HoboDeck opens that chat, types your
  words, presses Enter and goes back to what you were doing. A full-screen game may minimise for a moment. It types only once Discord has shown the right chat and is in front.
- **Call a web address,** as a webhook tile does.
- **Open** an app, file or website, **press a keyboard shortcut,** run **several steps,** or do **the same as one of your tiles.**

### Alerts from other programs

Any program or script on the same PC can put an alert on the deck, by running HoboDeck with `--alert`, a title and, if you like, some text. HoboDeck has to be
running with a deck connected. For example, in PowerShell:

```powershell
$hobo = "$env:LOCALAPPDATA\Programs\HoboDeck\HoboDeck.exe"
& $hobo --alert "Backup finished" "12 GB copied" --colour green --no-flash
```

On Linux the program is `hobodeck`, with the same options:

| Option | What it does |
| --- | --- |
| `--colour red` | `blue`, `orange`, `green`, `red`, `purple` or `teal`. It is red unless you say. |
| `--no-flash` | Shows it without flashing. |
| `--sound` | Makes a sound on the PC too. |
| `--seconds 60` | How long it stays if nobody taps it. It is 300 unless you say. |
| `--button "Label"` | Adds a button, up to three. Use it with `--wait`. |
| `--button "Label=https://..."` | Adds a button that calls that web address. |
| `--wait` | Waits until it leaves the screen, then prints the label of the button that was tapped, or nothing if none was. |

So a script can ask you something and act on the answer:

```powershell
$answer = & $hobo --alert "Render finished" "Shut the PC down?" --button "Yes" --button "No" --wait | Out-String
if ($answer.Trim() -eq "Yes") { shutdown /s /t 30 }
```

- PowerShell only waits for the answer, or for the exit code, with something like `| Out-String` after the command. Batch files, Python and Linux need nothing extra.
- Another alert with the same title takes the place of the last one.
- It exits with 0 if the alert was shown, 1 if it was not, and 2 if something was wrong with the options, and says why.
- Only programs you run yourself on that PC can do this. Nothing is opened to your network.

### Tiles from scripts

A script can fill in a tile with whatever it likes: how a backup went, how far a print has got, or a reading from something you built.

1. On the **Tiles** tab, choose **Filled in by a script** for a square and give it a name, such as *Backup*.
2. Have your script run HoboDeck with `--tile`, that name, and what to show. In PowerShell:

```powershell
$hobo = "$env:LOCALAPPDATA\Programs\HoboDeck\HoboDeck.exe"
& $hobo --tile "Backup" "OK" "12 GB copied" --colour green
& $hobo --tile "Print" "64%" "20 min left" --bar 64
```

On Linux the program is `hobodeck`, with the same options. After the name come the large words, with room for 14 characters, and the small ones under them, with room for 22.
Leave either out if you do not need it.

| Option | What it does |
| --- | --- |
| `--bar 64` | Draws a bar, from 0 to 100. |
| `--colour red` | `blue`, `orange`, `green`, `red`, `purple` or `teal`. It is the tile's own colour unless you say. |
| `--lit` | Lights the tile up, to stand out. |
| `--seconds 3600` | Says *No news lately* if nothing more comes within that time, so you notice a script that has stopped. |
| `--page "Backups"` | Puts it on a [live page](#live-pages) with that name instead. |
| `--clear` | Forgets what the tile was showing. With `--page` and no name, clears that whole page. |

Put `--tile` before the other options.

- Each time replaces everything the tile showed before.
- What it shows is kept when HoboDeck restarts. You can fill in a tile before you have added it.
- Tapping the tile does nothing, but you can choose something for holding or double-tapping it.
- HoboDeck has to be running. It exits with 0 if the tile was filled in, 1 if it was not, and 2 if something was wrong with the options, and says why.

To have the script ask you something, use an [alert](#alerts-from-other-programs).

### Scripts on other devices

Home Assistant, a Raspberry Pi or anything else on your network can fill in tiles and show alerts too, once you allow it:

1. On the **Connections** tab, open **Scripts setup...** and turn on **Let devices on my network fill in tiles and show alerts.** On Linux it is on the **Connections** page.
2. If Windows asks about its firewall, allow **private networks** only. On Linux, allow TCP port 47802 if you use a firewall.
3. Copy the key. Everything has to send it.

Send a POST to `/tile` or `/alert` at the address shown there, with JSON:

```bash
curl http://192.168.1.50:47802/tile -H "Authorization: Bearer YOUR-KEY" -d '{"name": "Print", "value": "64%", "detail": "20 min left", "bar": 64}'
curl http://192.168.1.50:47802/alert -H "Authorization: Bearer YOUR-KEY" -d '{"title": "Print finished", "colour": "green"}'
```

- A tile takes `name`, `value`, `detail`, `bar`, `colour`, `lit`, `seconds`, `page` and `clear`. An alert takes `title`, `text`, `colour`, `seconds`, `sound`, `flash` and `buttons`, a list written as for `--button`.
- It answers `{"ok": true}`, or `{"error": "..."}` with the reason.

**Home Assistant.** Click **Copy for Home Assistant**, paste it into its `configuration.yaml` and restart it. If that file already has a `rest_command:` line, add the two commands under that one instead.
Then use them as actions in an automation:

```yaml
action: rest_command.hobodeck_tile
data:
  name: "Washing"
  value: "{{ states('sensor.washer_state') }}"
  colour: green
```

To only show a sensor or switch a light, the [Home Assistant](#home-assistant) tile is simpler and needs none of this.

**Is it safe?** It is off until you turn it on. Only addresses on your own network can use it, and only with the key. They can put words on the deck, and alert buttons that call a web address if you tap them. They cannot run programs,
press keys or read anything. It is plain http, so somebody else on your network could see the key: only use it on a network you trust, and never open the port on your router. **New key...** shuts out everything that has the old one.
If your PC's address changes, update what sends to it, or give the PC a fixed address in your router.

### Recording a macro

![The recorder, with the steps it has made from the keys pressed](docs/app-recorder.png)

Click **Record keys...** under a macro's or toggle's steps, switch to the app you want and do your keys there. They work as usual
while the small window lists them. Then click **Stop and add**.

- Words are kept as `type` steps, shortcuts as `keys`, and a key held for longer than 0.4 seconds as `hold`. Keys held at the
  same time are kept one after another.
- Turn off **Keep the pauses between keys** for one that runs as fast as it can.
- Recording a toggle a second time adds the steps that turn it off.
- Mouse clicks are not recorded. HoboDeck only listens to the keyboard while that window is open. **Do not type passwords:** steps are
  saved as plain text.

### OBS

OBS tiles talk to OBS Studio 28 or later through its own WebSocket server, so they show what OBS is really doing,
whoever started it. No plugin is needed.

1. In OBS, open **Tools > WebSocket Server Settings**, tick **Enable WebSocket server** and click **Apply**.
2. Click **Show Connect Info** and copy the **Server Password**.
3. In HoboDeck, open **Connections > OBS setup...**, paste it and click **Connect**.
4. Set a square to **OBS** and choose what it does. Your scenes and audio sources are listed while OBS is open.

- **Start / stop streaming** needs a second tap within 3 seconds, and shows the time on air.
- **Start / stop recording** shows the time recorded, and **Pause recording** pauses it.
- **Save replay** needs the replay buffer set up in OBS and running; **Replay buffer on / off** starts it. See
  [Saving replays](#saving-replays-with-obs).
- **Scene** tiles light up for the scene on show, and **Mute** tiles while the source is muted.

The **Stream health** tile shows **Good** with your upload speed and frame rate, and lights up when something goes wrong:

| It says | What it means |
| --- | --- |
| **Dropping** | Frames are being lost on the way to the site. Your internet cannot keep up: lower the bitrate. |
| **Overload** | The encoder is too slow. Use your graphics card's encoder, or a faster preset. |
| **Lagging** | The graphics card is too busy to draw OBS's picture. Limit the game's frame rate. |
| **Strained** | The connection is only just keeping up. |
| **Offline** | OBS has lost the connection and is trying again. |
| **Disk full** | You are recording with less than 2 GB left. |

It looks at the last 10 seconds. It can show just the lost frames, upload speed, OBS's frame rate or the disk space left instead.

If you rename a scene or source in OBS, choose it again in the tile.

### Saving replays with OBS

OBS can keep the last few seconds in memory, so one tap saves what has just happened.

1. **Turn it on.** In OBS, open **Settings > Output**, find **Replay Buffer** (a tab of its own in **Advanced** mode), tick
   **Enable Replay Buffer**, choose how many seconds to keep and click **OK**.
2. **Choose what it records.** It saves whatever your OBS scene shows. Under **Sources**, click **+** and add **Game Capture**
   to follow a full-screen game, or **Display Capture** for a whole monitor. Game Capture stays black until a game is
   running. If it is black in the game too, set its **Mode** to **Capture specific window** and pick the game, or use Display
   Capture.
3. **Connect HoboDeck** to OBS, as in [OBS](#obs).
4. **Add two tiles.** Set both squares to **OBS**, one to **Replay buffer on / off** and one to **Save replay**.
5. **Use it.** Tap **Replay buffer on / off** once, then **Save replay** whenever something good happens. Replays go in the
   same folder as your recordings.

OBS has to stay open with the buffer running. It can be minimised, but closing it loses what is in memory.

**One tile to open OBS with the buffer running:** set a square to **Open app, file or website**, then choose **Examples...** >
**OBS, with its replay buffer running**. Do step 1 first. If OBS is already open, use **Replay buffer on / off** instead.

To have it ready whenever Windows starts:

1. Copy your OBS shortcut, right-click the copy and choose **Properties**.
2. Add a space and `--startreplaybuffer --minimize-to-tray` to the end of **Target**, after the closing quote.
3. Open OBS with that shortcut. To start it with Windows, press Win+R, enter `shell:startup` and put the shortcut in the
   folder that opens.

On an AMD graphics card, **Instant Replay** in AMD's own software does the same without OBS: the **Keyboard shortcut** tile
has its shortcut in the list. So does Xbox Game Bar's **Record that**.

### Lights

HoboDeck can switch and dim these itself, over your home network, with no account:

| Lights | Before you start |
| --- | --- |
| **Philips Hue** | Needs a Hue Bridge. You press its round button once, when HoboDeck asks. Rooms, zones and single lights are listed. |
| **Elgato Key Light** and others in that range | Nothing. |
| **WLED** | Nothing. |
| **Govee** | Turn on **LAN Control** in the light's settings in Govee's app. Not all of its lights have it. |

1. Open **Connections > Lights setup...** and click **Find lights**.
2. Set a square to **Light**, pick the light, and choose what a tap does: on or off, brighter, dimmer or a set brightness. **Brightness control** makes the tile work like a volume, so it can be a [slider](#volumes-and-sliders).
3. Set **When held** or **Double tap** to **Light** too if you like, for example to dim it.

If a light is not found, type its IP address into the same window. The PC and the lights must be on the same network, and a
guest network usually keeps them apart. Colours and scenes are not included; [Home Assistant](#home-assistant) can do those,
and works with many other makes.

### Live pages

A live page fills itself with a list that changes, a tile for each thing in it. Choose a page, and under the squares set **Fill empty squares** to one of:

- **Claude Code sessions:** every session open on this PC. See [Claude Code sessions](#claude-code-sessions).
- **A tile pack's list,** such as [**qBittorrent: Downloads**](#downloads-from-qbittorrent). It is there once you have added the pack.
- **Tiles from scripts:** whatever your scripts send to this page. See [Your own list](#your-own-list).

Tiles you add yourself keep their squares, and the list has the rest. When it does not all fit, the last square says **More** and turns to the rest.
A tap is always for the thing you see, even if the list has just moved.

### Downloads from qBittorrent

For qBittorrent 5. Each download shows how much is done, its speed and the time left. Tap it to stop it, and again to start it.

1. In qBittorrent, open **Tools > Options > Web UI**, turn on **Web User Interface**, and set a username and password. To keep it to this PC, set the IP address to `127.0.0.1`.
2. In HoboDeck, open **Connections > Tile packs setup...** and add `https://github.com/kghunt/HoboDeck/tree/main/packs/qbittorrent`.
3. Type in the address, which is `http://localhost:8080` unless you changed the port, and the same username and password.
4. Choose a page and set **Fill empty squares** to **qBittorrent: Downloads**.

If it says *Login refused*, check the password in the pack's settings. HoboDeck waits before it tries a wrong one again, because qBittorrent shuts out whoever keeps guessing.

### Claude Code sessions

Each session shows its name and what it is doing:

- **Needs you,** lit up, with what it is waiting for. These come first.
- **2/8** with a bar and the step it is on, when it has a list of steps. Otherwise **Working** and for how long.
- **Ready** when it has finished.

Tap one to bring the Claude window to the front. There is nothing to set up, and it covers the desktop app's Code tab and the terminal. Sessions in the cloud are not shown.
HoboDeck reads this from files Claude Code keeps on your PC, which could change in a later version of Claude Code. It changes nothing there and sends nothing anywhere but to the deck.

### Your own list

With a script, name the page after `--page`. This fills a page called *Backups*:

```powershell
$hobo = "$env:LOCALAPPDATA\Programs\HoboDeck\HoboDeck.exe"
& $hobo --tile "Photos" "OK" "12 GB copied" --page "Backups" --colour green
& $hobo --tile "Documents" "64%" "20 min left" --page "Backups" --bar 64 --seconds 600
& $hobo --tile "Photos" --page "Backups" --clear
```

They are shown by name. One given `--seconds` leaves the page when nothing more has come for it within that time. The other options are the same as for [tiles from scripts](#tiles-from-scripts).

For something with a web address that answers in JSON, a tile pack can do it without a script, and others can use it too. See [Lists](https://github.com/kghunt/HoboDeck/blob/main/docs/tile-packs.md#lists).

### Tile packs

A tile pack is a set of tiles someone has made for a website or device, shared on GitHub. Some also have a list for a [live page](#live-pages).

1. Open **Connections > Tile packs setup...**, paste the pack's link and click **Add...**
2. Check what it connects to, and choose **Yes** if you are happy with it. Type any settings it asks for.
3. Set a square to **Tile pack** and choose one of its tiles.

The [list of packs](https://github.com/kghunt/HoboDeck/tree/main/packs) has some to start with, with links to copy: service status, GitHub,
Minecraft servers, Modrinth, chess ratings, exchange rates, Discord servers, qBittorrent and space weather.

A pack has no code in it. It cannot run programs, press keys or read your files, and it can only connect to the places
you were shown. It never changes by itself: **Check for update** shows you the new one first. Still, whatever you type into a pack's
settings is sent to the places it lists, so only give a key to a pack you trust.

To make your own, see [Making a tile pack](https://github.com/kghunt/HoboDeck/blob/main/docs/tile-packs.md).

### Home Assistant

1. In Home Assistant, click your name, then **Security**, and create a **long-lived access token**.
2. In HoboDeck, open **Connections > Home Assistant setup...**, paste it with your address and click **Connect**.
3. Set a square to **Home Assistant** and pick from the list.

Lights, switches, fans, covers and players are lit while on, and a tap switches them. Scenes, scripts, buttons and
automations run. Sensors show their reading. Locks can be locked from the deck but, to be safe, not unlocked.

### Twitch

Twitch needs an app registered to you, which is free, but your account must have two-factor sign-in turned on.

1. In the [Developer Console](https://dev.twitch.tv/console/apps), register an application with the redirect
   `http://localhost` and the client type **Public**, and copy its **Client ID**.
2. In HoboDeck, open **Connections > Twitch setup...**, paste it and click **Connect**. Twitch opens in your browser;
   check the code matches and approve it. HoboDeck never sees your password.
3. Set a square to **Twitch** and choose viewers, followers, a clip, a stream marker or a message for your chat.

Clips and markers need you to be live. Messages are sent as you, only when you tap the tile.

### Steam

There is nothing to connect: HoboDeck reads the list of games Steam keeps on this PC. Set a square to **Steam** and choose
what it does.

- **Play a game:** pick one of your installed games. The tile has the game's own icon, and lights up while you play it. It
  shows when an update is waiting.
- **Close a game:** a play tile does this when you hold it, unless you had set **When held** already. It closes
  the game straight away, as its X would, so save first. If the game is still open after a few seconds, the tile says **Hold to force it**:
  hold it again to do that. A tile that closes a game with a tap asks for a second tap first.
- **Last game played,** and the three before it. Put these in a submenu for a list of recent games.
- **People playing a game** shows how many are on it now, across Steam.
- **Updates** counts the games waiting for one. Tap it for Steam's downloads.
- **Friends, library, downloads and Big Picture** open in Steam, and three more show you as online, away or invisible.

### Epic Games

There is nothing to connect: HoboDeck reads the list of games Epic's launcher keeps on this PC. (Epic has no launcher for Linux, so [there](https://github.com/kghunt/HoboDeck/blob/main/linux/README.md#games) it uses Heroic's list.) Set a square to **Epic Games** and
choose what it does.

- **Play a game:** pick one of your installed games. The tile has the game's own icon, and lights up while you play it.
- **Close a game:** a play tile does this when you hold it, unless you had set **When held** already. It works as it does
  for [Steam](#steam) games: save first, and hold it again if the tile says **Hold to force it**.
- **Last game played,** and the two before it. Epic does not keep this, so HoboDeck remembers the games it sees you play.
- **Library and store** open in Epic's launcher.

Epic does not share friends, player counts or waiting updates with other apps, so there are no tiles for those.

To bring up a page while you play a game, see [Pages for apps and games](#pages-for-apps-and-games).

### Game servers

Set a square to **Game server** and pick one from the list, which has the servers Steam remembers: your favourites, with a star,
and those you have played on. Each is asked for its name, game and player count, which takes a few seconds, and any that do not answer are left out.
Or type an address in the box below it, such as `203.0.113.5:27015`. Use the server's query port if it
has a separate one.

- The tile shows how many people are on, out of how many it holds, with the map under it. It asks the server every 15 seconds.
- It is lit while there are people on the server and room for you.
- **Tap to join** through Steam. If you are already in a Steam game, it asks for a second tap first.

It works with games that answer Steam's server list, such as *Hell Let Loose*, *DayZ* and *Counter-Strike 2* community servers. Some servers turn this off, and then
the tile says **No answer**.

### Frame rate

Set a square to **FPS** and choose **Frames per second**, **1% low** or **Frame time**. The 1% low is the rate during the slowest one in a hundred frames
of the last 30 seconds, so it shows stutter that an average hides.

On Linux it [reads MangoHud's log](https://github.com/kghunt/HoboDeck/blob/main/linux/README.md#games). On Windows, Windows itself does the measuring, as it does for tools such as PresentMon. HoboDeck adds nothing to the game and reads nothing from it. It follows the game
that [Game detection](#game-detection) finds, and measures only while the tile is on show. Extra frames made by the graphics driver may not be counted.

### Game data

Set a square to **Game data** and choose what it shows. It follows whichever of these games is running, so one page of driving
tiles suits them all. These games offer the figures to other programs themselves; HoboDeck never reads a game's memory.

| Game | Shows | Setting up |
| --- | --- | --- |
| **Counter-Strike 2** | Health, armour, ammo, money, kills and deaths, and the score, lit once the bomb is planted | Click **Set up games...**, then **Add to CS2**, and restart the game |
| **Euro Truck Simulator 2**, **American Truck Simulator** | Speed, gear, revs, fuel, speed limit, distance left and time until rest | Needs the free [scs-sdk-plugin](https://github.com/RenCloud/scs-sdk-plugin/releases), made by others: put its 64-bit `scs-telemetry.dll` in the game's `bin\win_x64\plugins` folder. To find it in Steam, right-click the game and choose **Manage > Browse local files**. Make the `plugins` folder if it is not there |
| **Forza Horizon**, **Forza Motorsport** | Speed, gear, revs, fuel and position | In the game's settings, turn on **Data Out** to `127.0.0.1`, port `47801`. In Motorsport, choose the **Dash** format |
| **BeamNG.drive**, **Live for Speed** | Speed, gear, revs and fuel | Turn on **OutGauge** to `127.0.0.1`, port `47801` |
| **Assetto Corsa**, **Assetto Corsa Competizione** | Speed, gear, revs and fuel | Nothing |
| **Elite Dangerous** | Fuel, cargo and credits | Nothing |

- Each tile names the game under the figure, such as **ETS2, limit 80 km/h**. With nothing to show, it says why, such as **CS2: set it up first**, or
  **Not in SnowRunner** for a game that does not share its figures.
- Speed, speed limit and distance left can each be shown in mph or miles. Choose the one that says so under **Show**.
- Some tiles light up as a warning: low fuel, low health, few rounds left, near the red line or over a truck's speed limit.
- The figures change about five times a second while a game is sending them.

### Calendar

Open **Connections > Calendar setup...** and paste your calendar's private iCal address; the window says where Google,
Outlook.com and iCloud keep it. Add several, one to a line, to see them together. The calendar is fetched every five
minutes, though Google can take a few hours to put new events in that address.

### Sounds

<p>
  <img src="docs/soundboard.jpg" width="60%" alt="A Soundboard page with three sound tiles: Tired, Bubba and Sparta">
</p>

| Square | Does |
| --- | --- |
| **Sound** | Plays a file: WAV, MP3, M4A, WMA, FLAC and whatever else Windows can decode. Each has its own volume, and you can cut off the start or end by dragging the handles on its shape (your file is not changed). A second tap can stop it, restart it or, for a loop, end it. Lit while playing; several can play at once. |
| **Stop all sounds** | Stops every sound tile. |

**Settings > Sounds** chooses the output. To let friends in a call hear them, use [call audio](#call-audio).

### Call audio

Lets friends in a call hear your sound tiles as well as you. HoboDeck mixes your microphone with the sound tiles and
plays the result into a virtual cable, and Discord uses the cable as its microphone.

1. Install [VB-CABLE](https://vb-audio.com/Cable/), which is free (the **Get VB-CABLE** button opens its page), and restart the PC.
2. In HoboDeck, open the **Call audio** tab, turn on **Send my microphone and sound tiles to
   calls** and choose your microphone.
3. Play a sound tile. **Going to Discord** shows what is reaching the cable, and the line under it says whether your
   call can hear it. **Hear what friends hear** plays it back to you.

HoboDeck sets Discord's microphone to the cable and turns off its noise suppression and echo cancellation, which
remove sounds that are not a voice. It puts all three back when you turn call audio off or exit. If you change them in
Discord meanwhile it leaves them alone and shows a **Fix** button. For other call apps, choose **CABLE Output** as the
microphone yourself.

| Square | Does |
| --- | --- |
| **Call audio: on / off** | Lit while your call can hear the mix; otherwise says what is wrong. |
| **Call audio: my microphone** | How loud you are, up to 200%. Tap the top half for louder, the bottom for quieter, hold to mute. |
| **Call audio: sound tiles** | The same for your sounds, without changing how loud you hear them. |

- HoboDeck has to be running for friends to hear you through the cable.
- Your voice arrives about a tenth of a second later, most of it the cable's own delay.
- If friends still cannot hear the sounds, turn off **Krisp** in Discord's voice settings. If sounds cut in and out,
  turn off automatic input sensitivity and move the slider to the left. With push to talk, they are only heard while
  you hold the key.
- If friends hear your voice twice, turn off **Listen to this device** for your microphone in Windows.

### Pages for apps and games

Under the squares, **Show with these apps** takes programs such as `photoshop.exe` or `SnowRunner.exe`, separated by
commas, or click **Add...** and pick an open app or one of your
Steam or Epic games. The deck shows that page while the app is in front, or while its
game is being played, then goes back to the page you were on (unless you changed page in the meantime).

With pages for lots of apps, turn on **Skip this page unless one of them is open**. Turning the page on the deck then leaves it out until one of its apps
or games is open, so you only go through the pages you can use.

- The page still comes up by itself when you use the app, and you can turn back to it for as long as the app is open. When the app closes, the deck goes to
  another page within a few seconds.
- On Windows an app counts as open while it has a window, even a minimised one. One with only an icon by the clock does not count. On Linux it counts as
  long as it is running.
- A **Change page** tile still goes to a skipped page, which stays until you turn the page.
- The page also shows while you are setting it up. If every page would be skipped, none is.

### Ready-made pages

HoboDeck has pages ready to add for Autodesk Fusion (on Windows), Euro Truck Simulator 2, Google Chrome, OBS Studio, SolidCraft and Visual Studio Code, and one for [Prusa printers](#prusa-printers). Each comes up by itself while its app is in front.

1. On the **Tiles** tab, click **Open... > Ready-made pages...** under the list of pages. On Linux the button is **Ready-made pages...**
2. Choose the app. You see what every tile does, such as *Extrude: E*.
3. Click **Add**. It goes after your own pages, and is yours to change.

They use the shortcuts each app comes with. If you changed yours in the app, change the tile to match. If you already have a page that shows with the same app, yours still comes up.

The list is fetched from [HoboDeck's page on GitHub](https://github.com/kghunt/HoboDeck/tree/main/pages), so more can appear without a new version. You can send in your own.

### Prusa printers

A page that shows how a print is getting on: how far it is, when it will end, how long it has taken and the temperatures. It works with printers that have PrusaLink, such as the MK4, MINI, XL and CORE One,
and reads them over your own network. It does not use Prusa Connect.

1. On the printer, open **Settings > Network** and note its address. Then open **PrusaLink** there, make sure it is enabled, and note the password.
2. In HoboDeck, click **Open... > Ready-made pages...**, choose **Prusa printer** and click **Add**.
3. It offers the tile pack the page needs. Add it, then type in the address and the password. They are stored encrypted on this PC.

- The page comes up by itself while PrusaSlicer is in front. You can also change to it like any other.
- **Progress** lights up when the printer needs attention, such as when it has run out of filament.
- The end time is the printer's own estimate. It moves if you change the speed or pause.
- There are also tiles for the next filament change and the height: set a square to **Tile pack** to choose them.
- It only shows things. It cannot start, pause or stop a print.

If the tiles say *Not allowed*, check the password. If they say *Failed*, *Offline* or *No answer*, check the address and that the printer is on. Giving the printer a fixed address in your router stops it changing.

### Backup and sharing

Use the buttons under the page list:

- **Save...** saves the page you are editing, to give to a friend, or all the pages of the deck you are working on as a backup.
- **Open... > From a file...** adds the pages in a file after yours or, for a backup, puts
  them in their place.

Your Discord, OBS, Home Assistant, Twitch and calendar details never go into these files. Webhook, value, macro and toggle
settings can hold tokens you typed, so HoboDeck asks whether to leave them out. Sound files and programs are not
included, only where they are. When you open a file, HoboDeck lists any tiles that open programs, press keys or send
web requests: only add pages from someone you trust.

### Several decks

Plug in as many decks as you like. Each has its own pages, its Discord page included, so
adding, changing or deleting a page on one leaves the others alone. Choose the deck you are working on at
the top left of the **Tiles** tab. One that is not plugged in is listed too, and shows your changes when it next is.
Click the pencil beside the list to rename the deck. To remove one you no longer use, choose it while it is not connected and click the bin. That deletes its pages and settings.

A deck starts with a copy of the first deck's pages, for you to change. **Copy or move...** puts the page you are
editing on another deck too, or instead, after the pages it has. Check its **Change page** tiles there, as the other deck
may not have the pages they go to.

Each deck also keeps its own name, start page and screen settings, under **Settings > Deck**. Turn off **Change page to suit
the app or game in use** for a deck that should stay where you put it. Decks with firmware older than 9 cannot say which
one they are, so they share the first deck's pages until updated.

### Wi-Fi

![The Wi-Fi setup window: a network, a hidden password, and a message that the deck is on Wi-Fi](docs/app-wifi.png)

A deck with firmware 19 or later can use Wi-Fi in place of the cable, so it can stand anywhere with a USB charger. Set it up once, with
the deck plugged into the PC:

1. Open **Settings** and, beside **Wi-Fi**, click **Set up...**. The list shows the networks the deck can see.
2. Pick yours, type its password and click **Connect**.
3. When it says the deck is on Wi-Fi, unplug it and plug it into any USB charger. It takes a few seconds to come back.

- While it is on Wi-Fi, a symbol in the deck's top bar shows the signal: up to three arcs, and an orange dot when it is very weak.
- The deck can only use **2.4 GHz** networks. Most routers have both kinds, often under one name.
- The PC must be on the same home network, by Wi-Fi or cable. A guest network usually keeps devices apart, so it will not do.
- Everything works as it does over USB, including firmware updates. To change its Wi-Fi settings, plug it into the PC.
- The cable comes first: plug the deck into a PC running HoboDeck and it uses that, then goes back to Wi-Fi when you unplug it.
- A deck works over Wi-Fi with one PC, the last one that set it up.
- The link is encrypted, with a new key made for each setup and passed down the cable. HoboDeck does not keep your Wi-Fi password. The
  **deck does, unencrypted**, so click **Turn off** before you give the deck away, which makes it forget the network.

### With the PC off

<p>
  <img src="docs/offline-clock.jpg" width="60%" alt="The deck with the PC off, showing a large clock at 18:45 and the date, Sun 27 Dec">
</p>

A deck with firmware 25 or later can stay useful while the PC is off or asleep. On the **Settings** tab, beside **With the PC off**, choose:

- **Screen off:** as it comes. The deck shows its logo for a minute, then turns its screen off.
- **A clock:** a large clock and the date.
- **Page: ...** one of the deck's pages, with the tiles that the deck can run by itself. The others are left out.

These tiles work without the PC:

| Tile | Without the PC |
| --- | --- |
| **Clock** and **Date** | As usual. |
| **Light** | WLED and Elgato Key Light, with brightness controls and sliders. Hue and Govee need the PC. |
| **Webhook** | An `http://` address with no headers of its own, such as a [Home Assistant webhook](https://www.home-assistant.io/docs/automation/trigger/#webhook-trigger), which needs no token. |

- The deck needs power of its own, such as a USB charger. Many PCs turn their USB ports off when they shut down.
- Lights and webhooks need the deck to be set up for [Wi-Fi](#wi-fi), even if it normally uses the cable. The clock does not, but without Wi-Fi it forgets the time if the deck loses power.
- It takes up to half a minute to change over after the PC has gone. The usual page comes back by itself when HoboDeck does.
- Holds and double taps need the PC.
- **Keep the screen on then** is on to begin with. Turn it off to have the screen go dark after a minute, and touch it to see it again.
- The page, with its lights' and webhooks' addresses, is **kept on the deck, unencrypted**, like your Wi-Fi password. Choose **Screen off** before you give the deck away, which clears it.

### CPU temperature and fans

Windows only lets a driver read these, so they need two extra steps:

1. Install the free [PawnIO](https://pawnio.eu) driver (the tile editor has a **Get PawnIO** button).
2. Turn on **Start as administrator** in **Settings**. HoboDeck then starts with admin rights at
   sign-in, through a scheduled task instead of the Startup shortcut.

The readings come from [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor), which
comes with HoboDeck as the `.dll` files beside it; see `companion/lib/THIRD-PARTY-NOTICES.txt`.

## Updates

HoboDeck checks GitHub for a new release a minute after it starts and then once a day, and shows a notification
when there is one. Click it, or **Update to ...** in the tray menu, to see what is new and choose **Update now**,
**Later** or **Skip this**. It downloads the release from this repository, checks it against GitHub's checksum,
swaps in the new files and restarts, with admin rights if it had them. If the deck needs new firmware, it
offers that next. If anything goes wrong, the version you had stays, and it offers the release page instead.

## Screen

**Settings > Screen** switches between landscape and portrait, either way up, and sets the brightness. Each deck
keeps its own screen settings, on the deck and on the PC.

The HoboDeck logo shows when the deck switches on, and stays until the PC app connects. With no PC, the screen
turns off after a minute; tap it to wake it.

CYD boards are sold with two different display chips:

- If dark colours look white, toggle **Invert colours**.
- If colours look pale or muted, set **Colours** to **Washed-out fix**, then try the others in the list. Boards
  that need inverted colours often need this too.

## Case

![HoboDeck in its printed case](docs/case.jpg)

The [case](case) folder has a snap-fit case and a separate stand for the USB-C version of the board:

- `HoboDeck-front.stl` and `HoboDeck-back.stl`: the case. It needs no screws. Hook the back in along one long
  edge and press the other until it snaps. The two small holes are for pressing BOOT and RST with a paperclip.
- `HoboDeck-stand.stl`: holds the case at an angle, in landscape or in portrait with the cable at the top. Four
  recesses underneath take 10 mm stick-on rubber feet.
- `HoboDeck-case.sc`: the editable design, for [SolidCraft](https://github.com/tangency-labs/solidcraft).

The files are already the right way up for printing and are designed to print without supports. PETG suits the
front and back, because the snap has to flex. The micro-USB port and SD card slot are covered.

## Game detection

The current game is the last foreground app that is in a game library folder (Steam, Epic, Xbox, GOG, Riot,
EA, Ubisoft, Battle.net), or that is playing sound and fills the whole screen without a title bar.
To correct it, exit the tray app and edit `hobodeck.json`: add exe names without `.exe` to `Games` or `NotGames`.

## Privacy

Everything stays on your PC, in `hobodeck.json` beside the exe: your settings, tiles, the volumes you set, and
your Discord Client Secret, OBS password, Home Assistant and Twitch tokens, Hue key, tile pack settings and calendar addresses (encrypted for your
Windows account). Headers in webhook tiles, such as tokens, are
saved as you typed them. With call audio on, your microphone
goes only to the virtual cable; nothing is recorded. HoboDeck only goes online for:

- Discord, through the Discord app on your PC;
- OBS, at the address in OBS setup, which is this PC unless you change it;
- Home Assistant and Twitch, if you set them up, and the calendar addresses you give it;
- the places your tile packs connect to, which you are shown before you add one, and GitHub to get the pack;
- your lights, if you set them up, over your home network only;
- [Open-Meteo](https://open-meteo.com), for weather tiles: it is sent the town you search for and its position;
- Steam, for tiles that show how many people are playing a game: it is sent the game's number and nothing about you;
- the servers you choose for game server tiles, which you also join when you tap;
- the update check, an ordinary request for this repository's latest release;
- the addresses you put in ping, value and webhook tiles.

With a Discord message alert, HoboDeck sees the notifications Discord gives you. They are shown on the deck and forgotten, never saved. To say where a message came from, it asks Discord for the names of its
channel and server. Turn off **Show what the message says** to show only who wrote and where.

With a live page of Claude Code sessions, HoboDeck reads the files Claude Code keeps on your PC about its sessions, and shows their names and steps on the deck. They are not saved or sent anywhere else.

With a game data tile, HoboDeck listens for games on port 47801, from this PC only.

With [Wi-Fi](#wi-fi) on, HoboDeck also looks for your deck on your home network. If you choose something for it to show [with the PC off](#with-the-pc-off), a deck on Wi-Fi
gets the time from `pool.ntp.org` or `time.google.com`.

Never share `hobodeck.json` or `hobodeck.log` (it lists Discord user IDs).

## Troubleshooting

- **No deck found:** try another USB cable (some only charge) and port. The board's USB chip is a CH340; Windows
  usually installs its driver by itself.
- **"The deck did not enter install mode":** click **Install** again, and when it says so, hold BOOT on the board, tap RST, then let go of BOOT.
- **The deck does not come back over Wi-Fi:** see what it says under its logo. **Joining** means it cannot reach your network. **Waiting for the PC
  app on Wi-Fi** means it can, but the PC cannot reach it: check that both are on the same network and that it is not a guest one. If you
  set the deck up with another PC since, set it up again with this one.
- **Colours look wrong or washed out:** see [Screen](#screen).
- **CPU temperature or fans show nothing:** check PawnIO is installed and HoboDeck was started as administrator.
- **A shortcut does nothing in a game:** some games ignore keys sent by other programs while they run as
  administrator; start HoboDeck as administrator too.
- **The wrong game is picked:** see [Game detection](#game-detection).

## Uninstalling

If you used the installer, uninstall HoboDeck in Windows' **Settings > Apps**. That closes it and stops it starting with
Windows, but leaves your settings in `%LOCALAPPDATA%\Programs\HoboDeck`, which you can delete.

If you unzipped it, turn off **Start with Windows** in **Settings**, which removes the startup shortcut or the administrator task,
whichever is in use. Then choose **Exit** and delete the folder. To use the board for something else, flash
other firmware over it.

## Building from source

1. Compile `HoboDeck.ino` for "ESP32 Dev Module" into `build\`, with TFT_eSPI (its `User_Setup.h` set
   for the CYD) and XPT2046_Touchscreen.
2. Run `companion\build.ps1`, adding `-Zip` to make `release\HoboDeck.zip` and the installer, `release\HoboDeck-Setup.msi`. It uses
   only what is built into Windows, puts the firmware and the icon inside the exe, and the libraries beside it. Exit the tray app first.
3. For a release, raise `Version` in `companion/Updater.cs` to match the new tag, commit, and push a `v*` tag;
   GitHub Actions publishes them with `release/NOTES.md` as the notes.

`HoboDeck.exe --demo` shows made-up people. `companion/icon/MakeIcon.cs` redraws `HoboDeck.ico`.

## Licence

MIT, see `LICENSE.txt`. The firmware also includes the Arduino core for ESP32 (LGPL 2.1), TFT_eSPI and
XPT2046_Touchscreen, under their own licences; the tray app includes LibreHardwareMonitor and the libraries it
uses, listed in `companion/lib/THIRD-PARTY-NOTICES.txt`. HoboDeck is not affiliated with Discord, Twitch, Home
Assistant, AMD, Microsoft or Valve.
