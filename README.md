<p align="center">
  <img src="src/PlayniteMcp/icon.png" width="96" alt="Playnite MCP Server icon">
</p>

# Playnite MCP Server

> **Fork of [tinonitsoft/playnite-mcp](https://github.com/tinonitsoft/playnite-mcp).** It has its own add-on ID (`PlayniteMcpFork_91541e68-421b-45d8-9e16-aa33d1ff269b`), so Playnite treats it as a separate add-on and never offers upstream's updates over it. Don't run it alongside upstream: both default to port 39821.

A [Playnite](https://playnite.link) extension that runs a local [Model Context Protocol](https://modelcontextprotocol.io) (MCP) server, so AI assistants such as Claude Code, Claude Desktop, LM Studio or Open WebUI can search and organize your game library live.

Ask things like:

- *"Do I already own Hades?"* (handy before you buy it again)
- *"Recommend an unplayed RPG from my backlog with a critic score above 85."*
- *"What have I played in the last two weeks, and for how long?"*
- *"Which of my installed games haven't I touched in a year?"*
- *"Tag everything by FromSoftware as 'Soulslike'."* (requires write access, see below)

## Features

- **Live access:** the assistant queries Playnite's database directly, so answers always reflect your current library.
- **Built for large libraries:** search supports filters, sorting and paging and returns compact rows, so thousands of games don't flood the assistant's context.
- **Local and authenticated:** by default the server listens on `127.0.0.1` only, and every request needs an access token. A *Listen addresses* setting can also open it to another network, such as a tailnet, with read tools only by default. A separate read-only token gives clients the read tools and nothing else.
- **Read-only by default:** write tools exist but refuse to run until you enable *Allow modifications*. While writes are off, the assistant tells you how to turn them on instead of claiming it can't do it. Installing, uninstalling and starting games needs a second setting, *Allow game control*.

## Similar projects

- **[Playnite Bridge](https://github.com/rollacode/playnite-bridge)** is a much broader plugin: a REST API with 50+ endpoints (including launching, installing and deleting games, and running arbitrary C# inside Playnite), library sync across PCs, artwork sync and Xbox-button integration for handhelds. AI assistants use it through a pasted "skill" text or a generated config. Choose it if you want automation and multi-PC sync.
- **[nonnname/playnite-mcp](https://github.com/nonnname/playnite-mcp)** is another native MCP server, with list, search, details and game launching, and no authentication or write tools.

This extension stays deliberately narrow: a native MCP server for asking about and organizing your library, with token authentication, writes off by default, no code execution, and installing, uninstalling and starting games behind a separate setting that is off by default, plus a health check that tells you when a library integration has stopped importing.

## Installation

1. Build a package with `./scripts/pack.ps1` (see *Building from source*); it is written to `dist/`.
2. Double-click it, or drag it onto the Playnite window, and confirm the installation.
3. Restart Playnite.

Requires a current Playnite 10 release (SDK 6.18 or newer).

## Connecting an assistant

Open **Playnite > Add-ons > Extensions settings > Generic > Playnite MCP Server**. The settings page shows the server status and ready-to-copy configuration for each client, including your port and access token.

### Claude Code

Run the command from the settings page. It looks like this:

```sh
claude mcp add --transport http --scope user playnite http://127.0.0.1:39821/mcp --header "Authorization: Bearer YOUR_TOKEN"
```

`--scope user` makes the server available in all your projects. Check the connection with `claude mcp get playnite`.

### Claude Desktop

Claude Desktop starts local servers as processes, so it connects through the [`mcp-remote`](https://www.npmjs.com/package/mcp-remote) bridge. This requires [Node.js](https://nodejs.org) 18 or newer. Open **Settings > Developer > Edit Config**, add the snippet from the settings page to `claude_desktop_config.json`, and restart Claude Desktop:

```json
{
  "mcpServers": {
    "playnite": {
      "command": "npx",
      "args": ["-y", "mcp-remote", "http://127.0.0.1:39821/mcp", "--header", "Authorization:${AUTH_HEADER}"],
      "env": { "AUTH_HEADER": "Bearer YOUR_TOKEN" }
    }
  }
}
```

Keep `Authorization:${AUTH_HEADER}` exactly as written: `mcp-remote` fills in the variable itself, and leaving out the space avoids argument quoting problems on Windows.

### LM Studio, Cursor and other `mcp.json` clients

Clients that support HTTP servers in an `mcp.json` file (for LM Studio: **Program > Install > Edit mcp.json**) take this form:

```json
{
  "mcpServers": {
    "playnite": {
      "url": "http://127.0.0.1:39821/mcp",
      "headers": { "Authorization": "Bearer YOUR_TOKEN" }
    }
  }
}
```

### Open WebUI

Add an MCP server of type *Streamable HTTP* with the URL `http://127.0.0.1:39821/mcp` and bearer authentication with your token. This only works if Open WebUI runs directly on the same Windows machine. A Docker container can't reach a server that listens on `127.0.0.1` of the host; see *Reaching the server from other machines* below.

## Tools

### Read

| Tool | Description |
|---|---|
| `get_library_stats` | Total, installed, hidden and favorite counts, total playtime, and counts by source, platform and completion status. |
| `search_games` | Filter by name, source, platform, genre, tag, feature, completion status, developer, publisher, series, category, installed/favorite/hidden, playtime, last played, release year and user/critic/community score. Sort by name, playtime, last played, added, release date or score, with paging. Extra fields on request, or only the fields named in `fields` (`["name"]` to collect ids cheaply). |
| `get_game` | Full details for up to 25 games: description as plain text, notes, developers, publishers, series, tags, features, release date, scores, links and install info. |
| `fetch_metadata` | Asks your metadata add-ons (IGDB, Steam Store, ...) or a game's own library add-on what they have for up to 10 games, without changing anything. Values come back under `update_game_metadata`'s argument names, and images as URLs or paths for `set_game_image`, so the assistant applies only what you want through the journaled write tools. Values equal to the game's current ones are left out. Without a source it lists the sources and their fields. Add-ons run as in Playnite's automatic download (background mode, never the UI thread) with a per-game time limit; IGDB backgrounds are skipped when IGDB is set to let you pick, because that opens a dialog. |
| `list_values` | The values used in your library for a field (genres, tags, sources, ...) with game counts, so the assistant uses your exact names. |
| `get_recently_played` | Games by last played date, optionally within the last N days. |
| `get_most_played` | Games by playtime. |
| `list_filter_presets` | Saved filter presets in Playnite's order, with their filters in readable form, game counts and which one is active. |
| `list_import_exclusions` | Playnite's import exclusions (games a library add-on finds but Playnite skips): name, store game id and library, filtered by library or text, with paging. |
| `find_duplicates` | Groups of games that are probably one game in several places (Steam and Xbox copies, a manual entry next to an import), each with why it matched (same name, spelling, platform tag, edition suffix, year in the name, ...), a confidence that release years raise or lower (low when years or platforms differ, or when a year in brackets has no release date to confirm it), and the playtime and install state of every copy. `match` chooses how much of a name is ignored: `exact_name`, `normalized` (default: also platform tags, edition suffixes such as *Definitive Edition* or *GOTY*, a year in brackets, a leading *The*, Roman numerals) or `loose` (also *Remastered*, *Remake*, *HD*). Scoped by a `filter` of `search_games` filters; paged by group. |
| `find_metadata_gaps` | Games missing a cover, background, icon, description, genres, release date, developers or publishers (or platforms, features, series, age ratings, links and scores on request), with counts overall and per source and a paged list of games with what each lacks. `check_files` also finds images whose file is gone from disk. Scoped by a `filter`. |
| `get_library_health` | Problems Playnite only reports quietly: library integrations whose latest import failed (for example an expired Steam login), add-ons with updates available, current notifications, and when each source last recorded play. The server asks assistants to run it once per conversation and mention problems only when there are any. |
| `get_playnite_info` | This installation, for comparing machines: Playnite version, desktop or fullscreen mode, portable and offline mode, themes, language, startup, import and update settings, installed extensions with versions and disabled state, and library plugins with game counts. Optionally only some sections. |
| `get_running_game` | Games running, launching, installing or uninstalling right now, so an assistant can check whether you are playing before doing something disruptive. |
| `list_emulators` | Configured emulators: whether the install folder exists, built-in and custom profiles with their platforms (custom ones with executable and arguments; scripts are named, not shown), and the game scanners with their folders. |
| `get_install_status` | Without ids: Steam's libraries with free space and which one `install_game` uses by default. For up to 25 games: Playnite's install state (installed, installing, uninstalling, running, folder), and for Steam games what the Steam client says: state flags, bytes downloaded of the total, library, and the latest line about the game in Steam's content log. `progress` answers `done` (installed, nothing running) and `progressing`: true when bytes were downloaded or written since the previous call, false when paused, not running or stalled (no bytes for 3 minutes), null until there are two readings; with the rate and a one-line `summary`. `wait_seconds` (up to 300) waits for the installs to finish, returning as soon as they do, and measures progress over the wait. See *Game control*. |

### Write (require *Allow modifications*)

**Choosing games.** Most write tools that change games take up to 200 game ids (`set_game_image` one, `remove_games` ten). Instead of ids, those tools except `append_note` take a `filter` with the same filters as `search_games`, plus the `selection` that `search_games` returned for it: a fingerprint of exactly which games matched. If any game has joined or left the match since, nothing changes, so an agent only changes games it was shown. Filters with empty values, or that match every visible (or every hidden) game, are refused. At most 5,000 games per call, and the hourly limit still applies. Journal entries of one call share a `call` id. `update_game_metadata` also takes `updates`, a list of `{id, ...fields}` entries, to give each game its own values in one call.

Each call reports which games were updated, unchanged, failed to save or not found. Lists of more than 20 games are cut to their first 10, with the full count; the change journal lists every game. A game that fails to save keeps its previous values.

- **Change limit:** at most 500 game changes per rolling hour by default (*Most game changes per hour* in the settings; 0 means no limit). A call that could go over the limit is refused before anything changes.
- **Change journal:** every change is appended to `changes.jsonl` in the extension's data folder (`%APPDATA%\Playnite\ExtensionsData\91541e68-421b-45d8-9e16-aa33d1ff269b`), with the tool, game, time and the old and new value, so changes can be undone by hand. Above 5 MB it moves to `changes.1.jsonl`.
- Turning *Allow modifications* off also stops writes that were already waiting to run.
- **Backups:** Playnite deletes an image when it is replaced and a game's images when it is removed. Before that, `set_game_image` and `remove_games` copy the files, and the game's stored data for a removal, to `backups\<game id>\` next to the journal; the journal and the tool result name the copies. A replaced image can be restored by passing its copy to `set_game_image`; a removed game has to be re-added by hand from its `game.json` for now. Backups are never deleted automatically.

| Tool | Description |
|---|---|
| `set_completion_status` | Set the completion status (Playing, Beaten, Completed, ...). |
| `add_tags` / `remove_tags` | Add up to 20 tags of at most 100 characters (missing ones are created and count as changes) or remove them. |
| `set_favorite` / `set_hidden` | Mark or unmark games as favorite or hidden. |
| `set_user_score` | Set your own score (0-100) or clear it. |
| `append_note` | Add text to a game's notes, keeping the existing notes. |
| `update_game_metadata` | Change name, sort name, description, release date, community and critic score, links, developers, publishers, genres, categories, features, series, platforms, age ratings and regions. Only the fields given change; list fields replace the whole list and missing values are created. Name, sort name, description and links are set one game per call. New links must be web or store links (http, https, steam, ...), because Playnite opens links when clicked; other links a game already has are kept. The journal's `before` value is in the same shape as the arguments, so passing it back undoes the change. |
| `set_game_image` | Set or remove the cover, background or icon of one game, from an http(s) URL or a full local path (PNG, JPEG, GIF, BMP, WebP or ICO, up to 20 MB). Addresses of this PC (loopback and its own LAN, VPN and tailnet addresses), link-local and unique-local addresses are refused, also after redirects; network (UNC) paths are refused. |
| `remove_games` | Remove up to 10 games from the library. Refused if any is installed or running. Can add library games to Playnite's import exclusions so the next library update does not bring them back. |
| `save_filter_preset` | Create a filter preset or change one: each filter key given replaces that condition, `null` removes it, the rest stay (or `replace_filter`). Also name, sorting, grouping and fullscreen quick selection. The previous version is journaled. |
| `delete_filter_presets` | Delete up to 10 filter presets; games are not changed. Each deleted preset is journaled in `save_filter_preset`'s form, so it can be re-created. |
| `add_import_exclusions` / `remove_import_exclusions` | Add up to 50 import exclusions (store id and library add-on), so library updates skip those games, or remove them by id so the next library update imports the games again. Games already in the library are not removed. Each removed exclusion is journaled in `add_import_exclusions`' form, so it can be re-added. |
| `update_library` | Runs Playnite's library update, like *Menu > Update game library*: imports new games and refreshes install state from library add-ons, and runs the emulator scanners. `libraries` limits it to some add-ons (one after another), `emulated` turns the scanners on or off, and `wait_seconds` waits for the result and lists the games added. It runs in Playnite's background task with its progress bar, metadata download for new games and add-on events; `get_running_game` shows its progress and, afterwards, what it added. The SDK has no call for this, so it uses Playnite's own code; see *Playnite internals* below. |
| `apply_filter_preset` | Changes the view, not the library: shows a filter preset in Playnite's library view and reports the preset that was active before. Applying the active preset again shows edits made with `save_filter_preset` (Playnite itself ignores re-applying the active preset). |
| `select_games` | Changes the view, not the library: selects up to 50 games in the library view, for example to show what an assistant just changed. Games the current filter hides can't be shown and are reported as `not_shown`. In fullscreen mode only the first game is selected. |

### Game control (require *Allow modifications* and *Allow game control*)

*Allow game control* is a separate setting, off by default. These tools act on the PC rather than the library, so they need both settings and the full-access token. While either setting is off, the tools stay listed with a `[Disabled: ...]` note and refuse to run with a message that tells you where to turn them on. Each game counts as one change against the hourly limit and is journaled in `changes.jsonl`.

| Tool | Description |
|---|---|
| `install_game` | Install up to 10 games. Refused for games that are installed or already installing. |
| `uninstall_game` | Uninstall up to 5 games. **This deletes the game's files.** Launchers and cloud sync usually keep saves, but that is not guaranteed. Refused for running or launching games. |
| `start_game` | Start an installed game, as if you clicked Play. Refused while another game is running or launching, unless `allow_while_running` is true. |

**Steam games** (from Playnite's Steam library add-on) are installed and uninstalled through the running Steam client, without any dialog:

- install: `steam.exe -ifrunning -silent +app_install <appid> <library index>`
- uninstall: `steam.exe -silent -console +app_uninstall <appid>`

These are console commands of the Steam client, not a documented or supported Valve API, and Valve could change them at any time. Steam has to be running. If it isn't, the tools say so; they never start Steam. `install_game` takes an optional `steam_library`, a path or drive letter from Steam's `libraryfolders.vdf`; without one it uses the **Default Steam library** setting (a drive letter or library folder), or, when that is empty, the library with the most free space, and reports which one it chose and why. A default that matches no library is refused instead of falling back to another drive. `get_install_status` without ids lists Steam's libraries with their free space and the default. A drive only becomes a choice once it is a library in Steam (Settings > Storage). An uninstall leaves behind files the game created itself in its folder.

Playnite's Steam add-on only watches installs it started itself. So for each Steam install or uninstall, the server watches Steam's `appmanifest_<appid>.acf` and `logs\content_log.txt` the way the add-on does: every 10 seconds for up to 6 hours for an install, and every 5 seconds for up to 5 minutes for an uninstall. When Steam is done, it updates the game in Playnite the way Playnite does when an add-on reports the result: *installing* or *uninstalling* is cleared, *installed* is set or cleared, and the install folder is set or emptied. While an install runs, the game shows as installing. A failed or canceled install only clears *installing*. A manifest Steam is still writing or holding open is read again on the next check, and a manifest counts as gone only after two checks in a row. An install that leaves no game folder (or lands in `steamapps\music`) is not marked installed, as the Steam add-on would undo it. Saving the settings keeps the watchers running; closing Playnite stops them. Steam carries on, and Playnite's next library update picks up the result. An uninstall is also refused while Steam reports the game running, even if it was started outside Playnite.

**Untested:** a game that shows a EULA or another prompt before it installs may wait for someone at the PC.

**Other launchers** (Epic, GOG, Xbox, emulators, ...) go through Playnite's own install, uninstall and play actions. The launcher, or Playnite itself (for example to ask which play action to use), may show a dialog on the PC that someone has to answer there. If Playnite is still waiting after a few seconds, the call returns `waiting_for_confirmation` with `needs_confirmation: true` and leaves the remaining games of that call alone. Until that request finishes, further install, uninstall or start calls for the same game are refused, so a repeated call never asks Playnite twice.

### Playnite internals

`update_library` calls Playnite's own `MainViewModelBase.UpdateLibrary` through reflection, because the SDK has no library update. The members it needs are listed in `LibraryUpdater.Contract` (src/PlayniteMcp/Tools/LibraryUpdateTools.cs). If a Playnite version lacks any of them, the tool refuses and names what is missing; everything else keeps working.

`PlayniteInternalsContractTests` reads the real `Playnite.dll` (as metadata, so its 32-bit build is no obstacle) and fails if any contract member is gone or has changed. Locally it uses the installed Playnite, or the folder in `PLAYNITE_DIR`. CI downloads the Playnite release the extension targets, and every Monday it also checks the newest Playnite release, so a Playnite update that breaks the tool fails a build before it reaches you.

## Privacy and security

- By default the server only accepts connections from this computer (`127.0.0.1`). Every request needs an access token, and requests from web pages on other origins are rejected.
- There are two tokens. The **full-access token** can use write tools when *Allow modifications* is on. The **read-only token** can never use them; give it to any client that only needs to read.
- Tokens are stored in `config.json` encrypted with Windows DPAPI for your account, so other Windows accounts can't read them. Programs running under your own account still can. If the file is copied to another account or PC, the tokens can't be decrypted there and new ones are generated.
- Requests are limited to 256 KiB and 8 at a time, 2 of which only the full-access token can use. JSON-RPC batches are refused, and a client must send its whole request within 10 seconds.
- If you used the original extension (`PlayniteMcp_147fd9df-...`), its plain-text token is still in `%APPDATA%\Playnite\ExtensionsData\147fd9df-a4bd-498d-a4cd-78a4d2c4cc31\config.json`. This fork never reads it; delete that folder once you have uninstalled the original.
- **The assistant decides what it reads, and with a cloud model that data is sent to the model provider.** That can include game names, playtime, notes and other library data. Use a local model (LM Studio, Ollama with Open WebUI, ...) if you want everything to stay on your machine.
- `get_library_health` reads Playnite's `extensions.log` and, unless called with `check_updates: false`, asks the Playnite add-on database (`api.playnite.link`) for the latest version of each installed add-on, the same request Playnite makes for its own update check. Results are cached for 6 hours.
- If a token leaks, click its *Regenerate* button in the settings, save, and update your clients.

### Reaching the server from other machines

The **Listen addresses** setting chooses where the server listens. `127.0.0.1` (this PC) is always included, so local clients never depend on a VPN. Add to it:
- IPv4 addresses of this PC, separated by commas, such as its Tailscale address: `127.0.0.1, 100.64.0.1`. Machines on that network connect to `http://100.64.0.1:39821/mcp`.
- `*`: every network interface, including your LAN.

If an added address can't be used (for example, Tailscale isn't connected yet at logon, or its address changed), the server keeps running on `127.0.0.1`, says why in its status and a notification, and tries the address again every minute. A stored value that is not valid falls back to `127.0.0.1`, never to every interface.

Windows lets a program that isn't running as administrator listen on another address only after a one-time URL reservation **for that exact address**: a reservation for `http://+:39821/` does not cover `http://100.64.0.1:39821/`. And once a port has any reservation, every address on it needs one, **including `127.0.0.1`**: without it the server can't start at all, or the added address reports a conflict. The settings show the commands to run in an administrator terminal (then restart Playnite), for example:

```
netsh http add urlacl url=http://127.0.0.1:39821/ user="DOMAIN\you"
netsh http add urlacl url=http://100.64.0.1:39821/ user="DOMAIN\you"
New-NetFirewallRule -DisplayName "Playnite MCP Server" -Direction Inbound -Protocol TCP -LocalPort 39821 -Action Allow -RemoteAddress 100.64.0.0/10
```

For Tailscale addresses the firewall rule only admits the tailnet; otherwise it is limited to private networks. With `*`, only `http://+:39821/` is reserved; it serves `127.0.0.1` as well.

**Other machines get read tools only.** The full-access token is refused from other machines unless you turn on *Allow full access from other machines*; give them the read-only token. Plain HTTP sends the token unencrypted, so prefer an encrypted network such as Tailscale.

If `127.0.0.1` is refused, the status names the missing reservation.
## Troubleshooting

- **The server doesn't start:** Playnite shows a notification, and the settings page shows the error. This is usually a port already used by another program; pick a different port. If it says `127.0.0.1` was refused, the port has a URL reservation and `127.0.0.1` needs one too (see *Reaching the server from other machines*).
- **Other machines can't connect:** the settings page's status says which added addresses are not listening, and why. Check, in order:
  1. Both reservations exist: `netsh http show urlacl` lists `127.0.0.1` and the added address for the port. Restart Playnite after adding them.
  2. The address is still this PC's: a Tailscale or headscale address can change; update *Listen addresses* and its reservation.
  3. The firewall rule admits the client's address.
- **Another machine gets HTTP 403 with the full-access token:** that's intended. Use the read-only token, or turn on *Allow full access from other machines*.
- **A client still shows write tools as disabled after you enabled them:** clients cache the tool list. Reconnect (in Claude Code: `/mcp`) or restart the client.
- **Logs:** `%APPDATA%\Playnite\extensions.log`, lines starting with `PlayniteMcp`.

## Building from source

Requires the .NET SDK 8 or newer. Visual Studio isn't needed; the project targets .NET Framework 4.6.2 through reference assemblies from NuGet.

```powershell
dotnet build src/PlayniteMcp/PlayniteMcp.csproj    # build
./scripts/deploy.ps1 -Restart                      # build, copy into Playnite's Extensions folder, restart Playnite
./scripts/pack.ps1                                 # build a Release version and pack it into dist/*.pext
dotnet test tests/PlayniteMcp.Tests                # run the tests
```

Tests for known, still-unfixed bugs are marked `[KnownBug]` and skipped. Set `PLAYNITEMCP_STRICT=1` to run them, and `TEST_CULTURE` (for example `th-TH`) to run the suite under another culture. The Playnite contract test is skipped when no Playnite is found; set `PLAYNITE_DIR` to a Playnite folder, and `PLAYNITEMCP_REQUIRE_PLAYNITE=1` to make a missing one fail instead (as CI does).

## License

[MIT](LICENSE)
