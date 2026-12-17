# How to install and uninstall games

Needs both [*Allow modifications* and *Allow game control*](allow-changes.md), and the full-access token.

## Choose where Steam games go

Without further instructions, a Steam game goes to the Steam library with the most free space. To pick one instead:

- **For every install:** set **Default Steam library** (settings, **Permissions** tab) to a drive letter (`E`) or a library folder (`E:\SteamLibrary`), and save. A default that matches no Steam library is refused, never replaced by another drive.
- **For one install:** tell the assistant which drive or folder; `install_game` takes `steam_library`.

To see the choices, ask "Which Steam libraries do I have?". `get_install_status` without games lists them with their free space and the current default. A drive only becomes a choice once it is a library in Steam (**Steam > Settings > Storage**).

## Install

Make sure Steam is running (the tools never start it), then ask:

> Install Hades and Celeste.

Up to 10 games per call. Games that are installed or already installing are refused.

## Follow an install until it's done

Ask the assistant to check on it, or to wait:

> Wait until Hades has finished installing, and tell me if it gets stuck.

The assistant calls `get_install_status`. For Steam games, its `progress` answers the two questions directly:
- `done`: the game is installed, with no download or update running;
- `progressing`: whether bytes were downloaded or written since the previous check.

`wait_seconds` (up to 300) makes one call wait until the installs finish, returning as soon as they do. For a long download the assistant calls it again. An install with no bytes moving for 3 minutes is reported as stalled; a paused or queued one is reported as paused.

## Uninstall

> Uninstall Celeste.

**This deletes the game's files.** Launchers and cloud sync usually keep saves, but that isn't guaranteed. Up to 5 games per call; running or launching games are refused.

## Start a game

> Start Hades.

Refused while another game is running or launching, unless the assistant passes `allow_while_running`.

## Games from other launchers

Epic, GOG, Xbox, emulators and others go through Playnite's own install, uninstall and play actions. If the launcher or Playnite shows a dialog, someone at the PC has to answer it; the call then returns `waiting_for_confirmation`.

See [How Steam installs work](../explanation/steam-installs.md) for the details and their limits.
