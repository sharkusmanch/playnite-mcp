using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using Playnite.SDK;
using Playnite.SDK.Models;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tools
{
    internal static class HygieneSchema
    {
        public static JObject Prop(string type, string description) => new JObject { ["type"] = type, ["description"] = description };

        public static JObject Enum(IEnumerable<string> values, string description) =>
            new JObject { ["type"] = "string", ["enum"] = new JArray(values), ["description"] = description };

        public static readonly JObject Filter = Prop("object",
            "search_games filters limiting which games are checked, e.g. {\"sources\":[\"Steam\",\"Xbox\"]}. Hidden games are left out; hidden:true checks only hidden games.");

        public static JObject Paging(JObject properties, int defaultLimit, int maxLimit)
        {
            properties["limit"] = Prop("integer", $"Max entries (default {defaultLimit}, max {maxLimit}).");
            properties["offset"] = Prop("integer", "Entries to skip (next_offset of the previous response).");
            return new JObject { ["type"] = "object", ["properties"] = properties };
        }

        /// <summary>Games in scope: the 'filter' argument, with search_games' defaults (no hidden games).</summary>
        public static List<Game> Games(JObject arguments, LibraryIndex index)
        {
            var filter = GameFilter.Build(GameFilter.Scope(arguments["filter"]), index);
            return index.Games.Where(filter).ToList();
        }

        public static void Page(JObject result, int total, int offset, int returned)
        {
            result["total"] = total;
            result["offset"] = offset;
            result["returned"] = returned;
            if (offset + returned < total)
            {
                result["next_offset"] = offset + returned;
            }
        }
    }

    /// <summary>Groups of games that are probably one game in several places (stores, manual entries).</summary>
    public class FindDuplicatesTool : IMcpTool
    {
        public const int MaxLimit = 200;
        public const int MaxGamesPerGroup = 25;

        private static readonly string[] matchModes = { "exact_name", "normalized", "loose" };
        private static readonly string[] sorts = { "confidence", "playtime", "name" };
        private static readonly string[] confidences = { "high", "medium", "low" };

        /// <summary>Reasons that on their own make a match near certain.</summary>
        private static readonly HashSet<string> strongReasons = new HashSet<string> { "same_name", "spelling", "the", "and", "platform" };

        private static readonly string[] rowFields = { "id", "name", "source", "platforms", "installed", "playtime_h", "last_played", "completion", "release_year", "favorite", "hidden" };

        private static readonly JObject schema = HygieneSchema.Paging(new JObject
        {
            ["filter"] = HygieneSchema.Filter,
            ["match"] = HygieneSchema.Enum(matchModes,
                "exact_name: same name apart from case, accents, symbols, punctuation. normalized (default): also ignores platform tags " +
                "like (PC), edition suffixes like Definitive Edition or GOTY, a year in brackets, a leading The, & vs and, Roman numerals. " +
                "loose: also ignores Remastered, Remake, HD, Redux, Anniversary."),
            ["sort"] = HygieneSchema.Enum(sorts,
                "confidence (default): high first, then groups with playtime on more copies. playtime: playtime on more copies first. name.")
        }, 25, MaxLimit);

        private readonly IPlayniteAPI api;

        public FindDuplicatesTool(IPlayniteAPI api)
        {
            this.api = api;
        }

        public string Name => "find_duplicates";

        public string Description =>
            "Find games that are probably the same game more than once, e.g. Steam and Xbox copies or a manual entry next to an import. " +
            "Each group has 'why' (same_name, spelling, the, and, numeral, platform, edition, year_in_name, remaster; " +
            "platform_name, release_years_match, release_years_differ, platforms_differ), a 'confidence' (low when years or platforms differ), and its games as rows with playtime and install state " +
            "to choose which copy to keep. Paged by group; 'duplicate_games' counts all games in groups.";

        public JObject InputSchema => schema;

        private class Member
        {
            public Game Game;
            public NormalizedName Name;
        }

        private class Group
        {
            public List<Member> Members;
            public string Key;
            public List<string> Why;
            public string Confidence;
            public int Played;
            public ulong Playtime;
        }

        public object Execute(JObject arguments)
        {
            var mode = Args.Enum(arguments, "match", matchModes, "normalized");
            var match = mode == "exact_name" ? NameMatch.ExactName : mode == "loose" ? NameMatch.Loose : NameMatch.Normalized;
            var sort = Args.Enum(arguments, "sort", sorts, "confidence");
            var limit = Args.Int(arguments, "limit", 25, 1, MaxLimit);
            var offset = Args.Int(arguments, "offset", 0, 0, int.MaxValue);

            var index = new LibraryIndex(api.Database);
            var groups = HygieneSchema.Games(arguments, index)
                .Where(g => !string.IsNullOrWhiteSpace(g.Name))
                .Select(g => new Member { Game = g, Name = NameNormalizer.Normalize(g.Name, match) })
                .Where(m => m.Name.Key.Length > 0)
                .GroupBy(m => m.Name.Key, StringComparer.Ordinal)
                .Where(g => g.Count() > 1)
                .Select(g => Describe(g.Key, g.ToList(), index))
                .ToList();

            var ordered = Order(groups, sort).ToList();
            var page = ordered.Skip(offset).Take(limit).ToList();
            var result = new JObject { ["duplicate_games"] = groups.Sum(g => g.Members.Count) };
            HygieneSchema.Page(result, ordered.Count, offset, page.Count);
            result["groups"] = new JArray(page.Select(g => ToJson(g, index)));
            return result;
        }

        private static Group Describe(string key, List<Member> members, LibraryIndex index)
        {
            var why = new List<string>();
            if (members.Select(m => m.Game.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
            {
                why.Add("same_name");
            }
            else
            {
                // A rule explains the match only where it removed something different from different games: two
                // "X GOTY (PC)" and one "X GOTY" matched because of the platform tag, not the edition.
                foreach (var rule in NameNormalizer.Rules)
                {
                    if (members.Select(m => m.Name.Removed.TryGetValue(rule, out var text) ? text : "").Distinct().Count() > 1)
                    {
                        why.Add(rule);
                    }
                }

                if (members.Select(m => m.Name.Reduced).Distinct(StringComparer.Ordinal).Count() > 1 || why.Count == 0)
                {
                    why.Insert(0, "spelling");
                }
            }

            // A year either way is common between platforms and regions; more is a different game or a remake. A year
            // in brackets counts as a release year: stores add it to tell a reboot from the original ("Prey (2017)").
            var years = members.SelectMany(m => new[] { m.Game.ReleaseDate?.Year, m.Name.Year }).Where(y => y != null).Select(y => y.Value).ToList();
            var yearsDiffer = years.Count > 1 && years.Max() - years.Min() > 1;
            var yearsMatch = members.All(m => m.Game.ReleaseDate != null) && !yearsDiffer;
            var yearUnconfirmed = why.Contains("year_in_name") && members.Any(m => m.Game.ReleaseDate == null && m.Name.Year == null);

            // Same name on different platforms is usually a different game (Tetris for NES and Game Boy).
            var platformSets = members.Select(m => new HashSet<string>(index.Names(ValueField.Platforms, m.Game), StringComparer.OrdinalIgnoreCase)).ToList();
            var platformsDiffer = platformSets.All(s => s.Count > 0) &&
                platformSets.Any(a => platformSets.Any(b => !a.Overlaps(b)));
            if (platformsDiffer)
            {
                why.Add("platforms_differ");
            }
            if (yearsDiffer)
            {
                why.Add("release_years_differ");
            }
            else if (yearsMatch)
            {
                why.Add("release_years_match");
            }

            string confidence;
            if (yearsDiffer || yearUnconfirmed || platformsDiffer || why.Contains("remaster"))
            {
                confidence = "low";
            }
            else if (why.Where(w => !w.StartsWith("release_years")).All(strongReasons.Contains) || (yearsMatch && !why.Contains("platform_name")))
            {
                confidence = "high";
            }
            else
            {
                confidence = "medium";
            }

            return new Group
            {
                Key = key,
                Members = members
                    .OrderByDescending(m => m.Game.Playtime)
                    .ThenByDescending(m => m.Game.LastActivity ?? DateTime.MinValue)
                    .ThenBy(m => m.Game.Id)
                    .ToList(),
                Why = why,
                Confidence = confidence,
                Played = members.Count(m => m.Game.Playtime > 0),
                Playtime = members.Aggregate(0UL, (sum, m) => sum + m.Game.Playtime)
            };
        }

        private static IEnumerable<Group> Order(List<Group> groups, string sort)
        {
            IOrderedEnumerable<Group> ordered;
            switch (sort)
            {
                case "name":
                    ordered = groups.OrderBy(g => g.Key, StringComparer.Ordinal);
                    break;
                case "playtime":
                    ordered = groups.OrderByDescending(g => g.Played).ThenByDescending(g => g.Playtime);
                    break;
                default:
                    ordered = groups.OrderBy(g => Array.IndexOf(confidences, g.Confidence))
                        .ThenByDescending(g => g.Played)
                        .ThenByDescending(g => g.Playtime);
                    break;
            }

            return ordered.ThenBy(g => g.Key, StringComparer.Ordinal);
        }

        private static JObject ToJson(Group group, LibraryIndex index)
        {
            var json = new JObject
            {
                ["confidence"] = group.Confidence,
                ["why"] = new JArray(group.Why),
                ["games"] = new JArray(group.Members.Take(MaxGamesPerGroup).Select(m => Row(index, m.Game)))
            };
            if (group.Members.Count > MaxGamesPerGroup)
            {
                json["games_total"] = group.Members.Count;
            }

            return json;
        }

        private static JObject Row(LibraryIndex index, Game game)
        {
            var row = index.Row(game, null);
            foreach (var name in row.Properties().Select(p => p.Name).Where(n => !rowFields.Contains(n)).ToList())
            {
                row.Remove(name);
            }

            return row;
        }
    }

    /// <summary>Games missing metadata, with counts per field, for update_game_metadata and set_game_image to fill in.</summary>
    public class FindMetadataGapsTool : IMcpTool
    {
        public const int MaxLimit = 200;
        public const string NoSource = "(none)";

        private static readonly string[] imageFields = { "cover", "background", "icon" };

        public static readonly string[] DefaultFields =
            { "cover", "background", "icon", "description", "genres", "release_date", "developers", "publishers" };

        public static readonly string[] AllFields = DefaultFields
            .Concat(new[] { "platforms", "features", "series", "age_ratings", "links", "critic_score", "community_score" })
            .ToArray();

        private static readonly string[] sorts = { "most_missing", "name", "added" };

        private static readonly JObject schema = HygieneSchema.Paging(new JObject
        {
            ["filter"] = HygieneSchema.Filter,
            ["fields"] = new JObject
            {
                ["type"] = "array",
                ["items"] = new JObject { ["type"] = "string", ["enum"] = new JArray(AllFields) },
                ["description"] = $"Fields to check (default {string.Join(", ", DefaultFields)})."
            },
            ["check_files"] = HygieneSchema.Prop("boolean",
                "Also report images whose file is gone from disk as 'broken' (reads the disk; slower, narrow with filter on big libraries)."),
            ["sort"] = HygieneSchema.Enum(sorts, "most_missing (default), name, or added (newest first).")
        }, 50, MaxLimit);

        private readonly IPlayniteAPI api;

        public FindMetadataGapsTool(IPlayniteAPI api)
        {
            this.api = api;
        }

        public string Name => "find_metadata_gaps";

        public string Description =>
            "Find games with missing metadata, to fill in with update_game_metadata and set_game_image. Returns counts of missing " +
            "fields overall and per source, and a page of games with the fields each lacks. An image is missing when unset; " +
            "web URLs are not checked.";

        public JObject InputSchema => schema;

        private class Gaps
        {
            public Game Game;
            public string Source;
            public List<string> Missing;
            public List<string> Broken;
        }

        public object Execute(JObject arguments)
        {
            var fields = Args.StringList(arguments, "fields")?.Distinct().ToList() ?? DefaultFields.ToList();
            var unknown = fields.Where(f => !AllFields.Contains(f)).ToList();
            if (unknown.Count > 0)
            {
                throw new McpToolException($"Unknown field(s): {string.Join(", ", unknown)}. Valid: {string.Join(", ", AllFields)}.");
            }

            fields = AllFields.Where(fields.Contains).ToList();
            var checkFiles = Args.Bool(arguments, "check_files") ?? false;
            var sort = Args.Enum(arguments, "sort", sorts, "most_missing");
            var limit = Args.Int(arguments, "limit", 50, 1, MaxLimit);
            var offset = Args.Int(arguments, "offset", 0, 0, int.MaxValue);

            var index = new LibraryIndex(api.Database);
            var games = HygieneSchema.Games(arguments, index);
            var all = games.Select(g => new Gaps
            {
                Game = g,
                Source = index.Name(ValueField.Sources, g) ?? NoSource,
                Missing = fields.Where(f => IsMissing(index, g, f)).ToList(),
                Broken = checkFiles
                    ? fields.Where(f => imageFields.Contains(f) && IsBroken(index.Database, Image(g, f))).ToList()
                    : new List<string>()
            }).ToList();

            var result = new JObject
            {
                ["games_checked"] = all.Count,
                ["missing"] = Counts(all, g => g.Missing, fields, true)
            };
            if (checkFiles)
            {
                result["broken"] = Counts(all, g => g.Broken, fields.Where(imageFields.Contains), true);
            }

            result["by_source"] = new JArray(all
                .GroupBy(g => g.Source)
                .OrderByDescending(s => s.Count())
                .ThenBy(s => s.Key, StringComparer.OrdinalIgnoreCase)
                .Select(s =>
                {
                    var row = new JObject { ["source"] = s.Key, ["games"] = s.Count() };
                    AddIfAny(row, "missing", Counts(s, g => g.Missing, fields, false));
                    if (checkFiles)
                    {
                        AddIfAny(row, "broken", Counts(s, g => g.Broken, fields, false));
                    }

                    return row;
                }));

            var withGaps = Order(all.Where(g => g.Missing.Count > 0 || g.Broken.Count > 0), sort).ToList();
            var page = withGaps.Skip(offset).Take(limit).ToList();
            HygieneSchema.Page(result, withGaps.Count, offset, page.Count);
            result["games"] = new JArray(page.Select(g =>
            {
                var row = new JObject { ["id"] = g.Game.Id.ToString(), ["name"] = g.Game.Name };
                LibraryIndex.AddIfSet(row, "source", g.Source == NoSource ? null : g.Source);
                LibraryIndex.AddIfSet(row, "missing", g.Missing);
                LibraryIndex.AddIfSet(row, "broken", g.Broken);
                return row;
            }));
            return result;
        }

        private static IEnumerable<Gaps> Order(IEnumerable<Gaps> games, string sort)
        {
            IOrderedEnumerable<Gaps> ordered;
            switch (sort)
            {
                case "name":
                    ordered = games.OrderBy(g => g.Game.Name ?? "", StringComparer.CurrentCultureIgnoreCase);
                    break;
                case "added":
                    ordered = games.OrderByDescending(g => g.Game.Added ?? DateTime.MinValue);
                    break;
                default:
                    ordered = games.OrderByDescending(g => g.Missing.Count + g.Broken.Count);
                    break;
            }

            return ordered.ThenBy(g => g.Game.Name ?? "", StringComparer.CurrentCultureIgnoreCase).ThenBy(g => g.Game.Id);
        }

        private static JObject Counts(IEnumerable<Gaps> games, Func<Gaps, List<string>> select, IEnumerable<string> fields, bool keepZero)
        {
            var counts = new JObject();
            foreach (var field in fields)
            {
                var count = games.Count(g => select(g).Contains(field));
                if (count > 0 || keepZero)
                {
                    counts[field] = count;
                }
            }

            return counts;
        }

        private static void AddIfAny(JObject row, string key, JObject counts)
        {
            if (counts.Count > 0)
            {
                row[key] = counts;
            }
        }

        private static string Image(Game game, string field)
        {
            switch (field)
            {
                case "cover": return game.CoverImage;
                case "background": return game.BackgroundImage;
                default: return game.Icon;
            }
        }

        private static bool IsMissing(LibraryIndex index, Game game, string field)
        {
            switch (field)
            {
                case "cover":
                case "background":
                case "icon":
                    return string.IsNullOrWhiteSpace(Image(game, field));
                // Markup without text (<p></p>, <br>) shows as an empty description too.
                case "description": return !HasText(game.Description);
                case "release_date": return game.ReleaseDate == null;
                case "critic_score": return game.CriticScore == null;
                case "community_score": return game.CommunityScore == null;
                case "links": return !(game.Links?.Any(l => !string.IsNullOrWhiteSpace(l?.Url)) ?? false);
                case "genres": return index.Names(ValueField.Genres, game).Count == 0;
                case "developers": return index.Names(ValueField.Developers, game).Count == 0;
                case "publishers": return index.Names(ValueField.Publishers, game).Count == 0;
                case "platforms": return index.Names(ValueField.Platforms, game).Count == 0;
                case "features": return index.Names(ValueField.Features, game).Count == 0;
                case "series": return index.Names(ValueField.Series, game).Count == 0;
                case "age_ratings": return index.Names(ValueField.AgeRatings, game).Count == 0;
                default: throw new ArgumentOutOfRangeException(nameof(field), field, null);
            }
        }

        /// <summary>
        /// Whether a description shows any text. Most do in their first tags, so a scan for a letter or digit outside
        /// tags and entities answers quickly; only text-less markup goes through the full HTML conversion.
        /// </summary>
        public static bool HasText(string html)
        {
            if (string.IsNullOrWhiteSpace(html))
            {
                return false;
            }

            var inTag = false;
            var inEntity = false;
            foreach (var c in html)
            {
                if (inTag)
                {
                    inTag = c != '>';
                }
                else if (inEntity)
                {
                    inEntity = c != ';' && !char.IsWhiteSpace(c) && c != '<';
                    inTag = c == '<';
                }
                else if (c == '<')
                {
                    inTag = true;
                }
                else if (c == '&')
                {
                    inEntity = true;
                }
                else if (char.IsLetterOrDigit(c))
                {
                    return true;
                }
            }

            return !string.IsNullOrWhiteSpace(HtmlText.ToPlainText(html));
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<char, bool> networkDrives =
            new System.Collections.Concurrent.ConcurrentDictionary<char, bool>();

        /// <summary>Mapped network drives, which can block like a share when the server is away.</summary>
        private static bool OnNetworkDrive(string path)
        {
            if (path.Length < 2 || path[1] != ':' || !char.IsLetter(path[0]))
            {
                return false;
            }

            return networkDrives.GetOrAdd(char.ToUpperInvariant(path[0]), letter =>
            {
                try
                {
                    return new DriveInfo(letter.ToString()).DriveType == DriveType.Network;
                }
                catch (Exception)
                {
                    return false;
                }
            });
        }

        /// <summary>
        /// Whether a set image points at a file that does not exist. Like Playnite's ImageSourceManager: web URLs and
        /// built-in resources are not files, a full path is used as it is, anything else is relative to the database's
        /// files folder. Network paths are not checked, as an unreachable share can block for a long time.
        /// </summary>
        public static bool IsBroken(IGameDatabaseAPI db, string image)
        {
            if (string.IsNullOrWhiteSpace(image))
            {
                return false;
            }

            image = image.Trim();
            if (image.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || image.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                image.StartsWith("resources:", StringComparison.Ordinal) || image.StartsWith("pack://", StringComparison.Ordinal) ||
                image.StartsWith(@"\\", StringComparison.Ordinal) || image.StartsWith("//", StringComparison.Ordinal))
            {
                return false;
            }

            try
            {
                if (OnNetworkDrive(image))
                {
                    return false;
                }

                if (File.Exists(image))
                {
                    return false;
                }

                var full = db.GetFullFilePath(image);
                if (string.IsNullOrEmpty(full) || full.StartsWith(@"\\", StringComparison.Ordinal) || OnNetworkDrive(full))
                {
                    return false;
                }

                return !File.Exists(full);
            }
            catch (Exception e) when (e is ArgumentException || e is NotSupportedException || e is PathTooLongException)
            {
                // Playnite cannot load such a path either.
                return true;
            }
        }
    }
}
