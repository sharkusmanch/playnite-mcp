using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;
using Playnite.SDK;
using Playnite.SDK.Models;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tools
{
    /// <summary>A named list field of a game (genres, tags, ...) backed by a database collection.</summary>
    public class ValueField
    {
        public string Key { get; }
        public string Singular { get; }
        public Func<IGameDatabaseAPI, IEnumerable<DatabaseObject>> Items { get; }
        public Func<Game, IEnumerable<Guid>> GameIds { get; }

        private ValueField(string key, string singular, Func<IGameDatabaseAPI, IEnumerable<DatabaseObject>> items, Func<Game, IEnumerable<Guid>> gameIds)
        {
            Key = key;
            Singular = singular;
            Items = items;
            GameIds = gameIds;
        }

        private static IEnumerable<Guid> One(Guid id) => id == Guid.Empty ? Enumerable.Empty<Guid>() : new[] { id };
        private static IEnumerable<Guid> Many(List<Guid> ids) => ids ?? Enumerable.Empty<Guid>();

        public static readonly ValueField Genres = new ValueField("genres", "genre", db => db.Genres, g => Many(g.GenreIds));
        public static readonly ValueField Tags = new ValueField("tags", "tag", db => db.Tags, g => Many(g.TagIds));
        public static readonly ValueField Features = new ValueField("features", "feature", db => db.Features, g => Many(g.FeatureIds));
        public static readonly ValueField Sources = new ValueField("sources", "source", db => db.Sources, g => One(g.SourceId));
        public static readonly ValueField Platforms = new ValueField("platforms", "platform", db => db.Platforms, g => Many(g.PlatformIds));
        public static readonly ValueField CompletionStatuses = new ValueField("completion_statuses", "completion status", db => db.CompletionStatuses, g => One(g.CompletionStatusId));
        public static readonly ValueField Series = new ValueField("series", "series", db => db.Series, g => Many(g.SeriesIds));
        public static readonly ValueField Developers = new ValueField("developers", "developer", db => db.Companies, g => Many(g.DeveloperIds));
        public static readonly ValueField Publishers = new ValueField("publishers", "publisher", db => db.Companies, g => Many(g.PublisherIds));
        public static readonly ValueField Categories = new ValueField("categories", "category", db => db.Categories, g => Many(g.CategoryIds));

        public static readonly ValueField AgeRatings = new ValueField("age_ratings", "age rating", db => db.AgeRatings, g => Many(g.AgeRatingIds));
        public static readonly ValueField Regions = new ValueField("regions", "region", db => db.Regions, g => Many(g.RegionIds));

        /// <summary>Fields exposed as search filters and in list_values.</summary>
        public static readonly ValueField[] Filterable = { Sources, Platforms, Genres, Tags, Features, CompletionStatuses, Developers, Publishers, Series, Categories };
    }

    /// <summary>
    /// Snapshot of the library for one tool call: the game list plus id-to-name lookups,
    /// so rows can be built without per-game database lookups.
    /// </summary>
    public class LibraryIndex
    {
        private readonly IGameDatabaseAPI db;
        private readonly Dictionary<ValueField, Dictionary<Guid, string>> names = new Dictionary<ValueField, Dictionary<Guid, string>>();

        public List<Game> Games { get; }

        public IGameDatabaseAPI Database => db;

        public LibraryIndex(IGameDatabaseAPI db)
        {
            this.db = db;
            Games = Snapshot(db.Games);
        }

        /// <summary>
        /// Copies a database collection safely while a library update may be changing it. ToList() on Playnite's
        /// ItemCollection reads Count and then copies into an array of that size, which throws if an item is added
        /// in between; enumerating uses the collection's own snapshot.
        /// </summary>
        public static List<T> Snapshot<T>(IEnumerable<T> items) => items.Select(item => item).ToList();

        /// <summary>Case- and accent-insensitive substring match, so "pokemon" finds "Pokémon".</summary>
        public static bool ContainsText(string text, string query) =>
            text != null && CultureInfo.InvariantCulture.CompareInfo.IndexOf(text, query, MatchOptions) >= 0;

        private const CompareOptions MatchOptions =
            CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreWidth | CompareOptions.IgnoreKanaType;

        /// <summary>
        /// Rejects a query made only of characters the match ignores (combining accents, soft hyphens, ...), which
        /// would otherwise match every name and look like a filter that worked.
        /// </summary>
        public static string SearchableQuery(string query, string argument)
        {
            if (query != null && CultureInfo.InvariantCulture.CompareInfo.Compare(query, "", MatchOptions) == 0)
            {
                throw new McpToolException($"'{argument}' has no searchable characters.");
            }

            return query;
        }
        public Dictionary<Guid, string> NameMap(ValueField field)
        {
            if (!names.TryGetValue(field, out var map))
            {
                map = new Dictionary<Guid, string>();
                foreach (var item in field.Items(db))
                {
                    map[item.Id] = item.Name;
                }

                names[field] = map;
            }

            return map;
        }

        public string Name(ValueField field, Game game)
        {
            return Names(field, game).FirstOrDefault();
        }

        public List<string> Names(ValueField field, Game game)
        {
            var map = NameMap(field);
            return field.GameIds(game)
                .Select(id => map.TryGetValue(id, out var name) ? name : null)
                .Where(name => !string.IsNullOrEmpty(name))
                .ToList();
        }

        /// <summary>Resolves value names (case-insensitive) to ids, failing with suggestions for unknown names.</summary>
        public HashSet<Guid> Resolve(ValueField field, IEnumerable<string> requested)
        {
            var map = NameMap(field);
            var ids = new HashSet<Guid>();
            foreach (var name in requested)
            {
                var matches = map.Where(kv => string.Equals(kv.Value, name, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).ToList();
                if (matches.Count == 0)
                {
                    var suggestions = map.Values
                        .Where(v => ContainsText(v, name))
                        .Distinct()
                        .Take(5)
                        .ToList();
                    var hint = suggestions.Count > 0
                        ? $" Did you mean: {string.Join(", ", suggestions.Select(s => $"'{s}'"))}?"
                        : $" Use list_values with field '{field.Key}' to see valid values.";
                    throw new McpToolException($"Unknown {field.Singular} '{name}'.{hint}");
                }

                ids.UnionWith(matches);
            }

            return ids;
        }

        /// <summary>Compact game row; empty and default values are omitted to save tokens.</summary>
        public JObject Row(Game game, ISet<string> include)
        {
            var row = new JObject
            {
                ["id"] = game.Id.ToString(),
                ["name"] = game.Name
            };

            AddIfSet(row, "source", Name(ValueField.Sources, game));
            AddIfSet(row, "platforms", Names(ValueField.Platforms, game));
            if (game.IsInstalled)
            {
                row["installed"] = true;
            }

            if (game.Playtime > 0)
            {
                row["playtime_h"] = Hours(game.Playtime);
            }

            AddIfSet(row, "last_played", FormatDate(game.LastActivity));
            AddIfSet(row, "completion", Name(ValueField.CompletionStatuses, game));
            AddIfSet(row, "release_year", game.ReleaseDate?.Year);
            AddIfSet(row, "user_score", game.UserScore);
            AddIfSet(row, "critic_score", game.CriticScore);
            AddIfSet(row, "genres", Names(ValueField.Genres, game).Take(4).ToList());
            if (game.Favorite)
            {
                row["favorite"] = true;
            }

            if (game.Hidden)
            {
                row["hidden"] = true;
            }

            if (include != null)
            {
                foreach (var field in include)
                {
                    AddExtra(row, game, field);
                }
            }

            return row;
        }

        public static readonly string[] ExtraFields =
        {
            "tags", "features", "developers", "publishers", "series", "categories",
            "community_score", "added", "play_count", "install_size_gb"
        };

        private void AddExtra(JObject row, Game game, string field)
        {
            switch (field)
            {
                case "tags": AddIfSet(row, field, Names(ValueField.Tags, game)); break;
                case "features": AddIfSet(row, field, Names(ValueField.Features, game)); break;
                case "developers": AddIfSet(row, field, Names(ValueField.Developers, game)); break;
                case "publishers": AddIfSet(row, field, Names(ValueField.Publishers, game)); break;
                case "series": AddIfSet(row, field, Names(ValueField.Series, game)); break;
                case "categories": AddIfSet(row, field, Names(ValueField.Categories, game)); break;
                case "community_score": AddIfSet(row, field, game.CommunityScore); break;
                case "added": AddIfSet(row, field, FormatDate(game.Added)); break;
                case "play_count": if (game.PlayCount > 0) row[field] = game.PlayCount; break;
                case "install_size_gb": AddIfSet(row, field, Gigabytes(game.InstallSize)); break;
            }
        }

        public static void AddIfSet(JObject obj, string key, object value)
        {
            switch (value)
            {
                case null:
                    return;
                case string s when s.Length == 0:
                    return;
                case IList<string> list:
                    if (list.Count > 0)
                    {
                        obj[key] = new JArray(list);
                    }

                    return;
                default:
                    obj[key] = JToken.FromObject(value);
                    return;
            }
        }

        public static double Hours(ulong seconds) => Math.Round(seconds / 3600.0, 1);

        public static double? Gigabytes(ulong? bytes) => bytes > 0 ? Math.Round(bytes.Value / 1073741824.0, 2) : (double?)null;

        public static string FormatDate(DateTime? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        public static string FormatReleaseDate(ReleaseDate? date)
        {
            if (date == null)
            {
                return null;
            }

            var d = date.Value;
            if (d.Month == null)
            {
                return d.Year.ToString("D4");
            }

            return d.Day == null ? $"{d.Year:D4}-{d.Month:D2}" : $"{d.Year:D4}-{d.Month:D2}-{d.Day:D2}";
        }

        /// <summary>Sortable number for a (possibly partial) release date.</summary>
        public static int? ReleaseSortKey(ReleaseDate? date)
        {
            return date == null ? (int?)null : date.Value.Year * 10000 + (date.Value.Month ?? 0) * 100 + (date.Value.Day ?? 0);
        }
    }
}
