# Tile packs

More tiles for HoboDeck. These need HoboDeck 1.33 or later on Windows, or 1.34 or later on Linux.

To add one, copy its link, open **Connections > Tile packs setup...** in HoboDeck, paste it and click **Add...**. Then set a square
to **Tile pack** and choose one of its tiles.

| Pack | What it shows | Link to copy |
|---|---|---|
| **Chess ratings** | A player's rating on Chess.com or Lichess. | `https://github.com/kghunt/HoboDeck/tree/main/packs/chess` |
| **Discord server** | How many people are online in a Discord server that has its widget turned on. | `https://github.com/kghunt/HoboDeck/tree/main/packs/discord-server` |
| **Exchange rates** | What one currency is worth in another, from frankfurter.dev. Updated on working days. | `https://github.com/kghunt/HoboDeck/tree/main/packs/exchange-rates` |
| **GitHub** | Stars, open issues and the latest release of a public repository. | `https://github.com/kghunt/HoboDeck/tree/main/packs/github` |
| **Minecraft server** | Who is on a Minecraft Java server, from mcsrvstat.us. | `https://github.com/kghunt/HoboDeck/tree/main/packs/minecraft` |
| **Modrinth** | Downloads and followers of a mod or pack on Modrinth. | `https://github.com/kghunt/HoboDeck/tree/main/packs/modrinth` |
| **Prusa printer** | A print's progress, end time, time so far and temperatures, from a Prusa printer on your network. Needs HoboDeck 1.38 or later. | `https://github.com/kghunt/HoboDeck/tree/main/packs/prusa` |
| **qBittorrent** | Your downloads as a page that fills itself, each with its progress. Tap one to stop or start it. Needs HoboDeck 1.43 or later and qBittorrent 5. | `https://github.com/kghunt/HoboDeck/tree/main/packs/qbittorrent` |
| **Service status** | Whether Discord, Twitch, Epic Games, GitHub or Cloudflare is having problems. Lights up while an incident is open. | `https://github.com/kghunt/HoboDeck/tree/main/packs/service-status` |
| **Space weather** | Solar and radio conditions for radio amateurs and aurora watchers, from NOAA. | `https://github.com/kghunt/HoboDeck/tree/main/packs/space-weather` |

None of these needs an account or a key, except that **Prusa printer** needs the password the printer shows and **qBittorrent** the one you give its Web UI.

- **Discord server:** only works for servers with **Enable Server Widget** turned on in their server settings. To copy a server's ID, turn on
  **Developer Mode** in Discord's settings, then right-click the server.
- **Prusa printer:** the easy way is the ready-made page. See [Prusa printers](../README.md#prusa-printers).
- **qBittorrent:** see [Downloads from qBittorrent](../README.md#downloads-from-qbittorrent).
- **Space weather:** the three storm tiles use NOAA's scales, from 0 for none to 5 for extreme, and light up from 1.

Apart from your own printer and qBittorrent, these packs only show things that the services above make public. HoboDeck is not connected with any of them.

## Adding yours

See [Making a tile pack](../docs/tile-packs.md). To have it listed here, open a pull request that adds a folder with your
`hobodeck-pack.json` in it and a row in the table above, or keep it in your own repository and share the link yourself.
