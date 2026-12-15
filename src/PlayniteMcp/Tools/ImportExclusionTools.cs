using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Playnite;
using Playnite.SDK;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tools
{
    /// <summary>
    /// Playnite's import exclusions: games a library add-on finds but Playnite does not import. Playnite checks them by
    /// id, which is a hash of the store id and the library add-on id (ImportExclusionItem.GetId), so an exclusion
    /// re-added with the same store id and library has the same id and works the same.
    /// </summary>
    public static class ExclusionFormat
    {
        public const int MaxItems = 50;

        private static readonly Regex nameWithId = new Regex(@"^(.*) \(id ([0-9a-fA-F-]{36})\)$");

        /// <summary>Library add-ons by id, without Playnite's own entry: its games are never imported.</summary>
        public static Dictionary<Guid, string> Libraries(IPlayniteAPI api)
        {
            var libraries = PresetFormat.Libraries(api);
            libraries.Remove(Guid.Empty);
            return libraries;
        }

        public static string LibraryName(ImportExclusionItem item, Dictionary<Guid, string> libraries) =>
            !string.IsNullOrEmpty(item.LibraryName) ? item.LibraryName : libraries.TryGetValue(item.LibraryId, out var name) ? name : "Unknown";

        public static JObject Row(ImportExclusionItem item, Dictionary<Guid, string> libraries)
        {
            var row = new JObject { ["id"] = item.Id.ToString() };
            if (!string.IsNullOrEmpty(item.Name))
            {
                row["name"] = item.Name;
            }

            row["game_id"] = item.GameId;
            row["library"] = LibraryName(item, libraries);
            return row;
        }

        /// <summary>The exclusion in add_import_exclusions' item form, with the library id, so it can be re-added as it was.</summary>
        public static JObject Item(ImportExclusionItem item, Dictionary<Guid, string> libraries)
        {
            var row = new JObject { ["game_id"] = item.GameId, ["library"] = $"{LibraryName(item, libraries)} (id {item.LibraryId})" };
            if (!string.IsNullOrEmpty(item.Name))
            {
                row["name"] = item.Name;
            }

            return row;
        }

        /// <summary>A library add-on by name, by id, or as "Name (id ...)"; ids of add-ons that are not installed are kept.</summary>
        public static Tuple<Guid, string> Library(string text, Dictionary<Guid, string> libraries)
        {
            var withId = nameWithId.Match(text);
            if (withId.Success || Guid.TryParse(text, out _))
            {
                var id = Guid.Parse(withId.Success ? withId.Groups[2].Value : text);
                if (id == Guid.Empty)
                {
                    throw new McpToolException("Games added to Playnite by hand are never imported, so they cannot be excluded.");
                }

                return Tuple.Create(id, libraries.TryGetValue(id, out var installed) ? installed : withId.Success ? withId.Groups[1].Value : "Unknown");
            }

            var named = libraries.Where(l => string.Equals(l.Value, text, StringComparison.OrdinalIgnoreCase)).ToList();
            if (named.Count == 0)
            {
                throw new McpToolException(
                    $"Unknown library '{text}'. Installed libraries: {string.Join(", ", libraries.Values.OrderBy(v => v, StringComparer.OrdinalIgnoreCase))}.");
            }

            return Tuple.Create(named[0].Key, named[0].Value);
        }

        public static string NewCallId() => Guid.NewGuid().ToString("N").Substring(0, 12);

        public static string Now() => DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);

        public static McpToolException OverBudget(int planned, ChangeBudget budget, string nothing) => new McpToolException(
            $"This call would make {planned} changes, but only {budget.Remaining} more changes are allowed in the next hour " +
            $"(limit {budget.MaxChangesPerHour} per hour, set in the Playnite MCP Server settings). {nothing}");
    }

    /// <summary>
    /// Playnite's Settings window keeps its own copy of the import exclusions while open and writes it back on Save,
    /// deleting exclusions added meanwhile and re-adding removed ones. Changes to exclusions wait until it is closed.
    /// </summary>
    public static class PlayniteWindows
    {
        /// <summary>For tests: replaces looking at Playnite's open windows.</summary>
        public static Func<bool> SettingsOpenOverride { get; set; }

        public static bool SettingsOpen()
        {
            if (SettingsOpenOverride != null)
            {
                return SettingsOpenOverride();
            }

            var app = System.Windows.Application.Current;
            return app != null && app.Windows.OfType<System.Windows.Window>().Any(w => w.GetType().Name == "SettingsWindow" && w.IsVisible);
        }

        public const string SettingsOpenMessage =
            "Playnite's Settings window is open. It saves its own copy of the import exclusions when closed with Save, " +
            "which would undo this change. Ask the user to close it, then try again. Nothing was changed.";

        /// <summary>Must run on the UI thread.</summary>
        public static void EnsureSettingsClosed()
        {
            if (SettingsOpen())
            {
                throw new McpToolException(SettingsOpenMessage);
            }
        }
    }

    public class ListImportExclusionsTool : IMcpTool
    {
        public const int MaxLimit = 500;

        private readonly IPlayniteAPI api;

        public ListImportExclusionsTool(IPlayniteAPI api)
        {
            this.api = api;
        }

        public string Name => "list_import_exclusions";

        public string Description =>
            "List Playnite's import exclusions: games library add-ons find but Playnite does not import (added by removing a " +
            "game with exclude_from_import, or in Playnite). Each has its id, name, store game_id and library. Sorted by library and name; " +
            "'total' and 'next_offset' for paging.";

        public JObject InputSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["library"] = new JObject { ["type"] = "string", ["description"] = "Only this library add-on, e.g. \"Steam\"." },
                ["query"] = new JObject { ["type"] = "string", ["description"] = "Only names or game ids containing this text." },
                ["limit"] = new JObject { ["type"] = "integer", ["description"] = $"Max rows (default 100, max {MaxLimit})." },
                ["offset"] = new JObject { ["type"] = "integer", ["description"] = "Rows to skip (next_offset)." }
            }
        };

        public object Execute(JObject arguments)
        {
            var library = Args.String(arguments, "library");
            var query = LibraryIndex.SearchableQuery(Args.String(arguments, "query"), "query");
            var limit = Args.Int(arguments, "limit", 100, 1, MaxLimit);
            var offset = Args.Int(arguments, "offset", 0, 0, int.MaxValue);

            var libraries = ExclusionFormat.Libraries(api);
            var items = LibraryIndex.Snapshot(api.Database.ImportExclusions)
                .Where(e => library == null ||
                    string.Equals(ExclusionFormat.LibraryName(e, libraries), library, StringComparison.OrdinalIgnoreCase) ||
                    (libraries.TryGetValue(e.LibraryId, out var installed) && string.Equals(installed, library, StringComparison.OrdinalIgnoreCase)))
                .Where(e => query == null || LibraryIndex.ContainsText(e.Name, query) || LibraryIndex.ContainsText(e.GameId, query))
                .OrderBy(e => ExclusionFormat.LibraryName(e, libraries), StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(e => e.Name ?? e.GameId, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            var page = items.Skip(offset).Take(limit).ToList();
            var result = new JObject
            {
                ["total"] = items.Count,
                ["exclusions"] = new JArray(page.Select(e => ExclusionFormat.Row(e, libraries)))
            };
            if (offset + page.Count < items.Count)
            {
                result["next_offset"] = offset + page.Count;
            }

            return result;
        }
    }

    /// <summary>Removes import exclusions so the next library update imports those games again. Each is journaled whole.</summary>
    public class RemoveImportExclusionsTool : IMcpWriteTool
    {
        private static readonly ILogger logger = LogManager.GetLogger();

        private readonly IPlayniteAPI api;
        private readonly WriteGate gate;

        public RemoveImportExclusionsTool(IPlayniteAPI api, WriteGate gate = null)
        {
            this.api = api;
            this.gate = gate ?? WriteGate.Unrestricted();
        }

        public string Name => "remove_import_exclusions";

        public string Description =>
            $"Remove up to {ExclusionFormat.MaxItems} import exclusions by id (from list_import_exclusions), so the next library update " +
            "imports those games again. Each removed exclusion is journaled in add_import_exclusions' item form, to re-add it.";

        public JObject InputSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["ids"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "string" }, ["description"] = "Exclusion ids." }
            },
            ["required"] = new JArray("ids")
        };

        public object Execute(JObject arguments)
        {
            var ids = Args.StringList(arguments, "ids") ?? throw new McpToolException("'ids' is required.");
            if (ids.Count > ExclusionFormat.MaxItems)
            {
                throw new McpToolException($"At most {ExclusionFormat.MaxItems} exclusions per call.");
            }

            return PresetFormat.OnUiThread(api, () =>
            {
                if (!gate.IsOpen)
                {
                    throw new McpToolException(WriteTool.GateClosedMessage);
                }

                PlayniteWindows.EnsureSettingsClosed();

                // Every id must resolve before anything is removed.
                var collection = api.Database.ImportExclusions;
                var items = new List<ImportExclusionItem>();
                var unknown = new List<string>();
                foreach (var id in ids)
                {
                    var item = Guid.TryParse(id, out var guid) ? collection.Get(guid) : null;
                    if (item == null)
                    {
                        unknown.Add(id);
                    }
                    else if (items.All(i => i.Id != item.Id))
                    {
                        items.Add(item);
                    }
                }

                if (unknown.Count > 0)
                {
                    throw new McpToolException(
                        $"No import exclusion has the id(s) {string.Join(", ", unknown)} (see list_import_exclusions). Nothing was removed.");
                }

                if (items.Count > gate.Budget.Remaining)
                {
                    throw ExclusionFormat.OverBudget(items.Count, gate.Budget, "Nothing was removed.");
                }

                var libraries = ExclusionFormat.Libraries(api);
                var callId = ExclusionFormat.NewCallId();
                var removed = new JArray();
                var failed = new JArray();
                var journal = new List<JObject>();
                foreach (var item in items)
                {
                    var row = ExclusionFormat.Row(item, libraries);
                    var before = ExclusionFormat.Item(item, libraries);
                    try
                    {
                        collection.Remove(item.Id);
                    }
                    catch (Exception e)
                    {
                        logger.Error(e, $"MCP {Name}: error removing import exclusion {item.Id}.");
                        if (collection.Get(item.Id) != null)
                        {
                            row["error"] = e.Message;
                            failed.Add(row);
                            continue;
                        }

                        // Removed, but another add-on failed when told about it.
                        row["warning"] = "Removed, but Playnite reported an error afterwards: " + e.Message;
                    }

                    removed.Add(row);
                    journal.Add(new JObject
                    {
                        ["time"] = ExclusionFormat.Now(),
                        ["tool"] = Name,
                        ["call"] = callId,
                        ["id"] = item.Id.ToString(),
                        ["name"] = item.Name,
                        ["removed"] = true,
                        ["before"] = before
                    });
                }

                gate.Budget.Record(removed.Count);
                gate.Journal(journal);
                logger.Info($"MCP {Name}: {removed.Count} removed, {failed.Count} failed.");

                var result = new JObject { ["removed"] = removed };
                if (failed.Count > 0)
                {
                    result["failed"] = failed;
                }

                return result;
            });
        }
    }

    /// <summary>Adds import exclusions by store id and library; the counterpart that undoes remove_import_exclusions.</summary>
    public class AddImportExclusionsTool : IMcpWriteTool
    {
        public const int MaxText = 500;

        private static readonly ILogger logger = LogManager.GetLogger();

        private readonly IPlayniteAPI api;
        private readonly WriteGate gate;

        public AddImportExclusionsTool(IPlayniteAPI api, WriteGate gate = null)
        {
            this.api = api;
            this.gate = gate ?? WriteGate.Unrestricted();
        }

        public string Name => "add_import_exclusions";

        public string Description =>
            $"Add up to {ExclusionFormat.MaxItems} import exclusions, so library updates do not import those games. Games already in " +
            "the library stay (remove_games with exclude_from_import removes and excludes). Also re-adds exclusions from the " +
            "journal of remove_import_exclusions.";

        public JObject InputSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["items"] = new JObject
                {
                    ["type"] = "array",
                    ["items"] = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["game_id"] = new JObject { ["type"] = "string", ["description"] = "The library's store id of the game (a game's game_id)." },
                            ["library"] = new JObject { ["type"] = "string", ["description"] = "Library add-on name (\"Steam\") or id." },
                            ["name"] = new JObject { ["type"] = "string", ["description"] = "Game name to show." }
                        },
                        ["required"] = new JArray("game_id", "library")
                    }
                }
            },
            ["required"] = new JArray("items")
        };

        public object Execute(JObject arguments)
        {
            if (!(arguments["items"] is JArray entries) || entries.Count == 0 || entries.Any(e => !(e is JObject)))
            {
                throw new McpToolException("'items' must be a non-empty array of {\"game_id\", \"library\", \"name\"} objects.");
            }

            if (entries.Count > ExclusionFormat.MaxItems)
            {
                throw new McpToolException($"At most {ExclusionFormat.MaxItems} exclusions per call.");
            }

            return PresetFormat.OnUiThread(api, () =>
            {
                if (!gate.IsOpen)
                {
                    throw new McpToolException(WriteTool.GateClosedMessage);
                }

                PlayniteWindows.EnsureSettingsClosed();

                // Every entry must be valid before anything is added.
                var libraries = ExclusionFormat.Libraries(api);
                var collection = api.Database.ImportExclusions;
                var planned = new List<ImportExclusionItem>();
                var already = new JArray();
                Dictionary<Tuple<Guid, string>, string> names = null;
                foreach (JObject entry in entries)
                {
                    var stray = entry.Properties().Select(p => p.Name).Where(n => n != "game_id" && n != "library" && n != "name").ToList();
                    if (stray.Count > 0)
                    {
                        throw new McpToolException($"Unknown item key(s): {string.Join(", ", stray)}. Items take game_id, library and name.");
                    }

                    var gameId = Text(entry, "game_id") ?? throw new McpToolException("Each item needs 'game_id'.");
                    var library = ExclusionFormat.Library(Text(entry, "library") ?? throw new McpToolException("Each item needs 'library'."), libraries);
                    var name = Text(entry, "name");
                    if (name == null)
                    {
                        names = names ?? GameNames();
                        name = names.TryGetValue(Tuple.Create(library.Item1, gameId), out var known) && !string.IsNullOrEmpty(known) ? known : gameId;
                    }

                    var item = new ImportExclusionItem(gameId, name, library.Item1, library.Item2);
                    var existing = collection.Get(item.Id);
                    if (existing != null)
                    {
                        if (already.All(a => (string)a["id"] != existing.Id.ToString()))
                        {
                            already.Add(ExclusionFormat.Row(existing, libraries));
                        }
                    }
                    else if (planned.All(p => p.Id != item.Id))
                    {
                        planned.Add(item);
                    }
                }

                if (planned.Count > gate.Budget.Remaining)
                {
                    throw ExclusionFormat.OverBudget(planned.Count, gate.Budget, "Nothing was added.");
                }

                var callId = ExclusionFormat.NewCallId();
                var added = new JArray();
                var failed = new JArray();
                var journal = new List<JObject>();
                foreach (var item in planned)
                {
                    var row = ExclusionFormat.Row(item, libraries);
                    try
                    {
                        collection.Add(item);
                    }
                    catch (Exception e)
                    {
                        logger.Error(e, $"MCP {Name}: error adding import exclusion {item.Id}.");
                        if (collection.Get(item.Id) == null)
                        {
                            row["error"] = e.Message;
                            failed.Add(row);
                            continue;
                        }

                        row["warning"] = "Added, but Playnite reported an error afterwards: " + e.Message;
                    }

                    added.Add(row);
                    journal.Add(new JObject
                    {
                        ["time"] = ExclusionFormat.Now(),
                        ["tool"] = Name,
                        ["call"] = callId,
                        ["id"] = item.Id.ToString(),
                        ["name"] = item.Name,
                        ["added"] = true,
                        ["after"] = ExclusionFormat.Item(item, libraries)
                    });
                }

                gate.Budget.Record(added.Count);
                gate.Journal(journal);
                logger.Info($"MCP {Name}: {added.Count} added, {already.Count} already excluded, {failed.Count} failed.");

                var result = new JObject { ["added"] = added };
                if (already.Count > 0)
                {
                    result["already_excluded"] = already;
                }

                if (failed.Count > 0)
                {
                    result["failed"] = failed;
                }

                return result;
            });
        }

        private static string Text(JObject entry, string key)
        {
            var value = Args.String(entry, key);
            if (value != null && value.Length > MaxText)
            {
                throw new McpToolException($"'{key}' is limited to {MaxText} characters.");
            }

            return value;
        }

        /// <summary>Names of library games by add-on and store id; built on first use in a call.</summary>
        private Dictionary<Tuple<Guid, string>, string> GameNames() =>
            LibraryIndex.Snapshot(api.Database.Games)
                .Where(g => g.PluginId != Guid.Empty && !string.IsNullOrEmpty(g.GameId))
                .GroupBy(g => Tuple.Create(g.PluginId, g.GameId))
                .ToDictionary(g => g.Key, g => g.First().Name);
    }
}
