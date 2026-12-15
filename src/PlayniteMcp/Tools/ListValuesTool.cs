using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Playnite.SDK;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tools
{
    public class ListValuesTool : IMcpTool
    {
        private static readonly JObject schema = new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["field"] = new JObject
                {
                    ["type"] = "string",
                    ["enum"] = new JArray(ValueField.Filterable.Select(f => f.Key)),
                    ["description"] = "Which field's values to list."
                },
                ["query"] = new JObject
                {
                    ["type"] = "string",
                    ["description"] = "Only values containing this text (case-insensitive)."
                },
                ["limit"] = new JObject
                {
                    ["type"] = "integer",
                    ["description"] = "Max values to return (default 200, max 2000)."
                }
            },
            ["required"] = new JArray("field")
        };

        private readonly IPlayniteAPI api;

        public ListValuesTool(IPlayniteAPI api)
        {
            this.api = api;
        }

        public string Name => "list_values";

        public string Description =>
            "List the values that exist in the library for a field (genres, tags, features, sources, platforms, " +
            "completion_statuses, series, developers, publishers, categories), each with its game count, most used first. " +
            "Use it to find the exact names to pass as search_games filters.";

        public JObject InputSchema => schema;

        public object Execute(JObject arguments)
        {
            var key = Args.Enum(arguments, "field", ValueField.Filterable.Select(f => f.Key), null)
                ?? throw new McpToolException("'field' is required.");
            var field = ValueField.Filterable.First(f => f.Key == key);
            var query = LibraryIndex.SearchableQuery(Args.String(arguments, "query"), "query");
            var limit = Args.Int(arguments, "limit", 200, 1, 2000);

            var index = new LibraryIndex(api.Database);
            var map = index.NameMap(field);

            // Values that differ only in case are listed once, so count games per name rather than per id:
            // a game carrying both "RPG" and "rpg" counts once.
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var game in index.Games)
            {
                var names = field.GameIds(game)
                    .Select(id => map.TryGetValue(id, out var name) ? name : null)
                    .Where(name => !string.IsNullOrEmpty(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase);
                foreach (var name in names)
                {
                    counts.TryGetValue(name, out var count);
                    counts[name] = count + 1;
                }
            }

            // Companies are shared by developers and publishers, so only list the ones used in this role.
            var keepUnused = field != ValueField.Developers && field != ValueField.Publishers;
            var values = map.Values
                .Where(name => !string.IsNullOrEmpty(name))
                .GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
                .Select(g => new { Name = g.First(), Count = counts.TryGetValue(g.Key, out var c) ? c : 0 })
                .Where(v => keepUnused || v.Count > 0)
                .Where(v => query == null || LibraryIndex.ContainsText(v.Name, query))
                .OrderByDescending(v => v.Count)
                .ThenBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            return new JObject
            {
                ["field"] = field.Key,
                ["total"] = values.Count,
                ["values"] = new JArray(values.Take(limit).Select(v => new JObject { ["name"] = v.Name, ["games"] = v.Count }))
            };
        }
    }
}
