# How to offer MCP tools from your extension

Your Playnite extension can give AI assistants its own tools through Playnite MCP Server: add two public methods to your plugin class. Your extension doesn't reference Playnite MCP or share any types with it; the methods exchange JSON text. The exact rules are in the [extension integrations reference](../reference/extension-integrations.md).

## 1. Add the two methods

This example offers a read tool, `hello_playtime`, and a write tool, `hello_favorite`. It uses the Playnite SDK's own JSON helpers (`Playnite.SDK.Data.Serialization`, Newtonsoft.Json underneath), so it needs no other library. Any JSON library works if it loads inside Playnite. A library whose dependencies fail to load shows up as `GetMcpIntegration threw System.IO.FileLoadException` in `list_extension_integrations`. With System.Text.Json, use camel-case property names (`JsonNamingPolicy.CamelCase`) and leave out null values.

```csharp
using System;
using Playnite.SDK;
using Playnite.SDK.Data;
using Playnite.SDK.Plugins;

public class HelloPlugin : GenericPlugin
{
    public override Guid Id { get; } = Guid.Parse("2f6f3c1e-8a1d-4a51-9a52-1c0f6d0b7e11");

    public HelloPlugin(IPlayniteAPI api) : base(api) { }

    // Playnite MCP calls this once when its server starts. Return a constant.
    public string GetMcpIntegration() => Serialization.ToJson(new
    {
        contract = 1,
        @namespace = "hello",
        title = "Hello",
        tools = new object[]
        {
            new
            {
                name = "playtime",
                description = "Playtime of one game in hours. Takes 'id', a game id from search_games.",
                access = "read",
                inputSchema = new
                {
                    type = "object",
                    properties = new { id = new { type = "string", description = "Game id." } },
                    required = new[] { "id" }
                }
            },
            new
            {
                name = "favorite",
                description = "Marks one game as a favorite. Takes 'id', a game id from search_games.",
                access = "write",
                inputSchema = new
                {
                    type = "object",
                    properties = new { id = new { type = "string", description = "Game id." } },
                    required = new[] { "id" }
                }
            }
        }
    });

    private class GameArgs
    {
        public string id { get; set; }
    }

    // Called on a background thread, one call at a time.
    public string InvokeMcpTool(string tool, string argumentsJson)
    {
        GameArgs args;
        try
        {
            args = Serialization.FromJson<GameArgs>(argumentsJson);
        }
        catch (Exception e)
        {
            // A parse error would reach the client as just its type: turn it into a refusal with a message.
            throw new ArgumentException("The arguments don't match the tool's schema: " + e.Message);
        }

        if (args?.id == null || !Guid.TryParse(args.id, out var id))
        {
            throw new ArgumentException("'id' must be a game id from search_games. Nothing was changed.");
        }

        var game = PlayniteApi.Database.Games.Get(id)
            ?? throw new ArgumentException($"No game has the id '{args.id}'. Nothing was changed.");

        switch (tool)
        {
            case "playtime":
                return Serialization.ToJson(new { name = game.Name, hours = Math.Round(game.Playtime / 3600.0, 1) });

            case "favorite":
                if (game.Favorite)
                {
                    throw new InvalidOperationException($"{game.Name} is already a favorite. Nothing was changed.");
                }

                // Database changes go through Playnite's UI thread, like a click in the app.
                PlayniteApi.MainView.UIDispatcher.Invoke(() =>
                {
                    game.Favorite = true;
                    PlayniteApi.Database.Games.Update(game);
                });
                return Serialization.ToJson(new { name = game.Name, favorite = true, before = false });

            default:
                throw new ArgumentException($"Unknown tool '{tool}'.");
        }
    }
}
```

Points to keep:

- **Names:** the namespace (`hello`) and each tool `name` are lowercase letters, digits and underscores, starting with a letter. Clients see `hello_playtime` and `hello_favorite`; your method receives `playtime` and `favorite`. Pick a namespace that is clearly yours: a name another extension or a built-in tool already uses is skipped.
- **`access`:** `write` for anything that changes something, `read` only for tools that never do. Read tools are open to read-only clients.
- **Validate the arguments yourself.** Playnite MCP passes them on as they came, unchecked against your schema.
- **Refuse with `ArgumentException` or `InvalidOperationException`.** The client sees the message as a tool error. Any other exception shows only its type, so don't let a refusal surface as a `NullReferenceException` or a JSON library's parse exception: catch those around argument parsing, as above.
- **Threads:** `InvokeMcpTool` runs on a background thread, never Playnite's UI thread. Use `PlayniteApi.MainView.UIDispatcher` for UI work and database changes, as above.
- **Answer within 60 seconds.** Longer calls are reported to the client as timed out, though your method keeps running. Calls to your extension never overlap, so a slow call also delays the next one.
- **Return what changed** from a write tool, old and new values: the result goes into Playnite MCP's change journal (up to 8 KB), the only record of the change there.

### Exactly one of two arguments

JSON Schema could say "exactly one of these" with `oneOf` at the top of `inputSchema`, but Claude's API rejects such tools, so Playnite MCP skips them. Make both properties optional, say the rule in their descriptions, and check it yourself:

```csharp
// In the descriptor: neither property is required.
inputSchema = new
{
    type = "object",
    properties = new
    {
        app = new { type = "integer", description = "Steam app id. Give exactly one of app or playnite_id." },
        playnite_id = new { type = "string", description = "Playnite game id. Give exactly one of app or playnite_id." }
    }
}

// In InvokeMcpTool, after parsing the arguments:
if ((args.app == null) == (args.playnite_id == null))
{
    throw new ArgumentException("Give exactly one of 'app' or 'playnite_id'. Nothing was changed.");
}
```

`args.app` is an `int?` here, so a missing argument is `null`.

## 2. Install and check it

1. Build your extension, install it in Playnite with Playnite MCP Server 1.2.1 or later (1.2.0 works too, but doesn't check the top-level `oneOf`/`anyOf`/`allOf` rule), and restart Playnite. Integrations are found when the MCP server starts.
2. Ask your assistant to run `list_extension_integrations`, or call it directly. Your namespace appears under `integrations` with its tools. If it's under `skipped`, or a tool is under `skipped_tools`, the `reason` says what to fix; the same reasons are in Playnite's `extensions.log`.
3. Call the read tool: *"Use hello_playtime for <game id>."*

## 3. Let assistants use the write tools

Write tools stay disabled until the user allows them, in **Add-ons > Extensions settings > Generic > Playnite MCP Server**, **Permissions** tab:

- **Allow modifications**, and
- **Allow extension integrations**.

The client also needs the full-access token. Until then, the write tools are listed with a `[Disabled: ...]` note, and calls are refused without reaching your extension. Each successful write call counts as one change against *Most changes per hour*.

## Updating the contract

The descriptor's `contract` is `1`. A later Playnite MCP that changes the contract incompatibly will use a new number and say in its release notes whether it still accepts `1`. Optional fields that may be added to contract 1 are ignored by older versions, and unknown fields are ignored now, so you can add your own (for example a `version`) safely.
