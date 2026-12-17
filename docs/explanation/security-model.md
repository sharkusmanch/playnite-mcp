# Security model

The server gives an AI assistant live access to your game library, and optionally lets it change the library and act on your PC. The design assumes the assistant can make mistakes and that other software on the network or in the browser may try to reach the server. Each layer below limits what goes wrong when another layer fails.

## Who can connect

By default the server listens only on `127.0.0.1`, so only programs on this PC can reach it. Opening it to another network is a deliberate setting with its own Windows setup; see [Listening on the network](listening-on-the-network.md).

Every request needs a bearer token. Tokens are 256-bit random values, compared in constant time.

Web pages are the other risk on this PC: a page you visit could try to send requests to `127.0.0.1`. Browsers add an `Origin` header to such requests, and the server refuses any origin that isn't loopback. The server doesn't check the `Host` header, so this Origin check is also its defence against DNS rebinding.

## What a client may do

Two tokens give two levels of access:
- The **read-only token** can only use read tools, whatever the settings say. It's the one to give to anything that only needs to answer questions, or to a client on another machine.
- The **full-access token** can also use write tools, but only while *Allow modifications* is on, and game control tools only while *Allow game control* is also on.

From another machine, the full-access token is refused unless *Allow full access from other machines* is on. Over plain HTTP the token crosses the network unencrypted, and changing the library or installing games is the part worth protecting.

Other extensions can add tools of their own ([extension integrations](../reference/extension-integrations.md)). Each extension declares which of its tools are read tools and which are write tools, and Playnite MCP follows that declaration: their read tools are open to the read-only token like the built-in ones, and their write tools need *Allow extension integrations* as well as *Allow modifications*. Installed extensions already run with your account's full rights inside Playnite, so this doesn't add new trust; it decides which of their tools an assistant may call. An extension that marks a tool with side effects as `read` makes it available to read-only clients.

Write tools stay listed even while disabled, with a note saying which setting enables them. That way the assistant can tell you how to allow a change instead of claiming it can't do it.

## Limiting the damage of a wrong change

An assistant with write access can still misunderstand a request. So:
- **An hourly limit** (500 changes by default) is checked before anything changes, so a runaway loop stops early.
- **The journal** records the before and after of every change, so it can be reversed; see [Undo a change](../how-to/undo-a-change.md).
- **Backups** keep images and removed games that Playnite would otherwise delete.
- **Bulk changes** only apply to the exact games the assistant was shown; see [How bulk changes stay safe](safe-bulk-changes.md).
- **Other extensions' write tools** count one change per call and are journaled with their arguments and result, but only the extension knows how to undo them.
- **Destructive actions are narrow:** `remove_games` takes at most 10 games and refuses installed or running ones. `uninstall_game` takes at most 5 and refuses running ones.

## Protecting the server itself

Requests are small (256 KiB), few at a time (8, with 2 kept for the full-access token so read-only clients can't crowd out changes), and must arrive within 10 seconds, so a slow or hostile client can't hold the server. Malformed and batched JSON-RPC is refused before any tool runs.

`set_game_image` downloads images from URLs the assistant chooses. To stop that being used to probe your network, it refuses addresses of this PC, link-local and unique-local addresses, including after redirects, and connects to the exact address it checked.

## Secrets at rest

Tokens are stored in `config.json` encrypted with Windows DPAPI for your account. Other Windows accounts, including sandbox accounts that can read Playnite's data folder, can't use them. Programs running as you still can: DPAPI protects against other users, not against your own software.

## Privacy

The assistant decides what to read, and with a cloud model whatever it reads is sent to the model provider: game names, playtime, notes and other library data. Use a local model if everything must stay on your machine.

`get_library_health` reads Playnite's `extensions.log` and, unless called with `check_updates: false`, asks the Playnite add-on database (`api.playnite.link`) for add-on versions, the same request Playnite makes for its own update check. Results are cached for 6 hours.

## What it deliberately doesn't do

There is no tool that runs code, scripts or arbitrary commands, and no endpoint besides `/mcp`.
