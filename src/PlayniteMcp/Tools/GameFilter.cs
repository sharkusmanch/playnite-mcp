using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Playnite.SDK.Models;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tools
{
    /// <summary>The game filters of search_games, also used by write tools to target games without listing ids.</summary>
    public static class GameFilter
    {
        private static readonly string[] rangeKeys =
        {
            "min_playtime_hours", "max_playtime_hours", "min_release_year", "max_release_year",
            "min_user_score", "max_user_score", "min_critic_score", "max_critic_score", "min_community_score", "max_community_score"
        };

        /// <summary>Every argument that is a filter.</summary>
        public static readonly string[] Keys = new[] { "query", "preset" }
            .Concat(ValueField.Filterable.Select(f => f.Key))
            .Concat(new[] { "installed", "favorite", "hidden", "last_played_after", "last_played_before" })
            .Concat(rangeKeys)
            .ToArray();

        public static void AddSchema(JObject properties)
        {
            properties["query"] = Prop("string", "Case-insensitive, accent-insensitive substring of the game name.");
            properties["preset"] = Prop("string", "Games a Playnite filter preset shows (name or id; see list_filter_presets), matched by Playnite. " +
                "Its own hidden setting applies unless 'hidden' is given.");
            foreach (var field in ValueField.Filterable)
            {
                properties[field.Key] = new JObject
                {
                    ["type"] = "array",
                    ["items"] = new JObject { ["type"] = "string" },
                    ["description"] = "Any of these names."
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
        }

        /// <summary>A predicate for the filter arguments in <paramref name="args"/>; unknown names are errors.</summary>
        public static Func<Game, bool> Build(JObject args, LibraryIndex index) => Build(args, index, out _);

        /// <summary>As <see cref="Build(JObject, LibraryIndex)"/>; <paramref name="preset"/> is the preset 'preset' named, if any.</summary>
        public static Func<Game, bool> Build(JObject args, LibraryIndex index, out FilterPreset preset)
        {
            preset = null;
            var filters = new List<Func<Game, bool>>();
            var query = LibraryIndex.SearchableQuery(Args.String(args, "query"), "query");
            if (query != null)
            {
                filters.Add(g => LibraryIndex.ContainsText(g.Name, query));
            }

            foreach (var field in ValueField.Filterable)
            {
                var requested = Args.StringList(args, field.Key);
                if (requested != null)
                {
                    var ids = index.Resolve(field, requested);
                    filters.Add(g => field.GameIds(g).Any(ids.Contains));
                }
            }

            AddBool(filters, Args.Bool(args, "installed"), g => g.IsInstalled);
            AddBool(filters, Args.Bool(args, "favorite"), g => g.Favorite);
            var presetName = Args.String(args, "preset");
            if (presetName != null)
            {
                // Playnite decides which games a preset shows, with its own rules (name matching, "None" values, ...).
                preset = PresetFormat.Find(index.Database, presetName.Trim(), "preset");
                filters.Add(PresetFormat.Matcher(index, preset.Settings));
            }

            // A preset has its own hidden setting; otherwise hidden games are left out unless asked for.
            var hidden = Args.Bool(args, "hidden");
            if (hidden != null || presetName == null)
            {
                AddBool(filters, hidden ?? false, g => g.Hidden);
            }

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

            return g => filters.All(f => f(g));
        }

        /// <summary>
        /// Checks a write tool's 'filter' object: only filter names, and at least one of them, so a forgotten filter
        /// cannot select the whole library.
        /// </summary>
        public static JObject Validate(JToken token)
        {
            var filter = CheckKeys(token);
            if (!filter.Properties().Any())
            {
                throw new McpToolException("'filter' needs at least one condition.");
            }

            return filter;
        }

        /// <summary>
        /// A read tool's optional 'filter' object, which limits the games it looks at: the same checks as
        /// <see cref="Validate"/>, but no filter (or an empty one) means every game the default filters keep.
        /// </summary>
        public static JObject Scope(JToken token) =>
            token == null || token.Type == JTokenType.Null ? new JObject() : CheckKeys(token);

        private static JObject CheckKeys(JToken token)
        {
            if (!(token is JObject filter))
            {
                throw new McpToolException("'filter' must be an object with search_games filters.");
            }

            var unknown = filter.Properties().Select(p => p.Name).Where(n => !Keys.Contains(n)).ToList();
            if (unknown.Count > 0)
            {
                throw new McpToolException($"Unknown filter(s): {string.Join(", ", unknown)}. Valid: {string.Join(", ", Keys)}.");
            }

            // Empty values would silently drop their condition: {"tags": []} would select every game, not untagged ones.
            var empty = filter.Properties()
                .Where(p => p.Value.Type == JTokenType.Null ||
                    (p.Value.Type == JTokenType.String && ((string)p.Value).Trim().Length == 0) ||
                    (p.Value is JArray list && list.All(v => v.Type != JTokenType.String || ((string)v).Trim().Length == 0)))
                .Select(p => p.Name)
                .ToList();
            if (empty.Count > 0)
            {
                throw new McpToolException($"Filter value(s) without content: {string.Join(", ", empty)}. Give real values or leave them out.");
            }

            return filter;
        }

        /// <summary>
        /// Identifies exactly which games a search matched: a hash of their ids. A write with a filter must give the
        /// selection that search_games returned for it, so it only changes the games the agent was shown.
        /// </summary>
        public static string Selection(IEnumerable<Game> games)
        {
            var ids = string.Join(",", games.Select(g => g.Id.ToString("N")).OrderBy(id => id, StringComparer.Ordinal));
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                var hash = sha.ComputeHash(System.Text.Encoding.ASCII.GetBytes(ids));
                return BitConverter.ToString(hash, 0, 12).Replace("-", "").ToLowerInvariant();
            }
        }

        private static void AddBool(List<Func<Game, bool>> filters, bool? wanted, Func<Game, bool> property)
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

        private static JObject Prop(string type, string description) => new JObject { ["type"] = type, ["description"] = description };
    }
}
