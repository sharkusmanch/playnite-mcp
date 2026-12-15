using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Playnite.SDK;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tools
{
    public class GetLibraryStatsTool : IMcpTool
    {
        private readonly IPlayniteAPI api;

        public GetLibraryStatsTool(IPlayniteAPI api)
        {
            this.api = api;
        }

        public string Name => "get_library_stats";

        public string Description =>
            "Summary of the Playnite library: total, installed and hidden game counts, total playtime, " +
            "and game counts by source, platform and completion status.";

        public JObject InputSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject()
        };

        public object Execute(JObject arguments)
        {
            var games = LibraryIndex.Snapshot(api.Database.Games);

            return new
            {
                total_games = games.Count,
                installed = games.Count(g => g.IsInstalled),
                hidden = games.Count(g => g.Hidden),
                favorites = games.Count(g => g.Favorite),
                total_playtime_hours = Hours(games.Aggregate(0UL, (sum, g) => sum + g.Playtime)),
                by_source = CountBy(games.Select(g => g.Source?.Name ?? "(none)")),
                by_platform = CountBy(games.SelectMany(g => g.Platforms?.Count > 0 ? g.Platforms.Select(p => string.IsNullOrEmpty(p?.Name) ? "(unnamed)" : p.Name) : new[] { "(none)" })),
                by_completion_status = CountBy(games.Select(g => g.CompletionStatus?.Name ?? "(none)"))
            };
        }

        private static Dictionary<string, int> CountBy(IEnumerable<string> values)
        {
            return values
                .GroupBy(v => v)
                .OrderByDescending(g => g.Count())
                .ToDictionary(g => g.Key, g => g.Count());
        }

        private static double Hours(ulong seconds)
        {
            return System.Math.Round(seconds / 3600.0, 1);
        }
    }
}
