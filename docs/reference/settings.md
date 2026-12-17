# Settings reference

Open **Playnite > Add-ons > Extensions settings > Generic > Playnite MCP Server**. Changes take effect when you click **Save**, which restarts the server. **Cancel** discards them.

The page has four tabs.

## Server

| Setting | Default | What it does |
|---|---|---|
| **Enable MCP server** | on | Runs the server. Off stops it. |
| **Port** | `39821` | TCP port for every listen address. |

The tab also shows the server's **status**: where it runs, which addresses other machines can use, and any address that isn't listening, with why.

## Access

| Setting | Default | What it does |
|---|---|---|
| **Full-access token** | generated | Bearer token for every tool, subject to the settings below. **Copy** and **Regenerate** buttons. |
| **Read-only token** | generated | Bearer token for read tools only, whatever the other settings say. |
| **Listen addresses** | `127.0.0.1` | Where the server listens: `127.0.0.1` plus IPv4 addresses of this PC separated by commas (also `;` or spaces), or `*` for every interface. `127.0.0.1` is always included; `localhost` means `127.0.0.1`; `0.0.0.0`, `+` and `all` mean `*`. Only four dotted decimal numbers are accepted as an address. A stored value that is no longer valid falls back to `127.0.0.1`. |
| **Allow full access from other machines** | off | Shown when another address is listed. Off: the full-access token is refused (HTTP 403) from other machines, so they get read tools only. |

When another address is listed, the tab also shows the URLs other machines use and the Windows commands (URL reservations and firewall rule) to run as administrator, with **Copy** buttons.

## Permissions

Everything below *Allow modifications* is indented under it and greyed out while it is off; switching it off keeps their values. *Default Steam library* is also greyed out while *Allow game control* is off.

| Setting | Default | What it does |
|---|---|---|
| **Allow modifications** | off | Lets the full-access token run write tools. |
| **Most changes per hour** | `500` | Rolling one-hour limit on changes by write and game control tools; `0` means no limit. Rebuilt from the journal, so it survives restarts. |
| **Allow game control (install, uninstall, start, add)** | off | Lets the full-access token run `install_game`, `uninstall_game`, `start_game` and `add_game`. Also needs *Allow modifications*. |
| **Default Steam library** | empty | Drive letter (`E`) or Steam library folder (`E:\SteamLibrary`) that `install_game` uses when no library is given. Empty: the library with the most free space. One that matches no Steam library is refused, not replaced. |
| **Allow extension actions** | off | Lets the full-access token run `run_extension_action`: other extensions' menu items, as if clicked. Also needs *Allow modifications*. Each run counts as one change. Listing the items (`list_extension_actions`) needs no setting. |
| **Allow extension integrations** | off | Lets the full-access token run the write tools other extensions offer through [extension integrations](extension-integrations.md). Also needs *Allow modifications*. Each successful call counts as one change. Their read tools, and `list_extension_integrations`, need no setting. |

## Connect a client

The Claude Code command, Claude Desktop config and `mcp.json` snippet, with **Copy** buttons. They contain the full-access token from *Access* and the port from *Server*, so click **Save** first if you changed either.

Settings are stored in [`config.json`](files.md#configjson).
