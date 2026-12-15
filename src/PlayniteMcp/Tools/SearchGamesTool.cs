using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Playnite.SDK;
using Playnite.SDK.Models;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tools
{
    public class SearchGamesTool : IMcpTool
    {
        public const int MaxLimit = 500;

        private static readonly string[] sortFields =
        {
            "name", "playtime", "last_played", "added", "release_date", "user_score", "critic_score", "community_score"
        };

        // Value filters that take a list of names and match games having any of them.
        private static readonly ValueField[] valueFilters = ValueField.Filterable;

        private static readonly JObject schema = BuildSchema();

        private readonly IPlayniteAPI api;

        public SearchGamesTool(IPlayniteAPI api)
        {
            this.api = api;
        }

        public string Name => "search_games";

        public string Description =>
            "Search the Playnite library with filters, sorting and paging. All filters are optional and combined with AND; " +
            "list filters (genres, tags, sources...) match games having ANY of the given values (case-insensitive exact names; " +
            "use list_values to discover them). Hidden games are excluded unless 'hidden' is set. " +
            "Returns compact rows (id, name, source, platforms, installed, playtime_h, last_played, completion, release_year, " +
            "user_score, critic_score, up to 4 genres, favorite); empty fields are omitted. Use 'include' for extra fields " +
            "and get_game for descriptions and full details. Response has 'total' and 'next_offset' for paging.";

        public JObject InputSchema => schema;

        public object Execute(JObject arguments)
        {
            return Search(arguments, null);
        }

        /// <summary>Runs a search; <paramref name="extraFilter"/> lets convenience tools add fixed conditions.</summary>
        public JObject Search(JObject args, Func<Game, bool> extraFilter)
        {
            var index = new LibraryIndex(api.Database);
            var filters = new List<Func<Game, bool>>();
            if (extraFilter != null)
            {
                filters.Add(extraFilter);
            }

            var query = LibraryIndex.SearchableQuery(Args.String(args, "query"), "query");
            if (query != null)
            {
                filters.Add(g => LibraryIndex.ContainsText(g.Name, query));
            }

            foreach (var field in valueFilters)
            {
                var requested = Args.StringList(args, field.Key);
                if (requested != null)
                {
                    var ids = index.Resolve(field, requested);
                    filters.Add(g => field.GameIds(g).Any(ids.Contains));
                }
            }

            AddBoolFilter(filters, Args.Bool(args, "installed"), g => g.IsInstalled);
            AddBoolFilter(filters, Args.Bool(args, "favorite"), g => g.Favorite);
            var hidden = Args.Bool(args, "hidden");
            AddBoolFilter(filters, hidden ?? false, g => g.Hidden);

            AddRange(filters, args, "min_playtime_hours", "max_playtime_hours", g => g.Playtime / 3600.0);
            AddRange(filters, args, "min_release_year", "max_release_year", g => g.ReleaseDate?.Year);
            AddRange(filters, args, "min_user_score", "max_user_score", g => g.UserScore);
            AddRange(filters, args, "min_critic_score", "max_critic_score", g => g.CriticScore);
            AddRange(filters, args, "min_community_score", "max_community_score", g => g.CommunityScore);

            var playedAfter = Args.Date(args, "last_played_after");
            if (playedAfter != null)
            {
                filters.Add(g => g.LastActivity >= playedAfter);
            }

            var playedBefore = Args.Date(args, "last_played_before");
            if (playedBefore != null)
            {
                var end = playedBefore.Value.AddDays(1);
                filters.Add(g => g.LastActivity < end);
            }

            var include = Args.StringList(args, "include");
            if (include != null)
            {
                var invalid = include.Where(f => !LibraryIndex.ExtraFields.Contains(f)).ToList();
                if (invalid.Count > 0)
                {
                    throw new McpToolException($"Unknown include field(s): {string.Join(", ", invalid)}. Valid: {string.Join(", ", LibraryIndex.ExtraFields)}.");
                }
            }

            var sort = Args.Enum(args, "sort", sortFields, "name");
            var order = Args.Enum(args, "order", new[] { "asc", "desc" }, sort == "name" ? "asc" : "desc");
            var limit = Args.Int(args, "limit", 50, 1, MaxLimit);
            var offset = Args.Int(args, "offset", 0, 0, int.MaxValue);

            var matches = index.Games.Where(g => filters.All(f => f(g))).ToList();
            var sorted = Sort(matches, sort, order == "desc");
            var page = sorted.Skip(offset).Take(limit).ToList();
            var includeSet = include == null ? null : new HashSet<string>(include);

            var result = new JObject
            {
                ["total"] = matches.Count,
                ["offset"] = offset,
                ["returned"] = page.Count
            };

            if (offset + page.Count < matches.Count)
            {
                result["next_offset"] = offset + page.Count;
            }

            result["games"] = new JArray(page.Select(g => index.Row(g, includeSet)));
            return result;
        }

        private static void AddBoolFilter(List<Func<Game, bool>> filters, bool? wanted, Func<Game, bool> property)
        {
            if (wanted != null)
            {
                filters.Add(g => property(g) == wanted.Value);
            }
        }

        private static void AddRange(List<Func<Game, bool>> filters, JObject args, string minName, string maxName, Func<Game, double?> value)
        {
            var min = Args.Number(args, minName);
            var max = Args.Number(args, maxName);
            if (min != null)
            {
                filters.Add(g => value(g) >= min);
            }

            if (max != null)
            {
                filters.Add(g => value(g) <= max);
            }
        }

        private static IEnumerable<Game> Sort(List<Game> games, string sort, bool descending)
        {
            Func<Game, IComparable> key;
            switch (sort)
            {
                case "playtime": key = g => g.Playtime; break;
                case "last_played": key = g => g.LastActivity; break;
                case "added": key = g => g.Added; break;
                case "release_date": key = g => LibraryIndex.ReleaseSortKey(g.ReleaseDate); break;
                case "user_score": key = g => g.UserScore; break;
                case "critic_score": key = g => g.CriticScore; break;
                case "community_score": key = g => g.CommunityScore; break;
                default: key = SortName; break;
            }

            // Games without a value always go last, whatever the order.
            var keyed = games.Select(g => new { Game = g, Key = key(g) }).ToList();
            var withValue = keyed.Where(x => x.Key != null);
            var ordered = descending
                ? withValue.OrderByDescending(x => x.Key, comparer)
                : withValue.OrderBy(x => x.Key, comparer);

            // The id breaks remaining ties so paging through games with identical names is stable.
            return ordered
                .ThenBy(x => SortName(x.Game), comparer)
                .ThenBy(x => x.Game.Id)
                .Select(x => x.Game)
                .Concat(keyed.Where(x => x.Key == null).Select(x => x.Game).OrderBy(SortName, comparer).ThenBy(g => g.Id));
        }

        private static IComparable SortName(Game game)
        {
            return string.IsNullOrEmpty(game.SortingName) ? game.Name ?? "" : game.SortingName;
        }

        private static readonly IComparer<IComparable> comparer = Comparer<IComparable>.Create((a, b) =>
            a is string sa && b is string sb
                ? StringComparer.CurrentCultureIgnoreCase.Compare(sa, sb)
                : a.CompareTo(b));

        private static JObject BuildSchema()
        {
            var properties = new JObject
            {
                ["query"] = Prop("string", "Case-insensitive substring of the game name.")
            };

            foreach (var field in valueFilters)
            {
                properties[field.Key] = new JObject
                {
                    ["type"] = "array",
                    ["items"] = new JObject { ["type"] = "string" },
                    ["description"] = $"Match games with any of these {field.Key.Replace('_', ' ')} (exact names, case-insensitive)."
                };
            }

            properties["installed"] = Prop("boolean", "Only installed (true) or not installed (false) games.");
            properties["favorite"] = Prop("boolean", "Only favorites (true) or non-favorites (false).");
            properties["hidden"] = Prop("boolean", "true = only hidden games. Omitted or false = hidden games excluded.");
            properties["min_playtime_hours"] = Prop("number", "Minimum playtime in hours.");
            properties["max_playtime_hours"] = Prop("number", "Maximum playtime in hours. Use 0 for never-played games.");
            properties["last_played_after"] = Prop("string", "Last played on or after this date (YYYY-MM-DD).");
            properties["last_played_before"] = Prop("string", "Last played on or before this date (YYYY-MM-DD).");
            properties["min_release_year"] = Prop("integer", "Released in or after this year.");
            properties["max_release_year"] = Prop("integer", "Released in or before this year.");
            foreach (var score in new[] { "user", "critic", "community" })
            {
                properties[$"min_{score}_score"] = Prop("number", $"Minimum {score} score (0-100).");
                properties[$"max_{score}_score"] = Prop("number", $"Maximum {score} score (0-100).");
            }

            properties["sort"] = new JObject
            {
                ["type"] = "string",
                ["enum"] = new JArray(sortFields),
                ["description"] = "Sort field (default name). Games without a value for the sort field come last."
            };
            properties["order"] = new JObject
            {
                ["type"] = "string",
                ["enum"] = new JArray("asc", "desc"),
                ["description"] = "Sort order. Default asc for name, desc otherwise."
            };
            properties["limit"] = Prop("integer", $"Max rows to return (default 50, max {MaxLimit}).");
            properties["offset"] = Prop("integer", "Rows to skip, for paging (use next_offset from the previous response).");
            properties["include"] = new JObject
            {
                ["type"] = "array",
                ["items"] = new JObject { ["type"] = "string", ["enum"] = new JArray(LibraryIndex.ExtraFields) },
                ["description"] = "Extra fields to add to each row."
            };

            return new JObject
            {
                ["type"] = "object",
                ["properties"] = properties
            };
        }

        private static JObject Prop(string type, string description)
        {
            return new JObject { ["type"] = type, ["description"] = description };
        }
    }
}
