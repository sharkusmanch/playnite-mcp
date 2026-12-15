# How Steam installs work

## Why not just use Playnite?

Playnite's install action for a Steam game opens Steam's install dialog, which someone at the PC has to confirm. An assistant can't click it, so for games from Playnite's Steam library add-on the server talks to the Steam client directly:

- install: `steam.exe -ifrunning -silent +app_install <appid> <library index>`
- uninstall: `steam.exe -silent -console +app_uninstall <appid>`

These are console commands of the Steam client, not a documented or supported Valve API, and Valve could change them at any time. Steam has to be running. The tools check, say so if it isn't, and never start Steam themselves.

## Choosing a library

Steam numbers its libraries in `libraryfolders.vdf`, and `+app_install` takes that index. The server chooses in this order:
1. the `steam_library` the assistant asked for;
2. the **Default Steam library** setting;
3. the library with the most free space.

A requested or default library that matches nothing is refused rather than quietly replaced, because a game landing on the wrong drive is hard to notice and slow to fix. A drive becomes a choice only once it's a library in Steam.

## Keeping Playnite in step

Playnite's Steam add-on only watches installs it started itself. Without help, a game installed this way would stay "not installed" in Playnite until the next library update. So for each Steam install or uninstall, the server watches what the Steam add-on watches: the game's `appmanifest_<appid>.acf` and Steam's `logs\content_log.txt`.
- **Install:** checked every 10 seconds for up to 6 hours.
- **Uninstall:** checked every 5 seconds for up to 5 minutes.

When Steam is done, the server updates the game the way Playnite does when an add-on reports a result: *installing* or *uninstalling* is cleared, *installed* is set or cleared, and the install folder is set or emptied. A failed or cancelled install only clears *installing*.

Steam rewrites these files while it works, so reads are defensive:
- A manifest Steam is still writing, or holding open, is read again on the next check.
- A manifest only counts as gone after two checks in a row.
- An install that leaves no game folder, or lands in `steamapps\music`, isn't marked installed, because the Steam add-on would undo it.

Saving the settings keeps the watchers running, and closing Playnite stops them. Steam carries on, and Playnite's next library update picks up the result.

## Is it done? Is it moving?

The manifest records `BytesDownloaded` and `BytesStaged` (written to disk) against their totals, and state flags. One reading can't tell a slow phase from a stuck one, so `get_install_status` remembers each game's previous reading:
- **Progressing** means downloaded plus staged bytes grew. Staging counts, because Steam often stops downloading while it writes files, and that isn't a stall.
- **Byte movement decides.** The flags only explain a lack of movement: paused or queued, not running, or running with no bytes for 3 minutes (stalled). Their exact meaning isn't documented by Valve.
- **The first reading can't judge**, so `progressing` is null until there's a second one. `wait_seconds` takes both readings in one call.

## Known limits

- A game that shows a EULA or another prompt before installing may wait for someone at the PC. This hasn't been tested.
- An uninstall leaves behind files the game created itself in its folder.
- An uninstall is refused while Steam reports the game running, even if it was started outside Playnite.
