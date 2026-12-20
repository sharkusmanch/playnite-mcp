# Tools reference

All tools are listed to every client. Write tools refuse to run without *Allow modifications* and the full-access token; game control tools also need *Allow game control*, and extension integrations' write tools *Allow extension integrations*. While a tool is disabled, its description starts with a `[Disabled: ...]` note that says which setting turns it on.

- [Read tools](#read-tools)
- [Write tools](#write-tools)
- [Game control tools](#game-control-tools)
- [Extension action tool](#extension-action-tool)
- [Tools from other extensions](#tools-from-other-extensions)

## Read tools

| Tool | Description |
|---|---|
| `get_library_stats` | Total, installed, hidden and favorite counts, total playtime, and counts by source, platform and completion status. |
| `search_games` | Filter by name, source, platform, genre, tag, feature, completion status, developer, publisher, series, category, installed/favorite/hidden, playtime, last played, release year and user/critic/community score. Sort by name, playtime, last played, added, release date or score, with paging. Extra fields on request, or only the fields named in `fields` (`["name"]` to collect ids cheaply). |
| `get_game` | Full details for up to 25 games: the library add-on's id for the game (`store_id`, the app id for Steam games) and the add-on's name (`library`), both omitted for manual games (those without a library add-on); `images` (the file names of the cover, background and icon in the game's library files folder, or the URL as-is when the slot holds one; unset slots left out); description as plain text, notes, developers, publishers, series, tags, features, release date, scores, links and install info; play history (playtime in seconds, play count, last played, date added); per-game settings (system HDR, library add-on action, install state override); and how the game starts: its actions (file, URL, emulator with profile, script type), ROMs, and which game scripts are set (scripts themselves are not shown). |
| `fetch_metadata` | Asks your metadata add-ons (IGDB, Steam Store, ...) or a game's own library add-on what they have for up to 10 games, without changing anything. Values come back under `update_game_metadata`'s argument names, and images as URLs or paths for `set_game_image`, so the assistant applies only what you want through the journaled write tools. Values equal to the game's current ones are left out. Without a source it lists the sources and their fields. Add-ons run as in Playnite's automatic download (background mode, never the UI thread) with a per-game time limit; IGDB backgrounds are skipped when IGDB is set to let you pick, because that opens a dialog. |
| `list_values` | The values used in your library for a field (genres, tags, sources, ...) with game counts, so the assistant uses your exact names. |
| `get_recently_played` | Games by last played date, optionally within the last N days. |
| `get_most_played` | Games by playtime. |
| `list_filter_presets` | Saved filter presets in Playnite's order, with their filters in readable form, game counts and which one is active. |
| `list_import_exclusions` | Playnite's import exclusions (games a library add-on finds but Playnite skips): name, store game id and library, filtered by library or text, with paging. |
| `find_duplicates` | Groups of games that are probably one game in several places (Steam and Xbox copies, a manual entry next to an import), each with why it matched (same name, spelling, platform tag, edition suffix, year in the name, ...), a confidence that release years raise or lower (low when years or platforms differ, or when a year in brackets has no release date to confirm it), and the playtime and install state of every copy. `match` chooses how much of a name is ignored: `exact_name`, `normalized` (default: also platform tags, edition suffixes such as *Definitive Edition* or *GOTY*, a year in brackets, a leading *The*, Roman numerals) or `loose` (also *Remastered*, *Remake*, *HD*). Scoped by a `filter` of `search_games` filters; paged by group. |
| `find_metadata_gaps` | Games missing a cover, background, icon, description, genres, release date, developers or publishers (or platforms, features, series, age ratings, links and scores on request), with counts overall and per source and a paged list of games with what each lacks. `check_files` also finds images whose file is gone from disk. Scoped by a `filter`. |
| `get_library_health` | Problems Playnite only reports quietly: library integrations whose latest import failed (for example an expired Steam login), add-ons with updates available, current notifications, and when each source last recorded play. The server asks assistants to run it once per conversation and mention problems only when there are any. |
| `list_notifications` | The notifications in Playnite's notification panel, oldest first: id, type (`info` or `error`), text (cut at 1,000 characters), and `clickable` when clicking one in Playnite runs something. `type` and `text` filter them. Add-ons report results and problems here, including what an extension action did. |
| `get_playnite_info` | This installation, for comparing machines: Playnite version, desktop or fullscreen mode, portable and offline mode, themes, language, startup, import and update settings, installed extensions with versions and disabled state, and library plugins with game counts. Optionally only some sections. |
| `list_extension_actions` | The items other extensions add to Playnite's main menu and, for up to 50 given games, to the game menu, as Playnite would build those menus. Each item has its extension, its menu path (`Extensions \| Ludusavi`; `\|` between submenus) and an `action` id, grouped by menu. Also the items extensions add to global search, the top panel and the sidebar (`global_search`, `top_panel`, `sidebar`). Items differ per game and with the extension's state (a backup extension lists restore entries only once it has loaded its backups). `text` keeps items whose label or menu contains it; `extension` keeps extensions whose name or id does; `max_items` (default 100, max 500) caps the list. Script extensions (PowerShell, IronPython) are not included. Listing asks each extension for its menu items, as opening a menu does, and runs none of them. |
| `list_extension_integrations` | The other extensions that add their own tools to this server through [extension integrations](extension-integrations.md): each one's namespace, title and tools (`<namespace>_<tool>`, read or write), the extensions and tools that were skipped with the reason, whether their write tools are enabled, and the call timeout. Found when the server starts. |
| `get_selected_games` | The games selected in Playnite's library view right now (up to 50 listed), so "this game" can mean what you have selected. |
| `get_running_game` | Games running, launching, installing or uninstalling right now, so an assistant can check whether you are playing before doing something disruptive. |
| `list_emulators` | Configured emulators: whether the install folder exists, built-in and custom profiles with their platforms (custom ones with executable and arguments; scripts are named, not shown), and the game scanners with their folders. |
| `get_install_status` | Without ids: Steam's libraries with free space and which one `install_game` uses by default. For up to 25 games: Playnite's install state (installed, installing, uninstalling, running, folder), and for Steam games what the Steam client says: state flags, bytes downloaded of the total, library, and the latest line about the game in Steam's content log. `progress` answers `done` (installed, nothing running) and `progressing`: true when bytes were downloaded or written since the previous call, false when paused, not running or stalled (no bytes for 3 minutes), null until there are two readings; with the rate and a one-line `summary`. `wait_seconds` (up to 300) waits for the installs to finish, returning as soon as they do, and measures progress over the wait. See *Game control*. |

## Write tools

Require *Allow modifications* and the full-access token.

### Choosing games

- **By id:** up to 200 game ids per call (`set_game_image` one, `remove_games` ten).
- **By filter:** instead of ids, every write tool that changes games except `append_note` takes `filter` (the same filters as `search_games`, including `preset`) plus the `selection` that `search_games` returned for it. If any game has joined or left the match since, nothing changes. At most 5,000 games per call. Filters with empty values, or that match every visible (or every hidden) game, are refused.
- **Per-game values:** `update_game_metadata` also takes `updates`, a list of up to 200 `{id, ...fields}` entries.

### Results

Each call reports which games were updated, unchanged, failed to save or not found. Lists of more than 20 games are cut to their first 10, with the full count; the journal lists every game. A game that fails to save keeps its previous values.

### Limits and records

- **Change limit:** at most 500 game changes per rolling hour by default (*Most changes per hour*; 0 means no limit). A call that could go over the limit is refused before anything changes. Values a call creates (such as new tags) count too.
- **Journal:** every change is appended to [`changes.jsonl`](files.md#changesjsonl). Entries of one call share a `call` id.
- **Backups:** `set_game_image` and `remove_games` copy files to [`backups\<game id>\`](files.md#backups) before Playnite deletes them.
- Turning *Allow modifications* off also stops writes that were already waiting to run.

| Tool | Description |
|---|---|
| `set_completion_status` | Set the completion status (Playing, Beaten, Completed, ...). |
| `add_tags` / `remove_tags` | Add up to 20 tags of at most 100 characters (missing ones are created and count as changes) or remove them. |
| `set_favorite` / `set_hidden` | Mark or unmark games as favorite or hidden. |
| `set_user_score` | Set your own score (0-100) or clear it. |
| `append_note` | Add text to a game's notes, keeping the existing notes. |
| `update_game_metadata` | Change name, sort name, description, release date, community and critic score, links, developers, publishers, genres, categories, features, series, platforms, age ratings and regions; play history (`playtime_seconds`, `play_count`, `last_played`, `added`; dates as local `YYYY-MM-DD` or `YYYY-MM-DDTHH:MM`, not in the future); and per-game settings (`enable_system_hdr`, `include_library_plugin_action`, `override_install_state`, `installed`). A library update can overwrite playtime (when Playnite imports playtime from the store) and install state (unless `override_install_state` is on). Only the fields given change; list fields replace the whole list and missing values are created. Name, sort name, description and links are set one game per call. New links must be web or store links (http, https, steam, ...), because Playnite opens links when clicked; other links a game already has are kept. The journal's `before` value is in the same shape as the arguments, so passing it back undoes the change. |
| `rename_value` | Values are named by name or id; when several match a name (such as *RPG* and *Rpg*), the call is refused with their ids. Rename a tag, genre, category, feature, series, company, age rating, region or source everywhere at once. Refused if another value already has the new name (use `merge_values`). |
| `merge_values` | Merge up to 20 values of one field into one (`into`, created if missing): every game using them gets `into`, and the merged values are deleted. Companies cover developers and publishers. Saved filter presets that use a merged value are listed as `filter_presets_to_check`. |
| `delete_values` | Delete up to 50 values by name, or every value no game uses (`unused: true`). Values games still use are refused unless `remove_from_games` is true. Platforms and completion statuses are not offered by these three tools, because emulators and Playnite's settings refer to them too. |
| `set_game_image` | Set or remove the cover, background or icon of one game, from an http(s) URL or a full local path (PNG, JPEG, GIF, BMP, WebP or ICO, up to 20 MB). Addresses of this PC (loopback and its own LAN, VPN and tailnet addresses), link-local and unique-local addresses are refused, also after redirects; network (UNC) paths are refused. |
| `remove_games` | Remove up to 10 games from the library. Refused if any is installed or running. Can add library games to Playnite's import exclusions so the next library update does not bring them back. |
| `save_filter_preset` | Create a filter preset or change one: each filter key given replaces that condition, `null` removes it, the rest stay (or `replace_filter`). Also name, sorting, grouping and fullscreen quick selection. The previous version is journaled. |
| `delete_filter_presets` | Delete up to 10 filter presets; games are not changed. Each deleted preset is journaled in `save_filter_preset`'s form, so it can be re-created. |
| `add_import_exclusions` / `remove_import_exclusions` | Add up to 50 import exclusions (store id and library add-on), so library updates skip those games, or remove them by id so the next library update imports the games again. Games already in the library are not removed. Each removed exclusion is journaled in `add_import_exclusions`' form, so it can be re-added. |
| `update_library` | Runs Playnite's library update, like *Menu > Update game library*: imports new games and refreshes install state from library add-ons, and runs the emulator scanners. `libraries` limits it to some add-ons (one after another), `emulated` turns the scanners on or off, and `wait_seconds` waits for the result and lists the games added. It runs in Playnite's background task with its progress bar, metadata download for new games and add-on events; `get_running_game` shows its progress and, afterwards, what it added. The SDK has no call for this, so it uses Playnite's own code; see *Playnite internals* below. |
| `apply_filter_preset` | Changes the view, not the library: shows a filter preset in Playnite's library view and reports the preset that was active before. Applying the active preset again shows edits made with `save_filter_preset` (Playnite itself ignores re-applying the active preset). |
| `dismiss_notifications` | Removes notifications from Playnite's notification panel, as their close button does: by `ids` from `list_notifications`, or with `all: true` every one matching `type` and `text`. Nothing else changes, and an add-on may post a notification again when its problem recurs. Each dismissed notification counts as one change and is journaled with its text; there is no way to bring one back. |
| `select_games` | Changes the view, not the library: selects up to 50 games in the library view, for example to show what an assistant just changed. Games the current filter hides can't be shown and are reported as `not_shown`. In fullscreen mode only the first game is selected. |

## Game control tools

Require *Allow modifications*, *Allow game control* and the full-access token. Each game counts as one change against the hourly limit and is journaled.

| Tool | Description |
|---|---|
| `install_game` | Install up to 10 games. Refused for games that are installed or already installing. |
| `uninstall_game` | Uninstall up to 5 games. **This deletes the game's files.** Launchers and cloud sync usually keep saves, but that is not guaranteed. Refused for running or launching games. |
| `start_game` | Start an installed game, as if you clicked Play. Refused while another game is running or launching, unless `allow_while_running` is true. |
| `add_game` | Add a custom game (no library add-on), like *Add Game > Manually*: a program to run (`path`, `arguments`, `working_directory`) or an emulator, profile and ROM (`emulator`, `emulator_profile`, `rom`), with optional platforms, source and install folder. Paths must be full local paths that exist; network paths are refused. Refused if a game with the same name exists, unless `allow_duplicate`. Nothing is started. Undo with `update_game_metadata` `installed: false`, then `remove_games`. |

- **Steam games** are installed and uninstalled through the running Steam client without dialogs. `install_game` takes an optional `steam_library` (a path or drive letter from Steam's `libraryfolders.vdf`); without it, the **Default Steam library** setting applies, or else the library with the most free space. The result says which library was chosen and why.
- **Other launchers** go through Playnite's own actions. If a dialog waits for the user, the call returns `waiting_for_confirmation` with `needs_confirmation: true` and leaves the call's remaining games alone; further calls for that game are refused until the request finishes.

See [How Steam installs work](../explanation/steam-installs.md).

## Extension action tool

Requires *Allow modifications*, *Allow extension actions* and the full-access token. Each run counts as one change against the hourly limit.

| Tool | Description |
|---|---|
| `run_extension_action` | Runs one item from `list_extension_actions` (its `action` id, plus the same `ids` for a game menu item), on Playnite's UI thread with the arguments Playnite passes on a click. The menus are asked again first; an id that no longer matches an item is refused. Then it watches the item for `wait_seconds` (default 10, max 120) and returns: `windows` it opened (title, texts and buttons), `notifications` it posted, whether the item's call `returned`, and an `error` it threw. It returns early once the item has returned, posted a notification and gone quiet. |

- **Dialogs:** windows the item opens are closed unanswered, which cancels a confirmation; the result shows what they asked. `dialogs: "leave"` leaves them for someone at the PC instead. A window that opens more than 3 seconds after the item returned (or after its progress window closed) is taken for someone else's and left open. A window whose close is refused is reported with `close_error`.
- **Progress windows** (Playnite's own, from `ActivateGlobalProgress`) are never closed: closing one does not stop the work. The call waits for them; one still open at the end is reported as still working.
- **What it can't see:** work an item continues in the background after returning, and results it doesn't report in a window or notification. The journal records each run (`extension`, `menu`, `label`, `ids`) and its `outcome`, but cannot undo it.
- One item runs at a time. Script extensions are not included.

## Tools from other extensions

Other Playnite extensions can add their own tools through [extension integrations](extension-integrations.md). They are listed after the built-in tools, named `<namespace>_<tool>` (for example `graphics_profiles_status`), with descriptions starting "From the *Title* extension:". `list_extension_integrations` shows which extensions offer tools and which were skipped.

- **Read tools** work like the built-in read tools, also with the read-only token.
- **Write tools** need *Allow modifications*, *Allow extension integrations* and the full-access token. Each call that succeeds counts as one change against the hourly limit and is journaled with its arguments and result, but the journal can't undo it.
- The extension validates the arguments, not Playnite MCP. Calls run off Playnite's UI thread, one at a time per extension, with a 60-second timeout.
