# Your first conversation with your library

In this tutorial you install the extension, connect Claude Code to it, ask questions about your library, make one small change, and see how that change was recorded and undone. It takes about 15 minutes.

You need:
- Playnite 10 on Windows, with some games in the library;
- [Claude Code](https://claude.com/claude-code) installed;
- the .NET SDK 8 or newer, to build the package.

## 1. Build and install the extension

In a terminal, in a clone of this repository, run:

```powershell
./scripts/pack.ps1
```

A `.pext` file appears in `dist/`. Double-click it, confirm the installation in Playnite, and restart Playnite when it asks.

## 2. Open the settings

In Playnite, open **Add-ons > Extensions settings > Generic > Playnite MCP Server**.

The settings have four tabs. On **Server** you see the server status, which reads `Running at http://127.0.0.1:39821/mcp.` **Access** has your two access tokens, and **Connect a client** has ready-made configuration for several clients.

On **Permissions**, notice that **Allow modifications** is off. For now, the assistant can only read.

## 3. Connect Claude Code

Open the **Connect a client** tab, find the Claude Code command, click **Copy**, and run it in a terminal. It looks like this, with your own token:

```sh
claude mcp add --transport http --scope user playnite http://127.0.0.1:39821/mcp --header "Authorization: Bearer YOUR_TOKEN"
```

Check the connection:

```sh
claude mcp get playnite
```

It reports the server as connected.

## 4. Ask about your library

Start Claude Code and ask:

> How many games do I have, and which platforms are they on?

The assistant calls `get_library_stats` and answers from your live library. Now try a search:

> Which of my installed games haven't I played in a year?

This time it calls `search_games` with filters for installed games and last played date. Notice that the answer comes back quickly even for a large library: the server returns compact rows and pages, not every game at once.

## 5. Try to change something

Ask:

> Add the tag "Tutorial" to one of my favorite games.

The assistant explains that changes are turned off, and tells you where to turn them on. Nothing changed.

## 6. Allow changes and try again

Back in the settings, tick **Allow modifications** and click **Save**. Then type `/mcp` in Claude Code to reconnect, so it picks up the tools that are now enabled, and ask again:

> Add the tag "Tutorial" to one of my favorite games.

The assistant calls `add_tags`, and the game now has the tag in Playnite.

## 7. See what was recorded

Open this file in a text editor:

```
%APPDATA%\Playnite\ExtensionsData\91541e68-421b-45d8-9e16-aa33d1ff269b\changes.jsonl
```

The last lines describe your change. One has the time, the tool (`add_tags`), the game, and its tags before and after. Another, with the same `call` id, records that the "Tutorial" tag was created. Every change the assistant makes is written here.

## 8. Undo it

Ask:

> Remove the "Tutorial" tag from that game.

The assistant calls `remove_tags`, and the game is back as it was. The journal now has a line for this change too.

## What you've learned

You have connected an assistant, seen it read your library, seen it refuse a change until you allowed it, and followed a change through the journal and back.

Next steps:
- [Connect a client](../how-to/connect-a-client.md) other than Claude Code;
- [Change many games at once](../how-to/change-many-games.md) safely;
- read the [security model](../explanation/security-model.md) to understand what you've allowed.
