using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tools
{
    /// <summary>
    /// Converts Playnite filter preset settings to and from a readable form: value names instead of ids, labels
    /// instead of enum numbers. The same form is used to read presets and to write them, so a listed filter can be
    /// passed back unchanged and means the same.
    /// </summary>
    public static class PresetFormat
    {
        /// <summary>Stands for "the game has no value" (Playnite's "None" entry in a filter list).</summary>
        public const string NoneValue = "(none)";

        public const int MaxValues = 1000;
        public const int MaxText = 1000;

        private const string MissingYear = "{}";
        private static readonly Regex unknownValue = new Regex(@"^\(unknown ([0-9a-fA-F-]{36})\)$");
        private static readonly Regex valueWithId = new Regex(@"^.* \(id ([0-9a-fA-F-]{36})\)$");
        private static readonly Regex rawEnum = new Regex(@"^\(value (-?\d+)\)$");

        private class IdField
        {
            public string Key;
            public ValueField Field;

            /// <summary>Whether a game can have several values. Playnite matches single-value fields with "any" even with match_all.</summary>
            public bool List;

            public Func<FilterPresetSettings, IdItemFilterItemProperties> Get;
            public Action<FilterPresetSettings, IdItemFilterItemProperties> Set;
        }

        private class EnumField
        {
            public string Key;
            public string[] Labels;
            public Func<FilterPresetSettings, EnumFilterItemProperties> Get;
            public Action<FilterPresetSettings, EnumFilterItemProperties> Set;
        }

        private static readonly IdField[] idFields =
        {
            Id("genres", ValueField.Genres, true, s => s.Genre, (s, v) => s.Genre = v),
            Id("platforms", ValueField.Platforms, true, s => s.Platform, (s, v) => s.Platform = v),
            Id("developers", ValueField.Developers, true, s => s.Developer, (s, v) => s.Developer = v),
            Id("publishers", ValueField.Publishers, true, s => s.Publisher, (s, v) => s.Publisher = v),
            Id("categories", ValueField.Categories, true, s => s.Category, (s, v) => s.Category = v),
            Id("tags", ValueField.Tags, true, s => s.Tag, (s, v) => s.Tag = v),
            Id("features", ValueField.Features, true, s => s.Feature, (s, v) => s.Feature = v),
            Id("series", ValueField.Series, true, s => s.Series, (s, v) => s.Series = v),
            Id("age_ratings", ValueField.AgeRatings, true, s => s.AgeRating, (s, v) => s.AgeRating = v),
            Id("regions", ValueField.Regions, true, s => s.Region, (s, v) => s.Region = v),
            Id("sources", ValueField.Sources, false, s => s.Source, (s, v) => s.Source = v),
            Id("completion_statuses", ValueField.CompletionStatuses, false, s => s.CompletionStatuses, (s, v) => s.CompletionStatuses = v),
            Id("libraries", null, false, s => s.Library, (s, v) => s.Library = v)
        };

        private static readonly string[] scoreLabels = { "0-9", "10-19", "20-29", "30-39", "40-49", "50-59", "60-69", "70-79", "80-89", "90-100", "none" };
        private static readonly string[] timeLabels = { "today", "yesterday", "past_week", "past_month", "past_year", "over_a_year", "never" };

        private static readonly EnumField[] enumFields =
        {
            Enum("user_score", scoreLabels, s => s.UserScore, (s, v) => s.UserScore = v),
            Enum("critic_score", scoreLabels, s => s.CriticScore, (s, v) => s.CriticScore = v),
            Enum("community_score", scoreLabels, s => s.CommunityScore, (s, v) => s.CommunityScore = v),
            Enum("last_played", timeLabels, s => s.LastActivity, (s, v) => s.LastActivity = v),
            Enum("recent_activity", timeLabels, s => s.RecentActivity, (s, v) => s.RecentActivity = v),
            Enum("added", timeLabels, s => s.Added, (s, v) => s.Added = v),
            Enum("modified", timeLabels, s => s.Modified, (s, v) => s.Modified = v),
            Enum("playtime", new[] { "not_played", "under_1h", "1-10h", "10-100h", "100-500h", "500-1000h", "over_1000h" }, s => s.PlayTime, (s, v) => s.PlayTime = v),
            Enum("install_size", new[] { "unknown", "0-100MB", "100MB-1GB", "1-5GB", "5-10GB", "10-20GB", "20-40GB", "40-100GB", "over_100GB" }, s => s.InstallSize, (s, v) => s.InstallSize = v)
        };

        /// <summary>Every key of a preset filter.</summary>
        public static readonly string[] Keys = new[] { "match_all", "installed", "favorite", "hidden", "name", "version", "release_years" }
            .Concat(idFields.Select(f => f.Key))
            .Concat(enumFields.Select(f => f.Key))
            .ToArray();

        public static string Describe() =>
            "Preset filter keys: match_all (true: a game needs ALL values of a list field, not any), installed (true/false), " +
            "favorite (true), hidden (true: only hidden games; presets otherwise show only visible games), name (name contains), version, " +
            $"release_years ([\"2020\", \"{NoneValue}\"]), " +
            string.Join(", ", idFields.Select(f => f.Key)) +
            $" (value names as in list_values, or \"{NoneValue}\" for games without one; except libraries, also {{\"text\":\"rpg\"}} for names containing the text; " +
            "libraries are add-on names like \"Steam\", or \"Playnite\" for games added by hand), " +
            string.Join("; ", enumFields.GroupBy(f => string.Join("|", f.Labels)).Select(g => string.Join(", ", g.Select(f => f.Key)) + ": " + string.Join(" ", g.First().Labels))) + ".";

        private static IdField Id(string key, ValueField field, bool list, Func<FilterPresetSettings, IdItemFilterItemProperties> get, Action<FilterPresetSettings, IdItemFilterItemProperties> set) =>
            new IdField { Key = key, Field = field, List = list, Get = get, Set = set };

        private static EnumField Enum(string key, string[] labels, Func<FilterPresetSettings, EnumFilterItemProperties> get, Action<FilterPresetSettings, EnumFilterItemProperties> set) =>
            new EnumField { Key = key, Labels = labels, Get = get, Set = set };

        private static bool HasIds(IdItemFilterItemProperties value) => value?.Ids?.Count > 0;

        /// <summary>Library add-on names by plugin id; Playnite's own (manually added) games have the empty id.</summary>
        public static Dictionary<Guid, string> Libraries(IPlayniteAPI api)
        {
            var map = new Dictionary<Guid, string> { [Guid.Empty] = "Playnite" };
            foreach (var plugin in api.Addons?.Plugins?.OfType<LibraryPlugin>() ?? Enumerable.Empty<LibraryPlugin>())
            {
                map[plugin.Id] = plugin.Name;
            }

            return map;
        }

        /// <summary>
        /// Which games a preset shows, as Playnite's library view decides it. Playnite's database methods for this drop
        /// match_all (FilterSettings.FromSdkFilterSettings does not copy it) and, without fuzzy name matching, cut the
        /// first letter off the name filter. So: fuzzy matching like the view, then the match_all rule on top.
        /// "Any" always includes "all", so this gives exactly what the view shows.
        /// </summary>
        public static Func<Game, bool> Matcher(LibraryIndex index, FilterPresetSettings settings)
        {
            settings = settings ?? new FilterPresetSettings();
            var matching = new HashSet<Guid>(index.Database.GetFilteredGames(settings, true).Select(g => g.Id));
            if (!settings.UseAndFilteringStyle)
            {
                return g => matching.Contains(g.Id);
            }

            var checks = new List<Func<Game, bool>>();
            foreach (var field in idFields.Where(f => f.List))
            {
                var value = field.Get(settings);
                if (HasIds(value))
                {
                    var ids = value.Ids;
                    checks.Add(g =>
                    {
                        var gameIds = field.Field.GameIds(g).ToList();
                        return ids.All(id => id == Guid.Empty ? gameIds.Count == 0 : gameIds.Contains(id));
                    });
                }
                else if (!string.IsNullOrEmpty(value?.Text))
                {
                    var texts = value.Text.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(t => t.Trim()).Where(t => t.Length > 0).ToList();
                    checks.Add(g =>
                    {
                        var names = index.Names(field.Field, g);
                        return texts.All(t => names.Any(n => n.IndexOf(t, StringComparison.InvariantCultureIgnoreCase) >= 0));
                    });
                }
            }

            return g => matching.Contains(g.Id) && checks.All(c => c(g));
        }

        /// <summary>The preset in the form save_filter_preset takes, so it can be re-created from this.</summary>
        public static JObject Describe(FilterPreset preset, LibraryIndex index, Dictionary<Guid, string> libraries)
        {
            var row = new JObject
            {
                ["id"] = preset.Id.ToString(),
                ["name"] = preset.Name,
                ["filter"] = ToJson(preset.Settings, index, libraries)
            };
            var sort = SortJson(preset);
            if (sort != null)
            {
                row["sort"] = sort;
            }

            if (preset.GroupingOrder != null)
            {
                row["group"] = Snake(preset.GroupingOrder.Value.ToString());
            }

            if (preset.ShowInFullscreeQuickSelection)
            {
                row["fullscreen_quick_selection"] = true;
            }

            return row;
        }

        public static JObject ToJson(FilterPresetSettings settings, LibraryIndex index, Dictionary<Guid, string> libraries)
        {
            var result = new JObject();
            if (settings == null)
            {
                return result;
            }

            if (settings.UseAndFilteringStyle)
            {
                result["match_all"] = true;
            }

            if (settings.IsInstalled != settings.IsUnInstalled)
            {
                result["installed"] = settings.IsInstalled;
            }

            if (settings.Favorite)
            {
                result["favorite"] = true;
            }

            if (settings.Hidden)
            {
                result["hidden"] = true;
            }

            if (!string.IsNullOrEmpty(settings.Name))
            {
                result["name"] = settings.Name;
            }

            if (!string.IsNullOrEmpty(settings.Version))
            {
                result["version"] = settings.Version;
            }

            if (settings.ReleaseYear?.Values?.Count > 0)
            {
                result["release_years"] = new JArray(settings.ReleaseYear.Values.Select(v => v == MissingYear ? NoneValue : v));
            }

            foreach (var field in idFields)
            {
                // Playnite uses the ids when both are set.
                var value = field.Get(settings);
                if (HasIds(value))
                {
                    var names = field.Field == null ? libraries : index.NameMap(field.Field);
                    var ambiguous = new HashSet<string>(
                        names.GroupBy(n => n.Value ?? "", StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key),
                        StringComparer.OrdinalIgnoreCase);
                    result[field.Key] = new JArray(value.Ids.Select(id =>
                        id == Guid.Empty && field.Field != null ? NoneValue :
                        !names.TryGetValue(id, out var name) || string.IsNullOrEmpty(name) ? $"(unknown {id})" :
                        ambiguous.Contains(name) ? $"{name} (id {id})" : name));
                }
                else if (!string.IsNullOrEmpty(value?.Text))
                {
                    result[field.Key] = new JObject { ["text"] = value.Text };
                }
            }

            foreach (var field in enumFields)
            {
                var values = field.Get(settings)?.Values;
                if (values?.Count > 0)
                {
                    result[field.Key] = new JArray(values.Select(v => v >= 0 && v < field.Labels.Length ? field.Labels[v] : $"(value {v})"));
                }
            }

            return result;
        }

        /// <summary>
        /// Applies a filter in readable form to <paramref name="settings"/>: every key given replaces that condition,
        /// null or [] clears it, and keys not given are kept.
        /// </summary>
        public static void Apply(JObject filter, FilterPresetSettings settings, LibraryIndex index, Dictionary<Guid, string> libraries)
        {
            var unknown = filter.Properties().Select(p => p.Name).Where(n => !Keys.Contains(n)).ToList();
            if (unknown.Count > 0)
            {
                throw new McpToolException($"Unknown preset filter key(s): {string.Join(", ", unknown)}. Valid: {string.Join(", ", Keys)}.");
            }

            bool Given(string key) => filter.Property(key) != null;

            if (Given("match_all"))
            {
                settings.UseAndFilteringStyle = Args.Bool(filter, "match_all") ?? false;
            }

            if (Given("installed"))
            {
                var installed = Args.Bool(filter, "installed");
                settings.IsInstalled = installed == true;
                settings.IsUnInstalled = installed == false;
            }

            if (Given("favorite"))
            {
                settings.Favorite = Args.Bool(filter, "favorite") ?? false;
            }

            if (Given("hidden"))
            {
                settings.Hidden = Args.Bool(filter, "hidden") ?? false;
            }

            if (Given("name"))
            {
                settings.Name = Text(filter, "name");
            }

            if (Given("version"))
            {
                settings.Version = Text(filter, "version");
            }

            if (Given("release_years"))
            {
                var years = new List<string>();
                foreach (var year in Args.StringList(filter, "release_years") ?? new List<string>())
                {
                    if (year == NoneValue)
                    {
                        years.Add(MissingYear);
                    }
                    else if (int.TryParse(year, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number <= 9999)
                    {
                        // Playnite compares with the year's ToString(), so "02020" would never match.
                        years.Add(number.ToString(CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        throw new McpToolException($"'release_years' takes years like \"2020\" or \"{NoneValue}\", not '{year}'.");
                    }
                }

                settings.ReleaseYear = years.Count > 0 ? new StringFilterItemProperties(years.Distinct().ToList()) : null;
            }

            foreach (var field in idFields)
            {
                if (Given(field.Key))
                {
                    field.Set(settings, IdValue(field, filter[field.Key], index, libraries));
                }
            }

            foreach (var field in enumFields)
            {
                if (!Given(field.Key))
                {
                    continue;
                }

                var numbers = new List<int>();
                foreach (var label in Args.StringList(filter, field.Key) ?? new List<string>())
                {
                    var number = Array.FindIndex(field.Labels, l => string.Equals(l, label, StringComparison.OrdinalIgnoreCase));
                    var raw = rawEnum.Match(label);
                    if (number < 0 && raw.Success)
                    {
                        // Keeps a value this server has no label for when a listed filter is passed back.
                        number = int.Parse(raw.Groups[1].Value, CultureInfo.InvariantCulture);
                    }
                    else if (number < 0)
                    {
                        throw new McpToolException($"'{field.Key}' takes {string.Join(", ", field.Labels)}; not '{label}'.");
                    }

                    numbers.Add(number);
                }

                field.Set(settings, numbers.Count > 0 ? new EnumFilterItemProperties(numbers.Distinct().ToList()) : null);
            }
        }

        private static string Text(JObject filter, string key)
        {
            var text = Args.String(filter, key);
            if (text != null && text.Length > MaxText)
            {
                throw new McpToolException($"'{key}' is limited to {MaxText} characters.");
            }

            return string.IsNullOrWhiteSpace(text) ? null : text;
        }

        private static IdItemFilterItemProperties IdValue(IdField field, JToken value, LibraryIndex index, Dictionary<Guid, string> libraries)
        {
            if (value == null || value.Type == JTokenType.Null)
            {
                return null;
            }

            if (value is JObject textFilter)
            {
                if (field.Field == null)
                {
                    // Playnite's library filter only handles ids: a text there makes its filtering throw.
                    throw new McpToolException("'libraries' takes add-on names, not {\"text\": ...}.");
                }

                if (textFilter.Properties().Any(p => p.Name != "text"))
                {
                    throw new McpToolException($"'{field.Key}' as an object takes only 'text'.");
                }

                var text = Text(textFilter, "text");
                return text == null ? null : new IdItemFilterItemProperties(text);
            }

            var names = Args.StringList(new JObject { [field.Key] = value }, field.Key);
            if (names == null || names.Count == 0)
            {
                return null;
            }

            if (names.Count > MaxValues)
            {
                throw new McpToolException($"'{field.Key}' takes at most {MaxValues} values.");
            }

            var ids = new List<Guid>();
            foreach (var name in names)
            {
                var unknown = unknownValue.Match(name);
                var withId = valueWithId.Match(name);
                if (unknown.Success || withId.Success)
                {
                    // An exact id: a value deleted from the library, or one of several values with the same name.
                    ids.Add(Guid.Parse((unknown.Success ? unknown : withId).Groups[1].Value));
                }
                else if (name == NoneValue && field.Field != null)
                {
                    ids.Add(Guid.Empty);
                }
                else if (field.Field != null)
                {
                    ids.AddRange(index.Resolve(field.Field, new[] { name }));
                }
                else
                {
                    var library = libraries.Where(l => string.Equals(l.Value, name, StringComparison.OrdinalIgnoreCase)).Select(l => (Guid?)l.Key).FirstOrDefault()
                        ?? throw new McpToolException($"Unknown library '{name}'. Installed libraries: {string.Join(", ", libraries.Values.OrderBy(v => v))}.");
                    ids.Add(library);
                }
            }

            return new IdItemFilterItemProperties(ids.Distinct().ToList());
        }

        public static string Snake(string name) => Regex.Replace(name, "(?<=[a-z0-9])([A-Z])", "_$1").ToLowerInvariant();

        public static JToken SortJson(FilterPreset preset)
        {
            if (preset.SortingOrder == null)
            {
                return null;
            }

            var sort = new JObject { ["by"] = Snake(preset.SortingOrder.Value.ToString()) };
            if (preset.SortingOrderDirection != null)
            {
                sort["direction"] = Snake(preset.SortingOrderDirection.Value.ToString());
            }

            return sort;
        }

        public static T ParseEnum<T>(string value, string argument) where T : struct
        {
            var match = System.Enum.GetValues(typeof(T)).Cast<T>().Where(v => Snake(v.ToString()) == value?.ToLowerInvariant()).ToList();
            if (match.Count == 0)
            {
                throw new McpToolException($"'{argument}' takes {string.Join(", ", System.Enum.GetValues(typeof(T)).Cast<T>().Select(v => Snake(v.ToString())))}; not '{value}'.");
            }

            return match[0];
        }

        private static readonly JsonSerializer rawSerializer = JsonSerializer.Create(new JsonSerializerSettings
        {
            NullValueHandling = NullValueHandling.Ignore,
            Converters = { new StringEnumConverter() }
        });

        /// <summary>The whole preset as Playnite stores it, for the journal.</summary>
        public static JObject Raw(FilterPreset preset) => JObject.FromObject(preset, rawSerializer);

        public static FilterPreset Copy(FilterPreset preset) => Raw(preset).ToObject<FilterPreset>(rawSerializer);

        /// <summary>Finds a preset by id or (case-insensitive) name.</summary>
        public static FilterPreset Find(IGameDatabaseAPI db, string idOrName, string argument)
        {
            var presets = LibraryIndex.Snapshot(db.FilterPresets);
            if (Guid.TryParse(idOrName, out var id))
            {
                return presets.FirstOrDefault(p => p.Id == id) ?? throw new McpToolException($"No filter preset has the id {id}.");
            }

            var named = presets.Where(p => string.Equals(p.Name, idOrName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (named.Count == 1)
            {
                return named[0];
            }

            if (named.Count > 1)
            {
                throw new McpToolException($"Several filter presets are named '{idOrName}'; give its id (from list_filter_presets) as '{argument}'.");
            }

            var names = presets.Select(p => $"'{p.Name}'").OrderBy(n => n).ToList();
            throw new McpToolException($"No filter preset is named '{idOrName}'. Presets: {(names.Count > 0 ? string.Join(", ", names) : "none")}.");
        }

        public static T OnUiThread<T>(IPlayniteAPI api, Func<T> action)
        {
            var result = default(T);
            Exception error = null;
            api.MainView.UIDispatcher.Invoke(() =>
            {
                try
                {
                    result = action();
                }
                catch (Exception e)
                {
                    error = e;
                }
            });

            if (error != null)
            {
                ExceptionDispatchInfo.Capture(error).Throw();
            }

            return result;
        }
    }

    public class ListFilterPresetsTool : IMcpTool
    {
        private readonly IPlayniteAPI api;

        public ListFilterPresetsTool(IPlayniteAPI api)
        {
            this.api = api;
        }

        public string Name => "list_filter_presets";

        public string Description =>
            "List Playnite's saved filter presets in the order Playnite shows them: name, id, how many games each shows, its filter " +
            "in readable form, sorting and grouping, and which one is active. To see a preset's games use search_games with 'preset'. " +
            "save_filter_preset takes the same form.";

        public JObject InputSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["preset"] = new JObject { ["type"] = "string", ["description"] = "Only this preset (name or id)." },
                ["count_games"] = new JObject { ["type"] = "boolean", ["description"] = "Count matching games (default true)." }
            }
        };

        public object Execute(JObject arguments)
        {
            var only = Args.String(arguments, "preset");
            var count = Args.Bool(arguments, "count_games") ?? true;
            var db = api.Database;

            // The order and the active preset belong to Playnite's main view, which lives on the UI thread.
            var view = PresetFormat.OnUiThread(api, () => Tuple.Create(api.MainView.GetSortedFilterPresets(), api.MainView.GetActiveFilterPreset()));
            var presets = view.Item1 ?? LibraryIndex.Snapshot(db.FilterPresets).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            if (only != null)
            {
                var wanted = PresetFormat.Find(db, only, "preset");
                presets = presets.Where(p => p.Id == wanted.Id).DefaultIfEmpty(wanted).ToList();
            }

            var index = new LibraryIndex(db);
            var libraries = PresetFormat.Libraries(api);
            var rows = new JArray();
            foreach (var preset in presets)
            {
                var row = PresetFormat.Describe(preset, index, libraries);
                if (preset.Id == view.Item2)
                {
                    row.AddFirst(new JProperty("active", true));
                }

                if (count)
                {
                    try
                    {
                        var matcher = PresetFormat.Matcher(index, preset.Settings);
                        row["games"] = index.Games.Count(matcher);
                    }
                    catch (Exception e)
                    {
                        row["games_error"] = e.Message;
                    }
                }

                rows.Add(row);
            }

            return new JObject { ["total"] = rows.Count, ["presets"] = rows };
        }
    }

    /// <summary>Creates a filter preset or changes one; the previous version is kept in the change journal.</summary>
    public class SaveFilterPresetTool : IMcpWriteTool
    {
        private static readonly ILogger logger = LogManager.GetLogger();

        private readonly IPlayniteAPI api;
        private readonly WriteGate gate;

        public SaveFilterPresetTool(IPlayniteAPI api, WriteGate gate = null)
        {
            this.api = api;
            this.gate = gate ?? WriteGate.Unrestricted();
        }

        public string Name => "save_filter_preset";

        public string Description =>
            "Create a Playnite filter preset, or change one by giving 'preset'. In 'filter', each key given replaces that condition, " +
            "null or [] removes it, and keys left out stay as they are (with replace_filter, everything else is removed). " +
            PresetFormat.Describe() + " The result shows the saved preset and how many games it shows. The previous version is " +
            "recorded in the change journal in this tool's argument form.";

        public JObject InputSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["preset"] = new JObject { ["type"] = "string", ["description"] = "Preset to change (name or id). Leave out to create one." },
                ["id"] = new JObject { ["type"] = "string", ["description"] = "When creating: the id to give it, to re-create a deleted preset (from the journal)." },
                ["name"] = new JObject { ["type"] = "string", ["description"] = "Name; required when creating, renames otherwise." },
                ["filter"] = new JObject { ["type"] = "object", ["description"] = "Conditions in the form list_filter_presets shows." },
                ["replace_filter"] = new JObject { ["type"] = "boolean", ["description"] = "true: remove every condition not in 'filter'." },
                ["sort"] = new JObject
                {
                    ["type"] = new JArray("object", "null"),
                    ["description"] = "{\"by\": e.g. name, last_activity, release_date, playtime, added, user_score; \"direction\": ascending|descending}, " +
                        "or null to keep the view's sorting."
                },
                ["group"] = new JObject
                {
                    ["type"] = new JArray("string", "null"),
                    ["description"] = "Group by, e.g. none, platform, library, genre, completion_status, release_year; null keeps the view's grouping."
                },
                ["fullscreen_quick_selection"] = new JObject { ["type"] = "boolean", ["description"] = "Show it in fullscreen mode's top panel." }
            }
        };

        public object Execute(JObject arguments)
        {
            var target = Args.String(arguments, "preset");
            var name = Args.String(arguments, "name");
            if (name == null && arguments["name"] != null && arguments["name"].Type != JTokenType.Null)
            {
                throw new McpToolException("'name' must have 1 to 100 characters.");
            }

            if (name != null)
            {
                name = name.Trim();
                if (name.Length == 0 || name.Length > 100)
                {
                    throw new McpToolException("'name' must have 1 to 100 characters.");
                }
            }

            Guid? newId = null;
            var idText = Args.String(arguments, "id");
            if (idText != null)
            {
                if (target != null)
                {
                    throw new McpToolException("'id' is only for creating a preset; to change one, give it as 'preset'.");
                }

                newId = Guid.TryParse(idText, out var parsed) && parsed != Guid.Empty ? parsed : throw new McpToolException("'id' must be a preset id (a GUID).");
            }

            if (target == null && name == null)
            {
                throw new McpToolException("'name' is required to create a preset; give 'preset' to change an existing one.");
            }

            var filterToken = arguments["filter"];
            if (filterToken != null && filterToken.Type != JTokenType.Null && !(filterToken is JObject))
            {
                throw new McpToolException("'filter' must be an object.");
            }

            var filter = filterToken as JObject;
            var replace = Args.Bool(arguments, "replace_filter") ?? false;
            if (replace && filter == null)
            {
                throw new McpToolException("'replace_filter' needs 'filter'.");
            }

            var quick = Args.Bool(arguments, "fullscreen_quick_selection");
            var hasSort = arguments.Property("sort") != null;
            var hasGroup = arguments.Property("group") != null;
            if (target != null && name == null && filter == null && quick == null && !hasSort && !hasGroup)
            {
                throw new McpToolException("Nothing to change: give name, filter, sort, group or fullscreen_quick_selection.");
            }

            SortOrder? sortBy = null;
            SortOrderDirection? direction = null;
            if (hasSort && arguments["sort"].Type != JTokenType.Null)
            {
                if (!(arguments["sort"] is JObject sort) || sort.Properties().Any(p => p.Name != "by" && p.Name != "direction"))
                {
                    throw new McpToolException("'sort' must be {\"by\": ..., \"direction\": ...} or null.");
                }

                sortBy = PresetFormat.ParseEnum<SortOrder>(Args.String(sort, "by") ?? throw new McpToolException("'sort' needs 'by'."), "sort.by");
                direction = PresetFormat.ParseEnum<SortOrderDirection>(Args.String(sort, "direction") ?? "ascending", "sort.direction");
            }

            GroupableField? group = null;
            if (hasGroup && arguments["group"].Type != JTokenType.Null)
            {
                group = PresetFormat.ParseEnum<GroupableField>(Args.String(arguments, "group"), "group");
            }

            return PresetFormat.OnUiThread(api, () =>
            {
                if (!gate.IsOpen)
                {
                    throw new McpToolException(WriteTool.GateClosedMessage);
                }

                if (gate.Budget.Remaining < 1)
                {
                    throw new McpToolException(
                        $"No more changes are allowed in the next hour (limit {gate.Budget.MaxChangesPerHour} per hour, set in the Playnite MCP Server settings).");
                }

                var db = api.Database;
                var existing = target == null ? null : PresetFormat.Find(db, target, "preset");
                if (newId != null && db.FilterPresets.Get(newId.Value) != null)
                {
                    throw new McpToolException($"A filter preset with the id {newId} exists; change it with 'preset'.");
                }

                if (name != null && LibraryIndex.Snapshot(db.FilterPresets).Any(p =>
                    p.Id != existing?.Id && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new McpToolException($"Another filter preset is already named '{name}'. Change that one with 'preset', or pick another name.");
                }

                var index = new LibraryIndex(db);
                var libraries = PresetFormat.Libraries(api);

                // Everything is changed on a copy: Playnite copies it onto its own preset only once the save worked.
                var preset = existing == null ? new FilterPreset { Settings = new FilterPresetSettings() } : PresetFormat.Copy(existing);
                if (newId != null)
                {
                    preset.Id = newId.Value;
                }

                if (replace || preset.Settings == null)
                {
                    preset.Settings = new FilterPresetSettings();
                }

                if (filter != null)
                {
                    PresetFormat.Apply(filter, preset.Settings, index, libraries);
                }

                if (name != null)
                {
                    preset.Name = name;
                }

                if (hasSort)
                {
                    preset.SortingOrder = sortBy;
                    preset.SortingOrderDirection = direction;
                }

                if (hasGroup)
                {
                    preset.GroupingOrder = group;
                }

                if (quick != null)
                {
                    preset.ShowInFullscreeQuickSelection = quick.Value;
                }

                var before = existing == null ? null : PresetFormat.Describe(existing, index, libraries);
                var after = PresetFormat.Raw(preset);
                Exception afterSave = null;
                try
                {
                    if (existing == null)
                    {
                        db.FilterPresets.Add(preset);
                    }
                    else
                    {
                        db.FilterPresets.Update(preset);
                    }
                }
                catch (Exception e)
                {
                    // Playnite saves first and then notifies other add-ons; if one of them throws, the change is saved anyway.
                    var stored = db.FilterPresets.Get(preset.Id);
                    if (stored == null || !JToken.DeepEquals(PresetFormat.Raw(stored), after))
                    {
                        throw;
                    }

                    afterSave = e;
                    logger.Error(e, $"MCP {Name}: error after filter preset {preset.Id} was saved.");
                }

                gate.Budget.Record(1);
                var saved = db.FilterPresets.Get(preset.Id) ?? preset;
                var entry = new JObject
                {
                    ["time"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                    ["tool"] = Name,
                    ["preset_id"] = saved.Id.ToString(),
                    ["name"] = saved.Name,
                    ["after"] = PresetFormat.Describe(saved, index, libraries),
                    ["raw_after"] = after
                };
                if (before != null)
                {
                    entry["before"] = before;
                    entry["raw_before"] = PresetFormat.Raw(existing);
                }
                else
                {
                    entry["created"] = true;
                }

                gate.Journal(new[] { entry });
                logger.Info($"MCP {Name}: {(existing == null ? "created" : "changed")} filter preset {saved.Id}.");

                var result = new JObject
                {
                    [existing == null ? "created" : "updated"] = PresetFormat.Describe(saved, index, libraries)
                };
                try
                {
                    result["games"] = index.Games.Count(PresetFormat.Matcher(index, saved.Settings));
                }
                catch (Exception e)
                {
                    result["games_error"] = e.Message;
                }

                var notes = new List<string>();
                if (existing != null && api.MainView.GetActiveFilterPreset() == saved.Id)
                {
                    notes.Add("This preset is active: Playnite's library view shows the change after another preset is selected and then this one again.");
                }

                if (existing != null && (name != null || quick != null))
                {
                    notes.Add("Playnite's preset menus may show the new name or quick-selection setting only after Playnite restarts.");
                }

                if (notes.Count > 0)
                {
                    result["note"] = string.Join(" ", notes);
                }

                if (afterSave != null)
                {
                    result["warning"] = "The preset was saved, but Playnite reported an error afterwards (see its extensions.log): " +
                        afterSave.Message + " Do not repeat this call.";
                }

                return result;
            });
        }
    }

    /// <summary>Deletes filter presets. Their games are not affected; the journal keeps each preset for re-creating it.</summary>
    public class DeleteFilterPresetsTool : IMcpWriteTool
    {
        public const int MaxPresets = 10;

        private static readonly ILogger logger = LogManager.GetLogger();

        private readonly IPlayniteAPI api;
        private readonly WriteGate gate;

        public DeleteFilterPresetsTool(IPlayniteAPI api, WriteGate gate = null)
        {
            this.api = api;
            this.gate = gate ?? WriteGate.Unrestricted();
        }

        public string Name => "delete_filter_presets";

        public string Description =>
            $"Delete up to {MaxPresets} Playnite filter presets (by name or id). Games are not changed. Each deleted preset is " +
            "returned and journaled in save_filter_preset's argument form, id included, so it can be re-created as it was.";

        public JObject InputSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["presets"] = new JObject
                {
                    ["type"] = "array",
                    ["items"] = new JObject { ["type"] = "string" },
                    ["description"] = "Names or ids of the presets to delete."
                }
            },
            ["required"] = new JArray("presets")
        };

        public object Execute(JObject arguments)
        {
            var requested = Args.StringList(arguments, "presets");
            if (requested == null || requested.Count == 0)
            {
                throw new McpToolException("'presets' is required.");
            }

            if (requested.Count > MaxPresets)
            {
                throw new McpToolException($"At most {MaxPresets} presets per call.");
            }

            return PresetFormat.OnUiThread(api, () =>
            {
                if (!gate.IsOpen)
                {
                    throw new McpToolException(WriteTool.GateClosedMessage);
                }

                // Every name must resolve before anything is deleted.
                var db = api.Database;
                var presets = requested.Select(r => PresetFormat.Find(db, r, "presets")).GroupBy(p => p.Id).Select(g => g.First()).ToList();
                if (presets.Count > gate.Budget.Remaining)
                {
                    throw new McpToolException(
                        $"This call would make {presets.Count} changes, but only {gate.Budget.Remaining} more changes are allowed in the next hour " +
                        $"(limit {gate.Budget.MaxChangesPerHour} per hour, set in the Playnite MCP Server settings). Nothing was deleted.");
                }

                var index = new LibraryIndex(db);
                var libraries = PresetFormat.Libraries(api);
                var active = api.MainView.GetActiveFilterPreset();
                var callId = Guid.NewGuid().ToString("N").Substring(0, 12);
                var deleted = new JArray();
                var failed = new JArray();
                var journal = new List<JObject>();
                foreach (var preset in presets)
                {
                    var raw = PresetFormat.Raw(preset);
                    var row = PresetFormat.Describe(preset, index, libraries);
                    try
                    {
                        db.FilterPresets.Remove(preset.Id);
                    }
                    catch (Exception e)
                    {
                        logger.Error(e, $"MCP {Name}: error deleting filter preset {preset.Id}.");
                        if (db.FilterPresets.Get(preset.Id) != null)
                        {
                            failed.Add(new JObject { ["id"] = preset.Id.ToString(), ["name"] = preset.Name, ["error"] = e.Message });
                            continue;
                        }

                        // Deleted, but another add-on failed when told about it.
                        row["warning"] = "Deleted, but Playnite reported an error afterwards: " + e.Message;
                    }

                    if (preset.Id == active)
                    {
                        row["was_active"] = true;
                        try
                        {
                            // What Playnite's own delete does: no preset selected any more.
                            api.MainView.ApplyFilterPreset((FilterPreset)null);
                        }
                        catch (Exception e)
                        {
                            logger.Warn(e, "MCP could not clear the active filter preset.");
                        }
                    }

                    deleted.Add(row);
                    journal.Add(new JObject
                    {
                        ["time"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                        ["tool"] = Name,
                        ["call"] = callId,
                        ["preset_id"] = preset.Id.ToString(),
                        ["name"] = preset.Name,
                        ["deleted"] = true,
                        ["before"] = PresetFormat.Describe(preset, index, libraries),
                        ["raw_before"] = raw
                    });
                }

                gate.Budget.Record(deleted.Count);
                gate.Journal(journal);
                logger.Info($"MCP {Name}: {deleted.Count} deleted, {failed.Count} failed.");

                var result = new JObject { ["deleted"] = deleted };
                if (failed.Count > 0)
                {
                    result["failed"] = failed;
                }

                return result;
            });
        }
    }
}
