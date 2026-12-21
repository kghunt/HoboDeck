**New: automatic update check.** HoboDeck now checks GitHub for a new release a minute after it starts and then once a day. When there is one, it shows a notification and an **Update to ...** item in the tray menu, with the release notes and **Update now**, **Later** or **Skip this**. Updating downloads the release from this repository, checks it against GitHub's checksum, swaps in the new HoboDeck.exe and restarts. **Check for updates** in the tray menu checks straight away.

**To update from an earlier version** (this once by hand; from v1.7 on, HoboDeck offers updates itself)

1. Exit HoboDeck from its tray icon and replace `HoboDeck.exe` with the one in the zip. Keep `hobodeck.json` beside it, as it holds your settings. If you turned on **Start as administrator**, exit it from the tray icon (or end it in Task Manager) before replacing the file.
2. Run it. If you are coming from v1.4 or earlier, choose **Install firmware on deck...** from the tray menu.

**New to HoboDeck?** Unzip it into a folder of its own, run `HoboDeck.exe`, and follow the README.

Needs 64-bit Windows. The Discord page needs the Discord desktop app. The exe is not signed, so Windows may warn about an unknown publisher. `THIRD-PARTY-NOTICES.txt` lists the licences of the built-in libraries.
