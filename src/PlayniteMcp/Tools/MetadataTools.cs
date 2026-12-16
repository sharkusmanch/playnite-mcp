using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Playnite;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tools
{
    /// <summary>
    /// Sets metadata fields of games. Only the fields given change; the journal records their previous values in the same
    /// shape as this tool's arguments, so a change is undone by calling the tool again with them.
    /// </summary>
    public class UpdateGameMetadataTool : WriteTool
    {
        public const int MaxValues = 100;
        public const int MaxValueLength = 100;
        public const int MaxNameLength = 300;
        public const int MaxDescriptionLength = 200000;
        public const int MaxLinks = 20;

        private class ListField
        {
            public string Key;
            public string Collection;
            public Func<Game, List<Guid>> Get;
            public Action<Game, List<Guid>> Set;
            public Func<IGameDatabaseAPI, Guid, string> NameOf;
            public Func<IGameDatabaseAPI, IEnumerable<string>, int> CountMissing;
            public Func<string, Guid> GetOrCreate;
        }

        private static readonly string[] singleGameFields = { "name", "sort_name", "description", "links" };
        private static readonly Regex releaseDate = new Regex(@"^(\d{4})(?:-(\d{2})(?:-(\d{2}))?)?$");

        private readonly List<ListField> listFields;

        // Per-call state; calls never overlap because they all run on Playnite's UI thread.
        private List<string> requested = new List<string>();

        public UpdateGameMetadataTool(IPlayniteAPI api, WriteGate gate = null) : base(api, gate)
        {
            listFields = new List<ListField>
            {
                Field("developers", "company", db => db.Companies, g => g.DeveloperIds, (g, v) => g.DeveloperIds = v),
                Field("publishers", "company", db => db.Companies, g => g.PublisherIds, (g, v) => g.PublisherIds = v),
                Field("genres", "genre", db => db.Genres, g => g.GenreIds, (g, v) => g.GenreIds = v),
                Field("categories", "category", db => db.Categories, g => g.CategoryIds, (g, v) => g.CategoryIds = v),
                Field("features", "feature", db => db.Features, g => g.FeatureIds, (g, v) => g.FeatureIds = v),
                Field("series", "series", db => db.Series, g => g.SeriesIds, (g, v) => g.SeriesIds = v),
                Field("platforms", "platform", db => db.Platforms, g => g.PlatformIds, (g, v) => g.PlatformIds = v),
                Field("age_ratings", "age_rating", db => db.AgeRatings, g => g.AgeRatingIds, (g, v) => g.AgeRatingIds = v),
                Field("regions", "region", db => db.Regions, g => g.RegionIds, (g, v) => g.RegionIds = v)
            };
        }

        private ListField Field<T>(string key, string kind, Func<IGameDatabaseAPI, IItemCollection<T>> items,
            Func<Game, List<Guid>> get, Action<Game, List<Guid>> set) where T : DatabaseObject
        {
            return new ListField
            {
                Key = key,
                Collection = kind,
                Get = get,
                Set = set,
                NameOf = (db, id) => items(db).Get(id)?.Name,
                CountMissing = (db, names) => CountMissing(items(db), names),
                GetOrCreate = name => GetOrCreate(items(Api.Database), kind, name)
            };
        }

        public override string Name => "update_game_metadata";

        public override string Description =>
            "Change metadata of games: give only the fields to change. List fields (developers, genres, ...) take up to " +
            $"{MaxValues} names of at most {MaxValueLength} characters and replace the game's whole list; [] clears it, and " +
            "names that don't exist yet are created. name, sort_name, description and " +
            "links can only be set for one game per call, unless given per game in 'updates'. The previous values are recorded in the change journal in the " +
            "same shape as these arguments. Also play history (playtime_seconds, play_count, last_played, added), e.g. to carry " +
            "playtime over to another copy of a game, and the game's settings (enable_system_hdr, include_library_plugin_action, " +
            "override_install_state, installed). Use set_game_image for covers, backgrounds and icons, and add_tags/remove_tags for tags.";

        protected override IEnumerable<string> RequiredProperties => Enumerable.Empty<string>();

        protected override JObject Properties
        {
            get
            {
                var properties = new JObject
                {
                    ["name"] = Prop("string", $"Game name, at most {MaxNameLength} characters."),
                    ["sort_name"] = NullableProp("string", "Name used for sorting, or null to sort by name."),
                    ["description"] = NullableProp("string",
                        $"Description, at most {MaxDescriptionLength} characters, or null to clear. Playnite shows it as HTML: use <p> or <br> for line breaks."),
                    ["release_date"] = NullableProp("string", "Release date as YYYY, YYYY-MM or YYYY-MM-DD, or null to clear."),
                    ["community_score"] = NullableProp("integer", "Community score 0-100, or null to clear."),
                    ["critic_score"] = NullableProp("integer", "Critic score 0-100, or null to clear."),
                    ["links"] = new JObject
                    {
                        ["type"] = "array",
                        ["description"] = $"Replaces the game's links (up to {MaxLinks}); [] removes them.",
                        ["items"] = new JObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JObject { ["name"] = Prop("string", "Link name."), ["url"] = Prop("string", "http(s) URL.") },
                            ["required"] = new JArray("name", "url")
                        }
                    }
                };

                properties["playtime_seconds"] = Prop("integer",
                    "Total playtime in seconds (get_game shows it exactly). A library update replaces it when Playnite's playtime import is " +
                    "set to always and the store reports playtime for the game.");
                properties["play_count"] = Prop("integer", "How many times the game was played.");
                properties["last_played"] = NullableProp("string", "Last played, local time, as YYYY-MM-DD or YYYY-MM-DDTHH:MM[:SS], or null to clear.");
                properties["added"] = NullableProp("string", "When the game was added to the library, local time, same format, or null to clear.");
                properties["enable_system_hdr"] = Prop("boolean", "Turn on Windows HDR while the game runs (Playnite's per-game HDR option).");
                properties["include_library_plugin_action"] = Prop("boolean",
                    "Offer the library add-on's own play action (e.g. launching through Steam) besides the game's own actions.");
                properties["override_install_state"] = Prop("boolean",
                    "Keep library updates from changing the installed state and install folder; then set 'installed' yourself.");
                properties["installed"] = Prop("boolean",
                    "Whether Playnite shows the game as installed. A library update resets it for library games unless override_install_state is on.");

                properties["updates"] = new JObject
                {
                    ["type"] = "array",
                    ["items"] = new JObject { ["type"] = "object" },
                    ["description"] = $"Instead of ids and fields: different values per game, up to {MaxIds} entries like " +
                        "{\"id\": \"...\", \"release_date\": \"1998\", \"sort_name\": \"...\"}, with the same fields as above. " +
                        "Any field can be set this way, also name, description and links."
                };
                foreach (var list in listFields)
                {
                    properties[list.Key] = StringArrayProp("Names; replaces the list.");
                }

                return properties;
            }
        }

        private static JObject NullableProp(string type, string description) =>
            new JObject { ["type"] = new JArray(type, "null"), ["description"] = description };

        /// <summary>The metadata fields this tool changes, in schema order.</summary>
        private IEnumerable<string> FieldNames => Properties.Properties().Select(p => p.Name).Where(n => n != "updates");

        protected override List<string> TargetIds(JObject args)
        {
            var updates = args["updates"];
            if (updates == null || updates.Type == JTokenType.Null)
            {
                return base.TargetIds(args);
            }

            if ((args["ids"] != null && args["ids"].Type != JTokenType.Null) || (args["filter"] != null && args["filter"].Type != JTokenType.Null))
            {
                throw new McpToolException("Give 'updates' on its own: each entry names its game with 'id'.");
            }

            if (updates is JArray tooMany && tooMany.Count > MaxIds)
            {
                throw new McpToolException($"At most {MaxIds} entries in 'updates'.");
            }

            if (!(updates is JArray entries) || entries.Count == 0 ||
                entries.Any(e => !(e is JObject o) || o["id"]?.Type != JTokenType.String))
            {
                throw new McpToolException("'updates' must be a non-empty array of objects, each with the game's 'id' and the fields to change.");
            }

            return entries.Select(e => (string)e["id"]).ToList();
        }

        protected override JToken ValueOf(Game game)
        {
            var keys = perGame != null && perGame.TryGetValue(game.Id, out var entry) ? entry.Item1 : requested;
            var value = new JObject();
            foreach (var key in keys)
            {
                switch (key)
                {
                    case "name": value[key] = game.Name; break;
                    case "sort_name": value[key] = game.SortingName; break;
                    case "description": value[key] = game.Description; break;
                    case "release_date": value[key] = LibraryIndex.FormatReleaseDate(game.ReleaseDate); break;
                    case "community_score": value[key] = game.CommunityScore; break;
                    case "critic_score": value[key] = game.CriticScore; break;
                    case "links":
                        value[key] = new JArray((game.Links ?? new ObservableCollection<Link>()).Select(l => new JObject { ["name"] = l.Name, ["url"] = l.Url }));
                        break;
                    case "playtime_seconds": value[key] = game.Playtime; break;
                    case "play_count": value[key] = game.PlayCount; break;
                    case "last_played": value[key] = FormatDateTime(game.LastActivity); break;
                    case "added": value[key] = FormatDateTime(game.Added); break;
                    case "enable_system_hdr": value[key] = game.EnableSystemHdr; break;
                    case "include_library_plugin_action": value[key] = game.IncludeLibraryPluginAction; break;
                    case "override_install_state": value[key] = game.OverrideInstallState; break;
                    case "installed": value[key] = game.IsInstalled; break;
                    default:
                        var field = listFields.First(f => f.Key == key);
                        value[key] = new JArray((field.Get(game) ?? new List<Guid>()).Select(id => field.NameOf(Api.Database, id)).Where(n => n != null));
                        break;
                }
            }

            return value;
        }

        // Per-call state for 'updates': each game's fields and change.
        private Dictionary<Guid, Tuple<List<string>, Func<Game, bool>>> perGame;

        protected override Func<Game, bool> Prepare(JObject args, LibraryIndex index)
        {
            perGame = null;
            if (args["updates"] is JArray entries)
            {
                return PreparePerGame(args, entries);
            }

            requested = FieldNames.Where(k => args.Property(k) != null).ToList();
            if (requested.Count == 0)
            {
                throw new McpToolException("Give at least one field to change: " + string.Join(", ", FieldNames) + ", or 'updates' for different values per game.");
            }

            var single = requested.Intersect(singleGameFields).ToList();
            if (single.Count > 0 && (TargetsFilter || (Args.StringList(args, "ids")?.Count ?? 0) > 1))
            {
                throw new McpToolException($"{string.Join(", ", single.Select(s => $"'{s}'"))} can only be set for one game per call; use 'updates' to set them for several games.");
            }

            var change = Combine(requested.Select(key => Change(key, args)).ToList());
            PlannedExtraChanges = PlannedCreations(new[] { args });
            return change;
        }

        private Func<Game, bool> PreparePerGame(JObject args, JArray entries)
        {
            var stray = FieldNames.Where(k => args.Property(k) != null).ToList();
            if (stray.Count > 0)
            {
                throw new McpToolException($"With 'updates', put {string.Join(", ", stray.Select(s => $"'{s}'"))} inside each entry.");
            }

            if (entries.Count > MaxIds)
            {
                throw new McpToolException($"At most {MaxIds} entries in 'updates'.");
            }

            var fields = new HashSet<string>(FieldNames);
            perGame = new Dictionary<Guid, Tuple<List<string>, Func<Game, bool>>>();
            foreach (JObject entry in entries)
            {
                var id = (string)entry["id"];
                var unknown = entry.Properties().Select(p => p.Name).Where(n => n != "id" && !fields.Contains(n)).ToList();
                if (unknown.Count > 0)
                {
                    throw new McpToolException($"Unknown field(s) in the update for {id}: {string.Join(", ", unknown)}.");
                }

                var keys = FieldNames.Where(k => entry.Property(k) != null).ToList();
                if (keys.Count == 0)
                {
                    throw new McpToolException($"The update for {id} has no fields to change.");
                }

                Func<Game, bool> change;
                try
                {
                    change = Combine(keys.Select(key => Change(key, entry)).ToList());
                }
                catch (McpToolException e)
                {
                    throw new McpToolException($"In the update for {id}: {e.Message}");
                }

                // Unknown ids are reported as not found by the base class; duplicates would make the result ambiguous.
                if (Guid.TryParse(id, out var guid) && !perGame.ContainsKey(guid))
                {
                    perGame[guid] = Tuple.Create(keys, change);
                }
                else if (Guid.TryParse(id, out _))
                {
                    throw new McpToolException($"The game {id} appears more than once in 'updates'.");
                }
            }

            PlannedExtraChanges = PlannedCreations(entries.Cast<JObject>());
            var games = perGame;
            return game => games.TryGetValue(game.Id, out var entry) && entry.Item2(game);
        }

        private static Func<Game, bool> Combine(List<Func<Game, bool>> changes)
        {
            return game =>
            {
                var changed = false;
                foreach (var change in changes)
                {
                    changed |= change(game);
                }

                return changed;
            };
        }

        /// <summary>Values that don't exist yet, per collection: developers and publishers share the companies.</summary>
        private int PlannedCreations(IEnumerable<JObject> sources)
        {
            var list = sources.ToList();
            return listFields
                .GroupBy(f => f.Collection)
                .Sum(g => g.First().CountMissing(Api.Database,
                    g.SelectMany(f => list.Where(s => s.Property(f.Key) != null).SelectMany(s => Args.StringList(s, f.Key) ?? new List<string>()))));
        }
        private Func<Game, bool> Change(string key, JObject args)
        {
            switch (key)
            {
                case "name":
                    var name = Text(args, key, MaxNameLength, nullable: false);
                    return Set(g => g.Name, (g, v) => g.Name = v, name);
                case "sort_name":
                    var sortName = Text(args, key, MaxNameLength, nullable: true);
                    return Set(g => g.SortingName, (g, v) => g.SortingName = v, sortName);
                case "description":
                    var description = Text(args, key, MaxDescriptionLength, nullable: true, trim: false);
                    return Set(g => g.Description, (g, v) => g.Description = v, description);
                case "release_date":
                    var date = ParseReleaseDate(Text(args, key, 10, nullable: true));
                    return game =>
                    {
                        if (Nullable.Equals(game.ReleaseDate, date))
                        {
                            return false;
                        }

                        game.ReleaseDate = date;
                        return true;
                    };
                case "community_score":
                case "critic_score":
                    int? score = args[key].Type == JTokenType.Null ? (int?)null : Args.Int(args, key, 0, 0, 100);
                    return key == "community_score"
                        ? Set(g => g.CommunityScore, (g, v) => g.CommunityScore = v, score)
                        : Set(g => g.CriticScore, (g, v) => g.CriticScore = v, score);
                case "links":
                    var links = ParseLinks(args[key]);
                    return game =>
                    {
                        var current = (game.Links ?? new ObservableCollection<Link>()).Select(l => Tuple.Create(l.Name, l.Url)).ToList();
                        if (current.SequenceEqual(links.Select(l => Tuple.Create(l.Name, l.Url))))
                        {
                            return false;
                        }

                        // Playnite opens links when clicked, so new ones must be web or store links. Other links the game
                        // already has can stay.
                        var unsafeLink = links.FirstOrDefault(l => !IsWebLink(l.Url) && current.All(c => c.Item2 != l.Url));
                        if (unsafeLink != null)
                        {
                            throw new McpToolException($"New links must be web or store links (http, https, steam, ...): '{unsafeLink.Url}'.");
                        }

                        game.Links = new ObservableCollection<Link>(links.Select(l => new Link(l.Name, l.Url)));
                        return true;
                    };
                case "playtime_seconds":
                    var playtime = WholeNumber(args, key, long.MaxValue);
                    return Set(g => g.Playtime, (g, v) => g.Playtime = v, (ulong)playtime);
                case "play_count":
                    var count = WholeNumber(args, key, long.MaxValue);
                    return Set(g => g.PlayCount, (g, v) => g.PlayCount = v, (ulong)count);
                case "last_played":
                    var lastPlayed = ParseDateTime(args, key);
                    return Set(g => g.LastActivity, (g, v) => g.LastActivity = v, lastPlayed);
                case "added":
                    var added = ParseDateTime(args, key);
                    return Set(g => g.Added, (g, v) => g.Added = v, added);
                case "enable_system_hdr":
                    var hdr = Flag(args, key);
                    return Set(g => g.EnableSystemHdr, (g, v) => g.EnableSystemHdr = v, hdr);
                case "include_library_plugin_action":
                    var include = Flag(args, key);
                    return Set(g => g.IncludeLibraryPluginAction, (g, v) => g.IncludeLibraryPluginAction = v, include);
                case "override_install_state":
                    var overrideState = Flag(args, key);
                    return Set(g => g.OverrideInstallState, (g, v) => g.OverrideInstallState = v, overrideState);
                case "installed":
                    var installed = Flag(args, key);
                    return Set(g => g.IsInstalled, (g, v) => g.IsInstalled = v, installed);
                default:
                    return ListChange(listFields.First(f => f.Key == key), args);
            }
        }

        private static long WholeNumber(JObject args, string key, long max)
        {
            var token = args[key];
            if (token.Type != JTokenType.Integer || (long)token < 0 || (long)token > max)
            {
                throw new McpToolException($"'{key}' must be a whole number of at least 0.");
            }

            return (long)token;
        }

        private static bool Flag(JObject args, string key)
        {
            if (args[key].Type != JTokenType.Boolean)
            {
                throw new McpToolException($"'{key}' must be true or false.");
            }

            return (bool)args[key];
        }

        private static readonly string[] dateTimeFormats = { "yyyy-MM-dd", "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ss.FFFFFFF" };

        /// <summary>A local date and time as Playnite stores LastActivity and Added; null clears.</summary>
        private static DateTime? ParseDateTime(JObject args, string key)
        {
            var token = args[key];
            if (token.Type == JTokenType.Null)
            {
                return null;
            }

            // Newtonsoft turns ISO-looking strings into dates when parsing; take them back as written.
            var text = token.Type == JTokenType.Date ? ((DateTime)token).ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture).TrimEnd('.')
                : token.Type == JTokenType.String ? ((string)token).Trim() : null;
            if (text == null || !DateTime.TryParseExact(text, dateTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var value)
                || value.Year < 1970 || value > DateTime.Now.AddDays(1))
            {
                throw new McpToolException($"'{key}' must be a past date as YYYY-MM-DD or YYYY-MM-DDTHH:MM[:SS], or null.");
            }

            return DateTime.SpecifyKind(value, DateTimeKind.Local);
        }

        public static string FormatDateTime(DateTime? value) =>
            value?.ToString(value.Value.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : value.Value.Ticks % TimeSpan.TicksPerSecond == 0 ? "yyyy-MM-ddTHH:mm:ss" : "yyyy-MM-ddTHH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);

        private static Func<Game, bool> Set<T>(Func<Game, T> get, Action<Game, T> set, T value)
        {
            return game =>
            {
                if (EqualityComparer<T>.Default.Equals(get(game), value))
                {
                    return false;
                }

                set(game, value);
                return true;
            };
        }

        private static string Text(JObject args, string key, int maxLength, bool nullable, bool trim = true)
        {
            var token = args[key];
            if (token.Type == JTokenType.Null && nullable)
            {
                return null;
            }

            if (token.Type != JTokenType.String)
            {
                throw new McpToolException(nullable ? $"'{key}' must be a string or null." : $"'{key}' must be a string.");
            }

            var value = trim ? ((string)token).Trim() : (string)token;
            if (value.Length > maxLength)
            {
                throw new McpToolException($"'{key}' can be at most {maxLength} characters.");
            }

            if (value.Trim().Length == 0)
            {
                if (!nullable)
                {
                    throw new McpToolException($"'{key}' cannot be empty.");
                }

                return null;
            }

            return value;
        }

        public static ReleaseDate? ParseReleaseDate(string text)
        {
            if (text == null)
            {
                return null;
            }

            var match = releaseDate.Match(text);
            if (match.Success)
            {
                var year = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                if (year > 0 && !match.Groups[2].Success)
                {
                    return new ReleaseDate(year);
                }

                var month = year > 0 ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
                if (month >= 1 && month <= 12)
                {
                    if (!match.Groups[3].Success)
                    {
                        return new ReleaseDate(year, month);
                    }

                    var day = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
                    if (day >= 1 && day <= DateTime.DaysInMonth(year, month))
                    {
                        return new ReleaseDate(year, month, day);
                    }
                }
            }

            throw new McpToolException("'release_date' must be a date as YYYY, YYYY-MM or YYYY-MM-DD.");
        }

        // Store and launcher links that library add-ons put on games. Other schemes (file:, ms-msdt:, search-ms:, ...)
        // can run programs when the link is clicked, so they are only kept when the game already has them.
        private static readonly HashSet<string> launcherSchemes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "http", "https", "steam", "com.epicgames.launcher", "goggalaxy", "uplay", "ubisoft", "origin", "origin2", "eaapp",
            "battlenet", "amazon-games", "itch", "ms-windows-store", "xbox", "msxbox", "heroic", "playnite"
        };

        private static bool IsWebLink(string url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) && launcherSchemes.Contains(uri.Scheme);

        private static List<Link> ParseLinks(JToken token)
        {
            if (token.Type != JTokenType.Array)
            {
                throw new McpToolException("'links' must be an array of {\"name\", \"url\"} objects.");
            }

            if (token.Count() > MaxLinks)
            {
                throw new McpToolException($"At most {MaxLinks} links.");
            }

            return token.Select(item =>
            {
                var url = item is JObject p && p["url"]?.Type == JTokenType.String ? ((string)p["url"]).Trim() : null;
                var name = item is JObject o && o["name"]?.Type == JTokenType.String ? (string)o["name"] : null;
                if (name == null || name.Length > MaxValueLength || url == null || url.Length > 2000 || !Uri.TryCreate(url, UriKind.Absolute, out _))
                {
                    throw new McpToolException($"Each link needs a name of at most {MaxValueLength} characters and an absolute url.");
                }

                return new Link(name, url);
            }).ToList();
        }

        private Func<Game, bool> ListChange(ListField field, JObject args)
        {
            // The key is present, so null means an empty list: clear the field.
            var names = Args.StringList(args, field.Key) ?? new List<string>();
            names = names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (names.Count > MaxValues)
            {
                throw new McpToolException($"At most {MaxValues} {field.Key.Replace('_', ' ')}.");
            }

            if (names.Any(n => n.Length > MaxValueLength))
            {
                throw new McpToolException($"Names in '{field.Key}' can be at most {MaxValueLength} characters.");
            }

            // Values are created on first use, so a call that changes no game creates nothing.
            List<Guid> ids = null;
            return game =>
            {
                if (ids == null)
                {
                    ids = names.Select(field.GetOrCreate).Distinct().ToList();
                }

                if ((field.Get(game) ?? new List<Guid>()).SequenceEqual(ids))
                {
                    return false;
                }

                field.Set(game, ids.Count == 0 ? null : ids.ToList());
                return true;
            };
        }
    }

    /// <summary>
    /// Sets or clears a game's cover, background or icon. The current file is copied to the backup folder first, because
    /// Playnite deletes a replaced image; the journal names the copy, which can be given back as the source to undo.
    /// </summary>
    public class SetGameImageTool : WriteTool
    {
        private static readonly ILogger logger = LogManager.GetLogger();
        private static readonly string[] kinds = { "cover", "background", "icon" };

        private readonly ImageDownloader downloader;

        // Per-call state; calls never overlap because they all run on Playnite's UI thread.
        private string kind;
        private readonly List<Tuple<Game, string, string, string>> applied = new List<Tuple<Game, string, string, string>>();

        public SetGameImageTool(IPlayniteAPI api, WriteGate gate = null, ImageDownloader downloader = null) : base(api, gate)
        {
            this.downloader = downloader ?? new ImageDownloader();
        }

        public override string Name => "set_game_image";

        public override string Description =>
            "Set or clear the cover, background or icon of one game, from an http(s) URL or a full local path on the Playnite PC " +
            $"(PNG, JPEG, GIF, BMP, WebP or ICO, up to {ImageFiles.MaxBytes / (1024 * 1024)} MB). The current image is backed up first; " +
            "the change journal names the copy, which can be given as 'source' to undo.";

        protected override int MaxIdsPerCall => 1;

        protected override JObject Properties => new JObject
        {
            ["image"] = new JObject { ["type"] = "string", ["enum"] = new JArray(kinds), ["description"] = "Which image to set." },
            ["source"] = new JObject
            {
                ["type"] = new JArray("string", "null"),
                ["description"] = "http(s) URL or full local path of the new image, or null to remove the image."
            }
        };

        private static string Kind(JObject args)
        {
            var value = Args.String(args, "image") ?? throw new McpToolException("'image' is required.");
            return kinds.FirstOrDefault(k => k.Equals(value, StringComparison.OrdinalIgnoreCase))
                ?? throw new McpToolException("'image' must be one of: cover, background, icon.");
        }

        protected override object Preload(JObject args)
        {
            Kind(args);
            if (args.Property("source") == null)
            {
                throw new McpToolException("'source' is required (use null to remove the image).");
            }

            if (args["source"].Type == JTokenType.Null)
            {
                return null;
            }

            var source = Args.String(args, "source") ?? throw new McpToolException("'source' cannot be empty; use null to remove the image.");
            return source.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || source.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? downloader.Download(source)
                : ImageFiles.Local(source);
        }

        protected override void ReleasePreload(object preloaded)
        {
            if (preloaded is ImageFile file && file.IsTemporary)
            {
                try
                {
                    System.IO.File.Delete(file.Path);
                }
                catch (Exception e) when (e is System.IO.IOException || e is UnauthorizedAccessException)
                {
                    logger.Warn(e, $"Could not delete the downloaded image {file.Path}.");
                }
            }
        }

        private string Get(Game game)
        {
            switch (kind)
            {
                case "cover": return game.CoverImage;
                case "background": return game.BackgroundImage;
                default: return game.Icon;
            }
        }

        private void Set(Game game, string value)
        {
            switch (kind)
            {
                case "cover": game.CoverImage = value; break;
                case "background": game.BackgroundImage = value; break;
                default: game.Icon = value; break;
            }
        }

        protected override JToken ValueOf(Game game)
        {
            var value = Get(game);
            return string.IsNullOrEmpty(value) ? JValue.CreateNull() : (JToken)value;
        }

        protected override Func<Game, bool> Prepare(JObject args, LibraryIndex index)
        {
            kind = Kind(args);
            applied.Clear();
            var image = Preloaded as ImageFile;
            return game =>
            {
                var current = Get(game);
                if (image == null && string.IsNullOrEmpty(current))
                {
                    return false;
                }

                var backup = Backups.CopyFile(Api.Database, BackupDirectory, game.Id, kind, current);
                var added = image == null ? null : Api.Database.AddFile(image.Path, game.Id);
                applied.Add(Tuple.Create(game, added, backup, current));
                Set(game, added);
                return true;
            };
        }

        protected override int Finished(int updatedCount, List<JObject> journal)
        {
            foreach (var change in applied)
            {
                var game = change.Item1;
                var added = change.Item2;
                if (Get(game) != added)
                {
                    // The game could not be saved and was rolled back: the added file is not used, the old one still is.
                    if (added != null)
                    {
                        TryRemoveFile(added);
                    }

                    continue;
                }

                // Saved. Playnite only deletes a replaced image when the saved object is a copy, so delete it here; it
                // was backed up first. Only files in Playnite's own storage (relative paths) are deleted: web URLs and
                // absolute paths point at things that are not Playnite's.
                var previous = change.Item4;
                if (!string.IsNullOrEmpty(previous) && previous != added && IsDatabaseFile(previous) && (change.Item3 != null || BackupDirectory == null))
                {
                    TryRemoveFile(previous);
                }

                var entry = journal.FirstOrDefault(e => (string)e["id"] == game.Id.ToString());
                if (entry != null)
                {
                    entry["image"] = kind;
                    if (change.Item3 != null)
                    {
                        entry["backup"] = change.Item3;
                    }
                }
            }

            applied.Clear();
            return 0;
        }

        private static bool IsDatabaseFile(string path)
        {
            try
            {
                return !path.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !System.IO.Path.IsPathRooted(path);
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        private void TryRemoveFile(string databasePath)
        {
            try
            {
                Api.Database.RemoveFile(databasePath);
            }
            catch (Exception e)
            {
                logger.Warn(e, $"Could not remove the unused image file {databasePath}.");
            }
        }
    }

    /// <summary>
    /// Removes a few games from the library. Installed or running games are refused. Each game's stored fields and
    /// images are copied to the backup folder first, because Playnite deletes a removed game's images.
    /// </summary>
    public class RemoveGamesTool : IMcpWriteTool
    {
        public const int MaxIds = 10;

        private static readonly ILogger logger = LogManager.GetLogger();

        private readonly IPlayniteAPI api;
        private readonly WriteGate gate;

        public RemoveGamesTool(IPlayniteAPI api, WriteGate gate = null)
        {
            this.api = api;
            this.gate = gate ?? WriteGate.Unrestricted();
        }

        public string Name => "remove_games";

        public string Description =>
            $"Remove up to {MaxIds} games from the Playnite library. Refused, with nothing removed, if any of them is installed or running. " +
            "Each game's data and images are backed up first and the backup paths are returned. With exclude_from_import, " +
            "games from library add-ons (Steam, Xbox, ...) are added to Playnite's import exclusions, so the next library update " +
            "does not add them again. Prefer set_hidden unless the user asked for removal.";

        public JObject InputSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["ids"] = new JObject
                {
                    ["type"] = "array",
                    ["items"] = new JObject { ["type"] = "string" },
                    ["description"] = $"Ids of the games to remove (from search_games), up to {MaxIds}."
                },
                ["exclude_from_import"] = new JObject
                {
                    ["type"] = "boolean",
                    ["description"] = "true to stop library add-ons from importing these games again."
                }
            },
            ["required"] = new JArray("ids", "exclude_from_import")
        };

        public object Execute(JObject arguments)
        {
            var ids = Args.StringList(arguments, "ids") ?? throw new McpToolException("'ids' is required.");
            if (ids.Count > MaxIds)
            {
                throw new McpToolException($"At most {MaxIds} games per call.");
            }

            var exclude = Args.Bool(arguments, "exclude_from_import") ?? throw new McpToolException("'exclude_from_import' is required.");

            JObject result = null;
            Exception error = null;
            api.MainView.UIDispatcher.Invoke(() =>
            {
                try
                {
                    result = Apply(ids, exclude);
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

        private JObject Apply(List<string> ids, bool exclude)
        {
            if (!gate.IsOpen)
            {
                throw new McpToolException(WriteTool.GateClosedMessage);
            }

            var games = new List<Game>();
            var notFound = new JArray();
            foreach (var id in ids)
            {
                var game = Guid.TryParse(id, out var guid) ? api.Database.Games.Get(guid) : null;
                if (game == null)
                {
                    notFound.Add(id);
                }
                else if (games.All(g => g.Id != game.Id))
                {
                    games.Add(game);
                }
            }

            var busy = games.Where(g => g.IsInstalled || g.IsRunning || g.IsLaunching || g.IsInstalling || g.IsUninstalling).ToList();
            if (busy.Count > 0)
            {
                throw new McpToolException(
                    $"Installed or running games cannot be removed: {string.Join(", ", busy.Select(g => $"'{g.Name}'"))}. Nothing was removed.");
            }

            if (exclude)
            {
                PlayniteWindows.EnsureSettingsClosed();
            }

            var exclusions = exclude ? games.Where(g => g.PluginId != Guid.Empty && !string.IsNullOrEmpty(g.GameId)).ToList() : new List<Game>();
            var budget = gate.Budget;
            var planned = games.Count + exclusions.Count;
            if (planned > budget.Remaining)
            {
                throw new McpToolException(
                    $"This call could make up to {planned} changes, but only {budget.Remaining} more changes are allowed in the next hour " +
                    $"(limit {budget.MaxChangesPerHour} per hour, set in the Playnite MCP Server settings). Nothing was removed.");
            }

            // Back up everything before removing anything; a failed backup stops the whole call.
            var backups = new Dictionary<Guid, JObject>();
            foreach (var game in games)
            {
                var backup = new JObject { ["record"] = Backups.SaveRecord(gate.BackupDirectory, game) };
                foreach (var image in new[] { Tuple.Create("cover", game.CoverImage), Tuple.Create("background", game.BackgroundImage), Tuple.Create("icon", game.Icon) })
                {
                    var copy = Backups.CopyFile(api.Database, gate.BackupDirectory, game.Id, image.Item1, image.Item2);
                    if (copy != null)
                    {
                        backup[image.Item1] = copy;
                    }
                }

                backups[game.Id] = backup;
            }

            var callId = Guid.NewGuid().ToString("N").Substring(0, 12);
            var removed = new JArray();
            var failed = new JArray();
            var journal = new List<JObject>();
            var changes = 0;
            Exception afterSave = null;
            var buffer = api.Database.BufferedUpdate();
            try
            {
                foreach (var game in games)
                {
                    var row = new JObject { ["id"] = game.Id.ToString(), ["name"] = game.Name, ["backup"] = backups[game.Id] };
                    try
                    {
                        api.Database.Games.Remove(game.Id);
                    }
                    catch (Exception e)
                    {
                        logger.Error(e, $"MCP remove_games could not remove game {game.Id}.");
                        row["error"] = e.Message;
                        row.Remove("backup");
                        failed.Add(row);
                        continue;
                    }

                    changes++;
                    if (exclusions.Contains(game))
                    {
                        try
                        {
                            row["excluded_from_import"] = Exclude(game, out var exclusionId);
                            if ((bool)row["excluded_from_import"])
                            {
                                // Lets remove_import_exclusions undo it.
                                row["exclusion_id"] = exclusionId.ToString();
                                changes++;
                            }
                        }
                        catch (Exception e)
                        {
                            logger.Error(e, $"MCP remove_games could not add game {game.Id} to the import exclusions.");
                            row["excluded_from_import"] = false;
                            row["exclusion_error"] = e.Message;
                        }
                    }

                    removed.Add(row);
                    journal.Add(new JObject
                    {
                        ["time"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                        ["tool"] = Name,
                        ["call"] = callId,
                        ["id"] = game.Id.ToString(),
                        ["name"] = game.Name,
                        ["removed"] = true,
                        ["backup"] = backups[game.Id],
                        ["excluded_from_import"] = row["excluded_from_import"] ?? false,
                        ["exclusion_id"] = row["exclusion_id"],
                        ["changes"] = (bool?)row["excluded_from_import"] == true ? 2 : 1
                    });
                }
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
                    logger.Error(e, "MCP remove_games: error after the games were removed.");
                }
            }

            budget.Record(changes);
            gate.Journal(journal);
            logger.Info($"MCP remove_games: {removed.Count} removed, {failed.Count} failed, {notFound.Count} not found.");

            var result = new JObject { ["removed"] = removed };
            if (failed.Count > 0)
            {
                result["failed"] = failed;
            }

            if (notFound.Count > 0)
            {
                result["not_found"] = notFound;
            }

            if (afterSave != null)
            {
                result["warning"] = "The games were removed, but Playnite reported an error afterwards (see its extensions.log): " +
                    afterSave.Message + " Do not repeat this call.";
            }

            return result;
        }

        /// <summary>Adds the game to Playnite's import exclusions; false when it already was excluded.</summary>
        private bool Exclude(Game game, out Guid id)
        {
            var item = new ImportExclusionItem(game.GameId, game.Name, game.PluginId, LibraryName(game));
            id = item.Id;
            if (api.Database.ImportExclusions.Get(item.Id) != null)
            {
                return false;
            }

            api.Database.ImportExclusions.Add(item);
            return true;
        }

        private string LibraryName(Game game)
        {
            try
            {
                var plugin = api.Addons?.Plugins?.OfType<LibraryPlugin>().FirstOrDefault(p => p.Id == game.PluginId);
                if (plugin != null)
                {
                    return plugin.Name;
                }
            }
            catch (Exception e)
            {
                logger.Warn(e, "Could not look up library add-ons.");
            }

            return game.SourceId != Guid.Empty ? api.Database.Sources.Get(game.SourceId)?.Name ?? "Unknown" : "Unknown";
        }
    }
}
