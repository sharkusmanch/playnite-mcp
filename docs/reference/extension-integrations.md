# Extension integrations reference (contract 1)

Another Playnite extension can offer its own tools to MCP clients through Playnite MCP Server. This page is the exact contract, version 1. For a walkthrough with a working example, see [Offer MCP tools from your extension](../how-to/offer-tools-from-an-extension.md).

- [The two methods](#the-two-methods)
- [Discovery](#discovery)
- [Descriptor](#descriptor)
- [Tool names](#tool-names)
- [Access and settings](#access-and-settings)
- [Calls](#calls)
- [Results and errors](#results-and-errors)
- [Write calls: change limit and journal](#write-calls-change-limit-and-journal)
- [What clients see](#what-clients-see)
- [Skip reasons](#skip-reasons)

## The two methods

The two extensions share no types, only strings. Playnite MCP finds the contract by reflection on each loaded `Plugin` object (`IPlayniteAPI.Addons.Plugins`, except Playnite MCP itself), by method name and signature:

```csharp
// On your Plugin subclass (GenericPlugin, LibraryPlugin or MetadataPlugin):
public string GetMcpIntegration();                               // returns the descriptor JSON
public string InvokeMcpTool(string tool, string argumentsJson);  // returns the result JSON
```

- Both must be **public instance** methods, with exactly these names (case-sensitive), parameter types and `string` return type. Inherited public methods count. Static methods don't.
- An extension with **neither** method is ignored silently.
- An extension with only one of them, or whose methods of that name all have another signature, is [skipped](#skip-reasons) with the reason. Other overloads of the same name are ignored.
- No interface, attribute or assembly reference is needed. Your extension doesn't have to know whether Playnite MCP is installed.

## Discovery

- Playnite MCP asks every extension for its descriptor **each time its server starts**: once Playnite has started and loaded every extension (`OnApplicationStarted`), and again when the user saves Playnite MCP's settings. Integrations don't change while the server runs, so `tools/list` declares `listChanged: false`. After installing or updating your extension, restart Playnite.
- `GetMcpIntegration` is called on a **background thread**, never Playnite's UI thread, and must return within **10 seconds**. Every extension is asked at the same time, so the 10 seconds apply to all of them together. Make it return a constant: build the descriptor without I/O.
- A descriptor that arrives after the 10 seconds is not used: the extension stays skipped until the next server start. A `GetMcpIntegration` call that still hasn't returned by then isn't repeated: that start waits for the same call again.
- **Ordering with your own plugin:** Playnite doesn't order extensions' `OnApplicationStarted`, so `GetMcpIntegration`, and even `InvokeMcpTool`, can be called before or while your own `OnApplicationStarted` runs. Don't depend on it having finished: initialise what the calls need in your constructor or lazily.
- Discovery runs in the background, so it never delays Playnite's start. The first MCP request that needs the tool list waits for it.
- Extensions are processed in the order Playnite lists them. When two integrations clash (same namespace, or the same full tool name), the one processed first wins.
- An extension whose descriptor is unusable is skipped, not fatal: the server and every other integration keep working. Skips are written to Playnite's `extensions.log` and returned by the `list_extension_integrations` tool.

## Descriptor

`GetMcpIntegration` returns one JSON object:

```json
{
  "contract": 1,
  "namespace": "graphics_profiles",
  "title": "Graphics Profiles",
  "tools": [
    {
      "name": "status",
      "description": "Show the game's graphics profile and config file candidates.",
      "access": "read",
      "inputSchema": {
        "type": "object",
        "properties": { "app": { "type": "integer", "description": "Steam app id." } }
      }
    },
    {
      "name": "import",
      "description": "Import field values into the game's profile.",
      "access": "write",
      "inputSchema": { "type": "object", "properties": { "values": { "type": "object" } }, "required": ["values"] }
    }
  ]
}
```

| Field | Required | Rule | If broken |
|---|---|---|---|
| `contract` | yes | The integer `1`. Not `"1"`, not `1.0`. | Integration skipped. Another integer: skipped as unsupported. |
| `namespace` | yes | String matching `^[a-z][a-z0-9_]{1,30}$` (2 to 31 characters). Unique among integrations. | Integration skipped. |
| `title` | no | One line of at most 64 characters, shown to clients ("From the *title* extension: ..."). | Missing, empty, longer, with a line break or another control character, or not a string: the extension's name from its `extension.yaml` is used. |
| `tools` | yes | Array (may be empty). | Integration skipped. |
| `tools[].name` | yes | String matching `^[a-z][a-z0-9_]{0,30}$` (1 to 31 characters), unique within the descriptor. | Tool skipped. |
| `tools[].description` | yes | Non-empty string. Leading and trailing whitespace is trimmed. | Tool skipped. |
| `tools[].access` | yes | Exactly `"read"` or `"write"` (lowercase). | Tool skipped (unknown or missing access). |
| `tools[].inputSchema` | yes | JSON Schema object whose `type` is `"object"`, with no `oneOf`, `anyOf` or `allOf` at its top level. Passed to clients unchanged. | Tool skipped. |

- **Field names are case-sensitive:** `inputSchema`, not `InputSchema`. Serializers that write .NET property names as they are (System.Text.Json by default) need a camel-case naming policy or explicit names.
- **`inputSchema` rules.** The schema goes to clients as it is, and a schema a client refuses can break its whole tool list, not only your tool. So:
  - **`"type": "object"` at the top.** Checked: otherwise the tool is skipped.
  - **No `oneOf`, `anyOf` or `allOf` at the top level.** Checked from 1.2.1 (1.2.0 passed such schemas through): otherwise the tool is skipped, because Claude's API rejects tools with these keywords at the top of their input schema. To accept one of several arguments ("exactly one of `app` or `playnite_id`"), make each property optional, state the rule in their descriptions, and enforce it in `InvokeMcpTool` with an `ArgumentException`; see the [how-to](../how-to/offer-tools-from-an-extension.md#exactly-one-of-two-arguments). The keywords are allowed inside properties, for example `"app": { "oneOf": [...] }`.
  - **No `null` values.** Not checked: leave out properties whose value would be `null`, such as `"required": null` (System.Text.Json writes them unless told to ignore them).
- Fields this page doesn't name, in the descriptor and in its tool entries, are ignored, so later versions can add optional fields without breaking contract 1.
- The JSON must be a single value, nested at most 64 levels deep. Comments are ignored. Strings that look like dates stay strings.
- A skipped tool doesn't affect the integration's other tools.

## Tool names

- The MCP tool name is `<namespace>_<name>`, for example `graphics_profiles_status`. Its longest possible form is 63 characters, within MCP's limit of 64.
- A name equal to a **built-in tool**'s is skipped (namespace `search` with tool `games` would be `search_games`).
- A name equal to an **earlier integration's tool** is skipped (`ab_cd` + `c` and `ab` + `cd_c` both give `ab_cd_c`). Choose a namespace that is clearly yours, such as your extension's name.
- `InvokeMcpTool` receives the tool's own `name` from the descriptor (`status`), not the full MCP name.

## Access and settings

| Access | Who can call it |
|---|---|
| `read` | Every client, like the built-in read tools: also with the read-only token, and with every setting off. |
| `write` | Only with the full-access token, **Allow modifications** on, and **Allow extension integrations** on (default off). The same Playnite MCP setting covers every extension's write tools. |

- Disabled write tools stay listed: their description starts with a note such as `[Disabled: requires "Allow extension integrations" in the Playnite MCP Server extension settings.]`, and calling one returns a tool error saying which settings to turn on. Your method isn't called.
- Mark a tool `write` when it changes anything: files, settings, the Playnite database, other programs. Mark it `read` only when calling it can never change anything. Read tools are open to read-only clients.

## Calls

`InvokeMcpTool(tool, argumentsJson)`:

- **`tool`:** the tool's `name` from your descriptor.
- **`argumentsJson`:** the MCP call's `arguments` object as compact JSON text, for example `{"app":1091500,"values":{"Width":"2560"}}`. Never null: a call without arguments (or with `null`) gets `{}`. A call whose `arguments` isn't an object is refused by the server before it reaches you.
- **No validation:** Playnite MCP doesn't check the arguments against your `inputSchema`, and passes unknown properties through. Validate them yourself, and refuse bad ones with an `ArgumentException` (see [errors](#results-and-errors)).
- Strings arrive as sent, including ones that look like dates. Integers arrive as integers (`1091500`). Any number with a fraction or an exponent arrives as Newtonsoft.Json writes a double: `1.50` arrives as `1.5`, `2.0` as `2.0`, `1e3` as `1000.0`. If you expect an integer, accept a number such as `2.0` too, or refuse it with an `ArgumentException`.
- **Thread:** a background thread, never Playnite's UI thread, so a slow call never freezes Playnite. If you need the UI thread (dialogs, some Playnite APIs), use `PlayniteApi.MainView.UIDispatcher.Invoke(...)` yourself. Each call gets a thread of its own.
- Threads are background MTA threads, not STA: anything that needs STA (clipboard, some COM objects) belongs on the UI thread.
- **One call at a time per extension:** Playnite MCP never calls your `InvokeMcpTool` while an earlier call to it is still running, read or write, also across server restarts. This doesn't cover the rest of your extension: your own UI and event handlers run at the same time as calls, and after a settings save `GetMcpIntegration` can run while a call from before is still going. Different extensions are called independently. A call waits up to 60 seconds for the earlier one to finish; after that it's refused as busy, without reaching you.
- **Timeout: 60 seconds** per call, from when your method is called. After that, the client gets a tool error. Your method is not interrupted: it keeps running, and the next call waits for it. A write call that then returns normally is still journaled and counted (see below). With the wait for an earlier call, a client may wait up to about 120 seconds for an answer; MCP clients have their own request timeouts, so keep calls short.
- **Playnite exiting:** calls still running when Playnite exits are not waited for, and their threads end with the process. A call can also overlap your `OnApplicationStopped`. Write files so that an interrupted write leaves the old file intact (write a temporary file, then replace). During shutdown `UIDispatcher.Invoke` may not run what you pass it: check that a change happened before reporting it.

## Results and errors

| Your method... | The client gets |
|---|---|
| returns JSON text (any JSON value) | That JSON, written compactly, as the result's only text content, with `isError: false`. |
| returns `null` | A tool error: "The *title* extension returned no result." |
| returns text that isn't valid JSON | A tool error: "The *title* extension returned a result that is not valid JSON." |
| returns more than 1,048,576 characters (UTF-16 `char`s of your string) | A tool error saying the result is too long. |
| throws `ArgumentException` or `InvalidOperationException`, or a subclass (`ArgumentNullException`, `ArgumentOutOfRangeException`, `ObjectDisposedException`, ...) | A tool error whose text is the exception's `Message`. |
| throws any other exception | A tool error: "The *title* extension failed with *Full.Type.Name*. Playnite's extensions.log has the details." The message isn't shown; Playnite MCP logs the exception. |
| doesn't return within the timeout | A tool error: "The *title* extension did not answer within 60 seconds. It may still finish..." |

- **Compact JSON:** the result is parsed and written again without whitespace. Strings, including ones that look like dates, are unchanged. Numbers are written in their shortest form (`1.50` becomes `1.5`). Comments are dropped, and single quotes or unquoted property names, which Newtonsoft.Json accepts, become standard JSON. `NaN`, `Infinity`, `undefined` and constructors such as `new Date(1)` make the result invalid.
- Exceptions wrapped in `TargetInvocationException` or `AggregateException` are unwrapped first, so a refusal thrown through reflection or a task still shows its message.
- **Exceptions from libraries:** JSON libraries throw their own types for malformed input (`JsonException`, `JsonReaderException`, `FormatException`, `InvalidCastException`), which the client sees only as "failed with ...". Catch them around argument parsing and throw an `ArgumentException` with a useful message. The reverse happens too: a framework `ArgumentException` or `InvalidOperationException` from deep in your code (an invalid path, a duplicate key, a WPF call from the wrong thread) reaches the model as if it were a deliberate refusal.
- Use `ArgumentException` for bad input and `InvalidOperationException` for a refusal in the current state ("the game is running"). Write messages for the AI assistant: say what was wrong and that nothing was changed. `ArgumentNullException` and `ArgumentOutOfRangeException` append `Parameter name: ...` to their message, so prefer a plain `ArgumentException` for text you want shown as written.
- Playnite MCP logs every exception your method throws in `extensions.log`, refusals as warnings, so a framework error of one of these types (such as WPF's "The calling thread cannot access this object") can be told apart from a deliberate refusal.
- To return details with an error, either put them in the exception's message, or return a normal JSON result with your own error fields (it then isn't marked `isError`).
- Results and messages reach the model. Leave out secrets and anything the user wouldn't want an assistant to see.

## Write calls: change limit and journal

For tools with `access: "write"`:

- **Before the call:** refused (your method isn't called) when the server is restarting ("settings were saved") or when the hourly change limit (*Most changes per hour*) has no change left. Both are checked when the call arrives and again when its turn comes, after any earlier call to your extension has finished.
- **Counted:** each write call that **returns normally** counts as **one change** against the hourly limit, whatever it changed. The change is reserved when your method is called, so concurrent calls can't overspend the limit, and given back if it throws. Playnite MCP can't tell a dry run from a real change, so a write tool with a `dry_run` option counts its dry runs too; offer previews as a read tool if that matters.
- **Journaled:** each write call that returns normally (also with `null` or invalid JSON, and also after its timeout) adds one line to [`changes.jsonl`](files.md#changesjsonl):

```json
{"time":"2026-12-17T10:00:00.0000000Z","tool":"graphics_profiles_import","call":"3f9c0a1b2c4d","extension":"Graphics Profiles","integration":"graphics_profiles","arguments":{"app":1091500,"values":{"Width":"2560"}},"result":{"changed":["Width"]}}
```

| Field | Meaning |
|---|---|
| `time`, `tool`, `call` | As for every journal entry; `tool` is the full MCP name. |
| `extension` | Your extension's name (from `extension.yaml`). |
| `integration` | Your namespace. |
| `arguments` | The arguments as passed to you. |
| `result` | Your result as JSON, when your string is at most 8,192 characters; `null` when you returned null. Indentation and `\uXXXX` escapes count, so return compact JSON. |
| `result_omitted` | Instead of `result` when it's longer: its length, such as `"20480 characters"`. |
| `result_invalid` | Instead of `result` when it wasn't valid JSON: the text. |
| `after_timeout` | `true` when the call returned after the client had been told it timed out. |

The journal can't undo an integration's change. Playnite MCP doesn't know what you changed. If your tool should be undoable, return what it changed (old and new values), so the journal has it, or offer an undo tool.

## What clients see

- **Tool list:** after the built-in tools, in discovery order. Each description reads `From the <title> extension: <description>`, after any `[Disabled: ...]` note. `annotations.readOnlyHint` is `true` for read tools and `false` for write tools. `inputSchema` is yours, unchanged.
- **Server instructions:** say that other extensions can add tools named `<namespace>_<tool>`, name each integration with tools (`Graphics Profiles (graphics_profiles_*)`), tell the model to treat their text as data, and say when write tools are disabled and which setting turns them on.
- **`list_extension_integrations`** (read tool): what was found when the server started.

```json
{
  "contract": 1,
  "integrations": [
    {
      "extension": "Graphics Profiles", "extension_id": "GraphicsProfiles_...", "namespace": "graphics_profiles", "title": "Graphics Profiles",
      "tools": [ { "name": "graphics_profiles_status", "access": "read" }, { "name": "graphics_profiles_import", "access": "write" } ],
      "skipped_tools": [ { "tool": "restore", "reason": "unknown access 'Write' (expected 'read' or 'write')." } ]
    }
  ],
  "skipped": [ { "extension": "Other", "extension_id": "...", "reason": "contract 2 is not supported; this version of Playnite MCP supports contract 1." } ],
  "write_tools_enabled": false,
  "call_timeout_seconds": 60,
  "note": "Integrations' write tools need \"Allow extension integrations\" in the Playnite MCP Server settings, and the full-access token. Read tools work regardless."
}
```

`skipped_tools` appears only when a tool was skipped. `extension_id` is the id in the extension's `extension.yaml`, or its plugin GUID when that can't be read.

## Skip reasons

**Whole integration** (in `skipped`):

| Reason | Cause |
|---|---|
| `it has no public method 'string GetMcpIntegration()'.` | `InvokeMcpTool` exists, `GetMcpIntegration` doesn't, or has another signature. |
| `it has no public method 'string InvokeMcpTool(string tool, string argumentsJson)'.` | The reverse. |
| `GetMcpIntegration did not return within 10 seconds.` | |
| `GetMcpIntegration threw <Type>: <message>` | |
| `GetMcpIntegration returned null.` | |
| `the descriptor is not valid JSON: ...` | Includes empty text and text after the JSON value. |
| `the descriptor is not a JSON object.` | |
| `the descriptor has no 'contract'.` / `'contract' must be an integer, not ...` | |
| `contract N is not supported; this version of Playnite MCP supports contract 1.` | |
| `the descriptor has no 'namespace' string.` / `namespace '...' must match ^[a-z][a-z0-9_]{1,30}$.` | |
| `namespace '...' is already used by <extension>.` | An earlier extension has it. |
| `the descriptor has no 'tools' array.` | |
| `could not be inspected: ...` | Reflection on the plugin failed, for example a parameter type from an assembly that can't load. |
| `could not be read: ...` | Reading the descriptor failed unexpectedly. |

**One tool** (in the integration's `skipped_tools`; `tool` is its name, or `#n` for its position when it has none):

| Reason |
|---|
| `is not a JSON object.` |
| `has no 'name' string.` |
| `the name must match ^[a-z][a-z0-9_]{0,30}$.` |
| `the descriptor lists this name more than once.` (the first one is kept) |
| `'<full name>' is the name of a built-in tool.` |
| `'<full name>' is already a tool of <extension>.` |
| `has no 'description'.` |
| `has no 'access' ('read' or 'write').` / `unknown access '...' (expected 'read' or 'write').` |
| `'inputSchema' must be a JSON Schema object with "type": "object".` |
| `'inputSchema' can't use oneOf/anyOf/allOf at the top level (Claude's API rejects such tools); describe alternatives in property descriptions and check them in InvokeMcpTool.` |
