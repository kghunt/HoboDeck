**New: temperature tiles.**

- **GPU temperature** comes straight from the graphics driver, the same reading Task Manager shows. Nothing else to install.
- **CPU temperature** is read from the processor through [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor), which is built into HoboDeck.exe. Windows only lets a driver read it, so it needs two steps once:
  1. Install the free [PawnIO](https://pawnio.eu) driver ([installer](https://github.com/namazso/PawnIO.Setup/releases/latest)).
  2. Choose **Start as administrator (for CPU temp)** in the tray menu and allow the Windows prompt. HoboDeck then starts with admin rights at sign-in, through a scheduled task instead of the Startup shortcut.

  Until then the tile says **No driver** or **Needs admin**.

**Fixed:** deleting the last page in the tile editor no longer crashes HoboDeck.

**To update from an earlier version**

1. Exit HoboDeck from its tray icon and replace `HoboDeck.exe` with the one in the zip. Keep `hobodeck.json` beside it, as it holds your settings.
2. Run it. If you are coming from v1.2 or earlier, choose **Install firmware on deck...** from the tray menu. v1.3 decks need no firmware update.

**New to HoboDeck?** Unzip it into a folder of its own, run `HoboDeck.exe`, and follow the README.

Needs 64-bit Windows. The Discord page needs the Discord desktop app. The exe is not signed, so Windows may warn about an unknown publisher. `THIRD-PARTY-NOTICES.txt` lists the licences of the built-in libraries.
