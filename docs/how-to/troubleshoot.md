# How to troubleshoot

Start with the status line on the settings page's **Server** tab, and the log: `%APPDATA%\Playnite\extensions.log`, lines starting with `PlayniteMcp`.

## The server doesn't start

Playnite shows a notification, and the **Server** tab shows the error.
- **Port already in use:** another program uses the port. Choose another **Port** and update your clients.
- **127.0.0.1 refused (access denied):** the port has a URL reservation, so `127.0.0.1` needs one too. Run the command the status names in an administrator terminal, then restart Playnite. See [Reach the server from other machines](reach-from-other-machines.md).

## Other machines can't connect

The status line names each added address that isn't listening, and why. Check, in order:
1. **Both reservations exist:** `netsh http show urlacl` lists `127.0.0.1` and the added address for the port. Restart Playnite after adding them.
2. **The address is still this PC's:** a Tailscale or headscale address can change. Update **Listen addresses** and its reservation.
3. **The firewall rule admits the client's address.**

## Another machine gets HTTP 403 with the full-access token

That's intended. Use the read-only token, or tick **Allow full access from other machines**.

## A client still shows write tools as disabled

Clients cache the tool list. Reconnect (in Claude Code: `/mcp`) or restart the client.

## An install doesn't finish

Ask for `get_install_status` on the game. Its `progress.summary` says whether the install is progressing, paused, stalled or not running. Steam must be running; the tools never start it. A game that shows a EULA or another prompt before installing may wait for someone at the PC.

## `update_library` refuses to run

It names the Playnite internals it couldn't find. That means this Playnite version changed them; see [Using Playnite's internals](../explanation/playnite-internals.md). Every other tool keeps working.
