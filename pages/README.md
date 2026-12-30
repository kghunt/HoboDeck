# Ready-made pages

Pages of tiles for well-known apps. Each comes up on the deck by itself while its app is in front.

To add one, open the **Tiles** tab in HoboDeck, click **Open...** under the list of pages and choose **Ready-made pages...**. It shows what every
tile does before you add it. After that it is your own page: change what you like, or have the deck skip it while the app is closed. This needs HoboDeck 1.36 or later.

| Page | For | What is on it |
|---|---|---|
| **Autodesk Fusion** | Windows | Extrude, Press Pull, Fillet, Hole, the sketch tools, Joint, Move, Measure |
| **Euro Truck Simulator 2** | Windows, Linux | Speed and limit, distance left, time until rest, fuel, gear, and the lights, wipers, beacon and cruise control. Needs a [free plugin](https://github.com/kghunt/HoboDeck/blob/main/README.md#game-data) |
| **Google Chrome** | Windows, Linux | Back, forward, tabs, reload, find, downloads and Chrome's volume |
| **OBS Studio** | Windows, Linux | Stream, record, pause, replay buffer, save replay and stream health |
| **Prusa printer** | Windows, Linux | Progress, end time, time so far, temperatures and the print's name. Needs HoboDeck 1.38 or later |
| **SolidCraft** | Windows, Linux | Extrude, Press Pull, Fillet, Hole, the sketch tools, views, Joint, Move, Measure |
| **Visual Studio Code** | Windows, Linux | Commands, files, search, run, breakpoints, definitions, source control |

The shortcuts are the ones each app comes with, from its maker's own help pages or the app itself. If you changed yours in the app, change the tile to match.
HoboDeck is not connected with any of these apps' makers.

## Adding yours

1. Make the page in HoboDeck, with **Show with these apps** filled in.
2. Click **Save... > This page...** and leave out private settings if it asks.
3. Open a pull request that adds the `.hobodeck` file to this folder, an entry in `index.json` and a row in the table above. `On` in the entry lists
   `windows` or `linux` if it is only for one of them. Say where the shortcuts are from.

A page can use tiles from a pack in this repository's [packs](../packs) folder: give its link as `Pack`, and put `windows 2` and `linux 2` in `On`, as versions before 1.38 cannot add it.

Please use only shortcuts, volumes and HoboDeck's own tiles, not ones that open programs, run several steps or call web addresses.
