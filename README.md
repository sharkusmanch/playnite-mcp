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
- *"Tag everything by FromSoftware as 'Soulslike'."* (requires [write access](docs/how-to/allow-changes.md))

## Features

- **Live access:** the assistant queries Playnite's database directly, so answers always reflect your current library.
- **Built for large libraries:** search supports filters, sorting and paging and returns compact rows, so thousands of games don't flood the assistant's context.
- **Local and authenticated:** by default the server listens on `127.0.0.1` only, and every request needs an access token. A *Listen addresses* setting can also open it to another network, such as a tailnet, with read tools only by default. A separate read-only token gives clients the read tools and nothing else.
- **Read-only by default:** write tools exist but refuse to run until you enable *Allow modifications*. While writes are off, the assistant tells you how to turn them on instead of claiming it can't do it. Installing, uninstalling and starting games needs a second setting, *Allow game control*.
- **Tools from other extensions:** other Playnite extensions can offer their own tools through it ([extension integrations](docs/reference/extension-integrations.md)). Their write tools need a separate setting, *Allow extension integrations*.

## Similar projects

- **[Playnite Bridge](https://github.com/rollacode/playnite-bridge)** is a much broader plugin: a REST API with 50+ endpoints (including launching, installing and deleting games, and running arbitrary C# inside Playnite), library sync across PCs, artwork sync and Xbox-button integration for handhelds. AI assistants use it through a pasted "skill" text or a generated config. Choose it if you want automation and multi-PC sync.
- **[nonnname/playnite-mcp](https://github.com/nonnname/playnite-mcp)** is another native MCP server, with list, search, details and game launching, and no authentication or write tools.

This extension stays deliberately narrow: a native MCP server for asking about and organizing your library, with token authentication, writes off by default, no code execution, and installing, uninstalling and starting games behind a separate setting that is off by default, plus a health check that tells you when a library integration has stopped importing.

## Installation

1. Build a package with `./scripts/pack.ps1` (see [Build from source](docs/how-to/build-from-source.md)); it is written to `dist/`.
2. Double-click it, or drag it onto the Playnite window, and confirm the installation.
3. Restart Playnite.

Requires a current Playnite 10 release (SDK 6.18 or newer).

## Getting started

Open **Playnite > Add-ons > Extensions settings > Generic > Playnite MCP Server**. Its tabs show the server status (**Server**), your tokens (**Access**), what assistants may change (**Permissions**) and ready-to-copy configuration for each client (**Connect a client**). For Claude Code it's one command:

```sh
claude mcp add --transport http --scope user playnite http://127.0.0.1:39821/mcp --header "Authorization: Bearer YOUR_TOKEN"
```

New to it? Follow the tutorial, [Your first conversation with your library](docs/tutorials/first-conversation.md).

## Documentation

The [documentation](docs/README.md) follows the [Diátaxis](https://diataxis.fr/) framework:

- **Tutorial:** [Your first conversation with your library](docs/tutorials/first-conversation.md)
- **How-to guides:** [connect a client](docs/how-to/connect-a-client.md), [allow changes](docs/how-to/allow-changes.md), [change many games at once](docs/how-to/change-many-games.md), [undo a change](docs/how-to/undo-a-change.md), [install and uninstall games](docs/how-to/install-games.md), [reach the server from other machines](docs/how-to/reach-from-other-machines.md), [replace a leaked token](docs/how-to/replace-a-token.md), [troubleshoot](docs/how-to/troubleshoot.md), [build from source](docs/how-to/build-from-source.md), [offer MCP tools from your extension](docs/how-to/offer-tools-from-an-extension.md)
- **Reference:** [tools](docs/reference/tools.md), [settings](docs/reference/settings.md), [extension integrations](docs/reference/extension-integrations.md), [HTTP endpoint](docs/reference/http-endpoint.md), [files and logs](docs/reference/files.md)
- **Explanation:** [security model](docs/explanation/security-model.md), [how bulk changes stay safe](docs/explanation/safe-bulk-changes.md), [how Steam installs work](docs/explanation/steam-installs.md), [listening on the network](docs/explanation/listening-on-the-network.md), [using Playnite's internals](docs/explanation/playnite-internals.md)

## Privacy

**The assistant decides what it reads, and with a cloud model that data is sent to the model provider**: game names, playtime, notes and other library data. Use a local model (LM Studio, Ollama with Open WebUI, ...) if everything must stay on your machine. See the [security model](docs/explanation/security-model.md).
## License

[MIT](LICENSE)
