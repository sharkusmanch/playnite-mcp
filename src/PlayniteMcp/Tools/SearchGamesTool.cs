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
            "and get_game for descriptions and full details; 'fields' keeps only the named ones. Response has 'total' and 'next_offset' for paging, " +
            "and 'selection', which write tools need to change exactly these games by filter.";

        public JObject InputSchema => schema;

        public object Execute(JObject arguments)
        {
            return Search(arguments, null);
        }

        /// <summary>Row fields that 'fields' can select, besides the extra ones from 'include'.</summary>
        public static readonly string[] RowFields =
        {
            "name", "source", "platforms", "installed", "playtime_h", "last_played", "completion", "release_year",
            "user_score", "critic_score", "genres", "favorite", "hidden"
        };

        /// <summary>Runs a search; <paramref name="extraFilter"/> lets convenience tools add fixed conditions.</summary>
        public JObject Search(JObject args, Func<Game, bool> extraFilter)
        {
            var index = new LibraryIndex(api.Database);
            var filter = GameFilter.Build(args, index);

            var include = Args.StringList(args, "include");
            if (include != null)
            {
                var invalid = include.Where(f => !LibraryIndex.ExtraFields.Contains(f)).ToList();
                if (invalid.Count > 0)
                {
                    throw new McpToolException($"Unknown include field(s): {string.Join(", ", invalid)}. Valid: {string.Join(", ", LibraryIndex.ExtraFields)}.");
                }
            }

            var fields = Args.StringList(args, "fields");
            if (fields != null)
            {
                var invalid = fields.Where(f => f != "id" && !RowFields.Contains(f) && !LibraryIndex.ExtraFields.Contains(f)).ToList();
                if (invalid.Count > 0)
                {
                    throw new McpToolException($"Unknown field(s): {string.Join(", ", invalid)}. Valid: {string.Join(", ", RowFields.Concat(LibraryIndex.ExtraFields))}.");
                }
            }

            var sort = Args.Enum(args, "sort", sortFields, "name");
            var order = Args.Enum(args, "order", new[] { "asc", "desc" }, sort == "name" ? "asc" : "desc");
            var limit = Args.Int(args, "limit", 50, 1, MaxLimit);
            var offset = Args.Int(args, "offset", 0, 0, int.MaxValue);

            var matches = index.Games.Where(g => (extraFilter == null || extraFilter(g)) && filter(g)).ToList();
            var sorted = Sort(matches, sort, order == "desc");
            var page = sorted.Skip(offset).Take(limit).ToList();

            // Extra fields named in 'fields' are computed like 'include'; then only 'id' and the named fields are kept.
            var extras = (include ?? new List<string>()).Concat((fields ?? new List<string>()).Where(LibraryIndex.ExtraFields.Contains)).ToList();
            var includeSet = extras.Count == 0 ? null : new HashSet<string>(extras);
            var keep = fields == null ? null : new HashSet<string>(fields) { "id" };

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

            if (extraFilter == null && matches.Count > 0 && matches.Count <= WriteTool.MaxFilterMatches)
            {
                // Lets write tools target exactly these games with the same filters.
                result["selection"] = GameFilter.Selection(matches);
            }

            result["games"] = new JArray(page.Select(g =>
            {
                var row = index.Row(g, includeSet);
                if (keep != null)
                {
                    foreach (var name in row.Properties().Select(p => p.Name).Where(n => !keep.Contains(n)).ToList())
                    {
                        row.Remove(name);
                    }
                }

                return row;
            }));
            return result;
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
            var properties = new JObject();
            GameFilter.AddSchema(properties);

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
            properties["fields"] = new JObject
            {
                ["type"] = "array",
                ["items"] = new JObject { ["type"] = "string" },
                ["description"] = "Return only these row fields (id is always included), e.g. [\"name\"] to collect ids cheaply. " +
                    "Extra fields from 'include' can be named here too."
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
