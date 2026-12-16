using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Playnite.SDK;
using Playnite.SDK.Models;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tools
{
    /// <summary>
    /// A kind of library value (tag, genre, company, ...): its database collection and the game fields that refer to
    /// it by id. Platforms and completion statuses are not offered: emulator profiles and Playnite's settings refer to
    /// them too, which these tools could not keep consistent.
    /// </summary>
    public class ValueKind
    {
        public class GameField
        {
            public string Key;
            public Func<Game, List<Guid>> Get;
            public Action<Game, List<Guid>> Set;
        }

        public string Key { get; private set; }
        public string Singular { get; private set; }
        public List<GameField> Fields { get; private set; }
        public Func<IGameDatabaseAPI, List<DatabaseObject>> Items { get; private set; }
        public Func<IGameDatabaseAPI, string, DatabaseObject> Add { get; private set; }
        public Action<IGameDatabaseAPI, DatabaseObject> Update { get; private set; }
        public Action<IGameDatabaseAPI, Guid> Remove { get; private set; }

        private static ValueKind Of<T>(string key, string singular, Func<IGameDatabaseAPI, IItemCollection<T>> collection, params GameField[] fields)
            where T : DatabaseObject
        {
            return new ValueKind
            {
                Key = key,
                Singular = singular,
                Fields = fields.ToList(),
                Items = db => LibraryIndex.Snapshot(collection(db)).Cast<DatabaseObject>().ToList(),
                Add = (db, name) => collection(db).Add(name),
                Update = (db, item) => collection(db).Update((T)item),
                Remove = (db, id) => collection(db).Remove(id)
            };
        }

        private static GameField Many(string key, Func<Game, List<Guid>> get, Action<Game, List<Guid>> set) =>
            new GameField { Key = key, Get = g => get(g) ?? new List<Guid>(), Set = (g, ids) => set(g, ids.Count == 0 ? null : ids) };

        public static readonly ValueKind[] All =
        {
            Of("tags", "tag", db => db.Tags, Many("tags", g => g.TagIds, (g, v) => g.TagIds = v)),
            Of("genres", "genre", db => db.Genres, Many("genres", g => g.GenreIds, (g, v) => g.GenreIds = v)),
            Of("categories", "category", db => db.Categories, Many("categories", g => g.CategoryIds, (g, v) => g.CategoryIds = v)),
            Of("features", "feature", db => db.Features, Many("features", g => g.FeatureIds, (g, v) => g.FeatureIds = v)),
            Of("series", "series", db => db.Series, Many("series", g => g.SeriesIds, (g, v) => g.SeriesIds = v)),
            Of("companies", "company", db => db.Companies,
                Many("developers", g => g.DeveloperIds, (g, v) => g.DeveloperIds = v),
                Many("publishers", g => g.PublisherIds, (g, v) => g.PublisherIds = v)),
            Of("age_ratings", "age rating", db => db.AgeRatings, Many("age_ratings", g => g.AgeRatingIds, (g, v) => g.AgeRatingIds = v)),
            Of("regions", "region", db => db.Regions, Many("regions", g => g.RegionIds, (g, v) => g.RegionIds = v)),
            Of("sources", "source", db => db.Sources, new GameField
            {
                Key = "source",
                Get = g => g.SourceId == Guid.Empty ? new List<Guid>() : new List<Guid> { g.SourceId },
                Set = (g, ids) => g.SourceId = ids.FirstOrDefault()
            })
        };

        public static readonly string[] Keys = All.Select(k => k.Key).ToArray();

        public static ValueKind Find(JObject args)
        {
            var given = Args.String(args, "field");
            if (given == "platforms" || given == "completion_statuses")
            {
                throw new McpToolException("Platforms and completion statuses can't be renamed, merged or deleted this way: " +
                    "emulators and Playnite's settings refer to them too. Use Playnite's Library manager.");
            }

            var key = Args.Enum(args, "field", Keys, null) ?? throw new McpToolException(
                $"'field' is required: one of {string.Join(", ", Keys)}. Platforms and completion statuses can't be changed this way.");
            return All.First(k => k.Key == key);
        }

        /// <summary>
        /// The value with this id or name: an exact name first, then ignoring surrounding spaces, then case too. When
        /// several values match at the first step that matches any (such as "RPG" and "Rpg" for "rpg", or "Action" and
        /// "Action " given that arguments are trimmed), it refuses and lists their ids, which then name them exactly.
        /// </summary>
        public DatabaseObject Named(IGameDatabaseAPI db, string name)
        {
            var items = Items(db);
            if (Guid.TryParse(name, out var id) && items.FirstOrDefault(i => i.Id == id) is DatabaseObject byId)
            {
                return byId;
            }

            var trimmed = name.Trim();
            var steps = new Func<DatabaseObject, bool>[]
            {
                i => string.Equals(i.Name, name, StringComparison.Ordinal),
                i => string.Equals(i.Name?.Trim(), trimmed, StringComparison.Ordinal),
                i => string.Equals(i.Name?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)
            };

            foreach (var step in steps)
            {
                var found = items.Where(step).ToList();
                if (found.Count == 1)
                {
                    return found[0];
                }

                if (found.Count > 1)
                {
                    throw new McpToolException($"Several {Key} match '{name}': " +
                        string.Join(", ", found.Select(i => $"'{i.Name}' (id {i.Id})")) + ". Give the id instead. " + ValueTool.Nothing);
                }
            }

            return null;
        }

        public bool Uses(Game game, Guid id) => Fields.Any(f => f.Get(game).Contains(id));
    }

    /// <summary>Shared checks, journal and game updates for the library value tools.</summary>
    public abstract class ValueTool : IMcpWriteTool
    {
        public const int MaxNameLength = 100;
        public const string Nothing = "Nothing was changed.";

        protected static readonly ILogger logger = LogManager.GetLogger();

        protected readonly IPlayniteAPI Api;
        protected readonly WriteGate Gate;

        protected ValueTool(IPlayniteAPI api, WriteGate gate)
        {
            Api = api;
            Gate = gate ?? WriteGate.Unrestricted();
        }

        public abstract string Name { get; }
        public abstract string Description { get; }
        public abstract JObject InputSchema { get; }

        protected static JObject FieldProperty => new JObject
        {
            ["type"] = "string",
            ["enum"] = new JArray(ValueKind.Keys),
            ["description"] = "Which values: companies covers developers and publishers."
        };

        public object Execute(JObject arguments)
        {
            var kind = ValueKind.Find(arguments);
            return PresetFormat.OnUiThread(Api, () =>
            {
                if (!Gate.IsOpen)
                {
                    throw new McpToolException(WriteTool.GateClosedMessage);
                }

                var call = new Call { Id = Guid.NewGuid().ToString("N").Substring(0, 12), Kind = kind, Db = Api.Database };
                return Run(arguments, call);
            });
        }

        protected abstract JObject Run(JObject arguments, Call call);

        protected class Call
        {
            public string Id;
            public ValueKind Kind;
            public IGameDatabaseAPI Db;
            public List<JObject> Journal = new List<JObject>();
            public JArray Updated = new JArray();
            public JArray Failed = new JArray();
            public int Changes;
        }

        protected static string NameArg(JObject args, string key)
        {
            var name = Args.String(args, key)?.Trim();
            if (string.IsNullOrEmpty(name))
            {
                throw new McpToolException($"'{key}' is required. {Nothing}");
            }

            if (name.Length > MaxNameLength)
            {
                throw new McpToolException($"'{key}' can be at most {MaxNameLength} characters. {Nothing}");
            }

            return name;
        }

        protected DatabaseObject Existing(Call call, string name) =>
            call.Kind.Named(call.Db, name) ?? throw new McpToolException(
                $"There is no {call.Kind.Singular} named '{name}'. list_values shows the names in use. {Nothing}");

        protected void CheckBudget(int planned)
        {
            if (planned > Gate.Budget.Remaining)
            {
                throw new McpToolException(
                    $"This call would make {planned} changes, but only {Gate.Budget.Remaining} more are allowed in the next hour " +
                    $"(limit {Gate.Budget.MaxChangesPerHour} per hour, set in the Playnite MCP Server settings). {Nothing}");
            }
        }

        protected JObject Entry(Call call, JObject details)
        {
            var entry = new JObject
            {
                ["time"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                ["tool"] = Name,
                ["call"] = call.Id
            };
            entry.Merge(details);
            return entry;
        }

        /// <summary>The game's values of this kind by field, in update_game_metadata's form (names).</summary>
        private JObject ValueOf(Call call, Game game)
        {
            var names = call.Kind.Items(call.Db).ToDictionary(i => i.Id, i => i.Name);
            var value = new JObject();
            foreach (var field in call.Kind.Fields)
            {
                var list = field.Get(game).Select(id => names.TryGetValue(id, out var n) ? n : null).Where(n => n != null).ToList();
                value[field.Key] = field.Key == "source" ? (JToken)list.FirstOrDefault() : new JArray(list);
            }

            return value;
        }

        /// <summary>
        /// Replaces <paramref name="from"/> ids in every game that uses them, by <paramref name="into"/> (or removes them
        /// when it is null), journaling each game. Returns false if any game failed to save, so the caller keeps the values.
        /// </summary>
        protected bool Replace(Call call, List<Game> games, HashSet<Guid> from, Guid? into)
        {
            var ok = true;
            foreach (var game in games)
            {
                var original = game.GetCopy();
                var before = ValueOf(call, game);
                try
                {
                    foreach (var field in call.Kind.Fields)
                    {
                        var ids = field.Get(game);
                        if (!ids.Any(from.Contains))
                        {
                            continue;
                        }

                        var replaced = ids.Select(id => from.Contains(id) && into.HasValue ? into.Value : id)
                            .Where(id => !from.Contains(id)).Distinct().ToList();
                        field.Set(game, replaced);
                    }

                    call.Db.Games.Update(game);
                }
                catch (Exception e)
                {
                    original.CopyDiffTo(game);
                    logger.Error(e, $"MCP {Name} could not change game {game.Id}.");
                    call.Failed.Add(new JObject { ["id"] = game.Id.ToString(), ["name"] = game.Name, ["error"] = e.Message });
                    ok = false;
                    continue;
                }

                call.Changes++;
                call.Updated.Add(new JObject { ["id"] = game.Id.ToString(), ["name"] = game.Name });
                call.Journal.Add(Entry(call, new JObject
                {
                    ["id"] = game.Id.ToString(),
                    ["name"] = game.Name,
                    ["before"] = before,
                    ["after"] = ValueOf(call, game)
                }));
            }

            return ok;
        }

        protected List<Game> GamesUsing(Call call, HashSet<Guid> ids) =>
            LibraryIndex.Snapshot(call.Db.Games).Where(g => ids.Any(id => call.Kind.Uses(g, id))).ToList();

        /// <summary>Saved filter presets whose filter names one of these values, which then needs updating by hand.</summary>
        protected static JArray PresetsReferring(IGameDatabaseAPI db, IEnumerable<Guid> ids)
        {
            var wanted = ids.Select(id => id.ToString()).ToList();
            var presets = new JArray();
            foreach (var preset in LibraryIndex.Snapshot(db.FilterPresets))
            {
                string settings;
                try
                {
                    settings = JsonConvert.SerializeObject(preset.Settings);
                }
                catch (Exception)
                {
                    continue;
                }

                if (wanted.Any(id => settings.IndexOf(id, StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    presets.Add(preset.Name);
                }
            }

            return presets;
        }

        /// <summary>Runs <paramref name="work"/> in one buffered update, then charges the budget and writes the journal.</summary>
        protected JObject Commit(Call call, Action work, Func<JObject> result)
        {
            Exception afterSave = null;
            var buffer = call.Db.BufferedUpdate();
            try
            {
                work();
            }
            finally
            {
                try
                {
                    buffer.Dispose();
                }
                catch (Exception e)
                {
                    afterSave = e;
                    logger.Error(e, $"MCP {Name}: error after the changes were saved.");
                }

                Gate.Budget.Record(call.Changes);
                Gate.Journal(call.Journal);
            }

            var json = result();
            if (call.Updated.Count > 0)
            {
                json["games_updated"] = call.Updated.Count;
                json["games"] = new JArray(call.Updated.Take(WriteTool.MaxListedGames));
            }

            if (call.Failed.Count > 0)
            {
                json["failed"] = call.Failed;
            }

            if (afterSave != null)
            {
                json["warning"] = "The changes were saved, but Playnite reported an error afterwards (see its extensions.log): " +
                    afterSave.Message + " Do not repeat this call.";
            }

            return json;
        }
    }

    public class RenameValueTool : ValueTool
    {
        public RenameValueTool(IPlayniteAPI api, WriteGate gate = null) : base(api, gate) { }

        public override string Name => "rename_value";

        public override string Description =>
            "Rename a tag, genre, category, feature, series, company, age rating, region or source everywhere at once: games " +
            "refer to it by id, so they all show the new name. Refused if another value already has the new name: use " +
            "merge_values for that. Journaled with the old name, so renaming back undoes it.";

        public override JObject InputSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["field"] = FieldProperty,
                ["name"] = new JObject { ["type"] = "string", ["description"] = "Current name." },
                ["new_name"] = new JObject { ["type"] = "string", ["description"] = $"New name, at most {MaxNameLength} characters." }
            },
            ["required"] = new JArray("field", "name", "new_name")
        };

        protected override JObject Run(JObject arguments, Call call)
        {
            var name = NameArg(arguments, "name");
            var newName = NameArg(arguments, "new_name");
            var item = Existing(call, Args.String(arguments, "name"));
            if (item.Name == newName)
            {
                return new JObject { ["unchanged"] = true, ["name"] = newName };
            }

            var clash = call.Kind.Items(call.Db).FirstOrDefault(i => i.Id != item.Id && string.Equals(i.Name?.Trim(), newName, StringComparison.OrdinalIgnoreCase));
            if (clash != null)
            {
                throw new McpToolException($"Another {call.Kind.Singular} is already named '{clash.Name}'. To combine them, use merge_values. {Nothing}");
            }

            CheckBudget(1);
            var oldName = item.Name;
            return Commit(call, () =>
            {
                item.Name = newName;
                try
                {
                    call.Kind.Update(call.Db, item);
                }
                catch (Exception)
                {
                    // The live object is Playnite's: put it back so it shows what the database still has.
                    item.Name = oldName;
                    throw;
                }

                call.Changes++;
                call.Journal.Add(Entry(call, new JObject
                {
                    ["renamed_" + call.Kind.Singular.Replace(' ', '_')] = new JObject { ["id"] = item.Id.ToString(), ["before"] = oldName, ["after"] = newName }
                }));
            }, () => new JObject
            {
                ["renamed"] = new JObject { ["id"] = item.Id.ToString(), ["before"] = oldName, ["after"] = newName },
                ["games_using"] = GamesUsing(call, new HashSet<Guid> { item.Id }).Count
            });
        }
    }

    public class MergeValuesTool : ValueTool
    {
        public const int MaxNames = 20;

        public MergeValuesTool(IPlayniteAPI api, WriteGate gate = null) : base(api, gate) { }

        public override string Name => "merge_values";

        public override string Description =>
            "Merge tags, genres, categories, features, series, companies, age ratings, regions or sources into one: every game " +
            "with any of 'names' gets 'into' instead (created if it doesn't exist), and the merged values are deleted. For " +
            "companies, developers and publishers are both updated. Each changed game is journaled in update_game_metadata's " +
            "form (so 'before' restores it there, except for sources); saved filter presets that use a merged value are listed, " +
            "because they then need updating. Only when the user asks; say how many games will change first (list_values).";

        public override JObject InputSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["field"] = FieldProperty,
                ["names"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "string" }, ["description"] = $"Values to merge away, up to {MaxNames}." },
                ["into"] = new JObject { ["type"] = "string", ["description"] = "The value to keep, existing or new." }
            },
            ["required"] = new JArray("field", "names", "into")
        };

        protected override JObject Run(JObject arguments, Call call)
        {
            var names = Args.StringList(arguments, "names") ?? throw new McpToolException($"'names' is required. {Nothing}");
            if (names.Count == 0 || names.Count > MaxNames)
            {
                throw new McpToolException($"Give 1 to {MaxNames} names. {Nothing}");
            }

            var intoName = NameArg(arguments, "into");
            var into = call.Kind.Named(call.Db, intoName);
            var from = names.Select(n => Existing(call, n)).GroupBy(i => i.Id).Select(g => g.First()).Where(i => into == null || i.Id != into.Id).ToList();
            if (from.Count == 0)
            {
                throw new McpToolException($"Every name given is '{into?.Name}' itself. {Nothing}");
            }

            var fromIds = new HashSet<Guid>(from.Select(i => i.Id));
            var games = GamesUsing(call, fromIds);
            var presets = PresetsReferring(call.Db, fromIds);
            CheckBudget(games.Count + from.Count + (into == null ? 1 : 0));

            var created = false;
            var deleted = new JArray();
            var kept = new JArray();
            return Commit(call, () =>
            {
                if (into == null)
                {
                    into = call.Kind.Add(call.Db, intoName);
                    created = true;
                    call.Changes++;
                    call.Journal.Add(Entry(call, new JObject { ["created_" + Key(call)] = new JObject { ["id"] = into.Id.ToString(), ["name"] = into.Name } }));
                }

                var allSaved = Replace(call, games, fromIds, into.Id);
                foreach (var item in from)
                {
                    // A game that failed to save still uses the value, so it stays.
                    if (!allSaved && GamesUsing(call, new HashSet<Guid> { item.Id }).Count > 0)
                    {
                        kept.Add(item.Name);
                        continue;
                    }

                    try
                    {
                        call.Kind.Remove(call.Db, item.Id);
                    }
                    catch (Exception e)
                    {
                        logger.Error(e, $"MCP {Name} could not delete {call.Kind.Singular} {item.Id}.");
                        kept.Add(item.Name);
                        call.Failed.Add(new JObject { ["value"] = item.Name, ["id"] = item.Id.ToString(), ["error"] = e.Message });
                        continue;
                    }

                    call.Changes++;
                    deleted.Add(item.Name);
                    call.Journal.Add(Entry(call, new JObject { ["deleted_" + Key(call)] = new JObject { ["id"] = item.Id.ToString(), ["name"] = item.Name } }));
                }
            }, () =>
            {
                var result = new JObject
                {
                    ["into"] = new JObject { ["id"] = into.Id.ToString(), ["name"] = into.Name, ["created"] = created },
                    ["deleted"] = deleted
                };

                if (kept.Count > 0)
                {
                    result["kept"] = kept;
                    result["note"] = "Some values were kept: games that still use them could not be saved, or the value itself could not be deleted (see 'failed').";
                }

                if (presets.Count > 0)
                {
                    result["filter_presets_to_check"] = presets;
                }

                return result;
            });
        }

        private static string Key(Call call) => call.Kind.Singular.Replace(' ', '_');
    }

    public class DeleteValuesTool : ValueTool
    {
        public const int MaxNames = 50;

        public DeleteValuesTool(IPlayniteAPI api, WriteGate gate = null) : base(api, gate) { }

        public override string Name => "delete_values";

        public override string Description =>
            "Delete tags, genres, categories, features, series, companies, age ratings, regions or sources from the library: by " +
            "'names', or every value no game uses with unused: true (for companies: neither as developer nor publisher). Values " +
            "games still use are refused unless remove_from_games is true, which takes them off those games first (each game " +
            "journaled in update_game_metadata's form). Saved filter presets that use a deleted value are listed. Only when the user asks.";

        public override JObject InputSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["field"] = FieldProperty,
                ["names"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "string" }, ["description"] = $"Values to delete, up to {MaxNames}." },
                ["unused"] = new JObject { ["type"] = "boolean", ["description"] = "Instead of names: every value of this field that no game uses." },
                ["remove_from_games"] = new JObject { ["type"] = "boolean", ["description"] = "Also delete values games use, taking them off those games." }
            },
            ["required"] = new JArray("field")
        };

        protected override JObject Run(JObject arguments, Call call)
        {
            var names = Args.StringList(arguments, "names");
            var unused = Args.Bool(arguments, "unused") ?? false;
            var removeFromGames = Args.Bool(arguments, "remove_from_games") ?? false;
            if (unused == (names != null && names.Count > 0))
            {
                throw new McpToolException($"Give either 'names' or unused: true. {Nothing}");
            }

            if (names != null && names.Count > MaxNames)
            {
                throw new McpToolException($"At most {MaxNames} names. {Nothing}");
            }

            var games = LibraryIndex.Snapshot(call.Db.Games);
            var used = new HashSet<Guid>(games.SelectMany(g => call.Kind.Fields.SelectMany(f => f.Get(g))));
            List<DatabaseObject> items;
            if (unused)
            {
                if (removeFromGames)
                {
                    throw new McpToolException($"remove_from_games does not apply to unused values. {Nothing}");
                }

                items = call.Kind.Items(call.Db).Where(i => !used.Contains(i.Id)).ToList();
            }
            else
            {
                items = names.Select(n => Existing(call, n)).GroupBy(i => i.Id).Select(g => g.First()).ToList();
                var inUse = items.Where(i => used.Contains(i.Id)).ToList();
                if (inUse.Count > 0 && !removeFromGames)
                {
                    var counts = inUse.Select(i => $"'{i.Name}' ({games.Count(g => call.Kind.Uses(g, i.Id))} games)");
                    throw new McpToolException($"Games still use {string.Join(", ", counts)}. Set remove_from_games to take them off those games, " +
                        $"or use merge_values to replace them. {Nothing}");
                }
            }

            var ids = new HashSet<Guid>(items.Select(i => i.Id));
            var affected = removeFromGames ? GamesUsing(call, ids) : new List<Game>();
            var presets = PresetsReferring(call.Db, ids);
            CheckBudget(items.Count + affected.Count);

            var deleted = new JArray();
            var kept = new JArray();
            var key = call.Kind.Singular.Replace(' ', '_');
            return Commit(call, () =>
            {
                var allSaved = affected.Count == 0 || Replace(call, affected, ids, null);
                foreach (var item in items)
                {
                    if (!allSaved && GamesUsing(call, new HashSet<Guid> { item.Id }).Count > 0)
                    {
                        kept.Add(item.Name);
                        continue;
                    }

                    try
                    {
                        call.Kind.Remove(call.Db, item.Id);
                    }
                    catch (Exception e)
                    {
                        logger.Error(e, $"MCP {Name} could not delete {call.Kind.Singular} {item.Id}.");
                        kept.Add(item.Name);
                        call.Failed.Add(new JObject { ["value"] = item.Name, ["id"] = item.Id.ToString(), ["error"] = e.Message });
                        continue;
                    }

                    call.Changes++;
                    deleted.Add(item.Name);
                    call.Journal.Add(Entry(call, new JObject { ["deleted_" + key] = new JObject { ["id"] = item.Id.ToString(), ["name"] = item.Name } }));
                }
            }, () =>
            {
                var result = new JObject { ["deleted"] = deleted };
                if (deleted.Count == 0 && kept.Count == 0)
                {
                    result["note"] = unused ? $"Every {call.Kind.Singular} is used by at least one game." : "Nothing to delete.";
                }

                if (kept.Count > 0)
                {
                    result["kept"] = kept;
                    result["note"] = "Some values were kept: games that still use them could not be saved, or the value itself could not be deleted (see 'failed').";
                }

                if (presets.Count > 0)
                {
                    result["filter_presets_to_check"] = presets;
                }

                return result;
            });
        }
    }
}
