using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Playnite.SDK;
using Playnite.SDK.Models;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tools
{
    public class SetCompletionStatusTool : WriteTool
    {
        public SetCompletionStatusTool(IPlayniteAPI api, WriteGate gate = null) : base(api, gate) { }

        protected override JToken ValueOf(Game game) => (JToken)(game.CompletionStatusId == Guid.Empty ? null : game.CompletionStatusId.ToString());

        public override string Name => "set_completion_status";

        public override string Description =>
            "Set the completion status of games (e.g. Playing, Beaten, Completed, Abandoned). " +
            "Use list_values with field 'completion_statuses' for valid names.";

        protected override JObject Properties => new JObject
        {
            ["status"] = Prop("string", "Completion status name (case-insensitive).")
        };

        protected override Func<Game, bool> Prepare(JObject args, LibraryIndex index)
        {
            var name = Args.String(args, "status") ?? throw new McpToolException("'status' is required.");
            var statusId = index.Resolve(ValueField.CompletionStatuses, new[] { name }).First();

            return game =>
            {
                if (game.CompletionStatusId == statusId)
                {
                    return false;
                }

                game.CompletionStatusId = statusId;
                return true;
            };
        }
    }

    public class AddTagsTool : WriteTool
    {
        public const int MaxTags = 20;
        public const int MaxTagLength = 100;

        // Per-call state; calls never overlap because they all run on Playnite's UI thread.
        private List<Tag> created;

        public AddTagsTool(IPlayniteAPI api, WriteGate gate = null) : base(api, gate) { }

        protected override JToken ValueOf(Game game) => Ids(game.TagIds);

        public override string Name => "add_tags";

        public override string Description =>
            $"Add up to {MaxTags} tags to games. Tags that don't exist yet are created (matching existing tags case-insensitively).";

        protected override JObject Properties => new JObject
        {
            ["tags"] = StringArrayProp($"Tag names to add, up to {MaxTags}, each at most {MaxTagLength} characters.")
        };

        protected override Func<Game, bool> Prepare(JObject args, LibraryIndex index)
        {
            var names = Args.StringList(args, "tags") ?? throw new McpToolException("'tags' is required.");
            names = names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (names.Count > MaxTags)
            {
                throw new McpToolException($"At most {MaxTags} tags per call.");
            }

            if (names.Any(n => n.Length > MaxTagLength))
            {
                throw new McpToolException($"Tag names can be at most {MaxTagLength} characters.");
            }

            var existing = new HashSet<string>(index.NameMap(ValueField.Tags).Values.Where(v => v != null), StringComparer.OrdinalIgnoreCase);
            PlannedExtraChanges = names.Count(n => !existing.Contains(n));
            created = new List<Tag>();

            // Tags are created on first use, and removed again in Finished if no game ended up with them.
            List<Guid> tagIds = null;
            return game =>
            {
                if (tagIds == null)
                {
                    tagIds = new List<Guid>();
                    foreach (var name in names)
                    {
                        var isNew = !existing.Contains(name);
                        var tag = Api.Database.Tags.Add(name, (t, n) => string.Equals(t.Name, n, StringComparison.OrdinalIgnoreCase));
                        if (isNew)
                        {
                            created.Add(tag);
                            existing.Add(name);
                        }

                        tagIds.Add(tag.Id);
                    }

                    tagIds = tagIds.Distinct().ToList();
                }

                var missing = tagIds.Where(id => game.TagIds?.Contains(id) != true).ToList();
                if (missing.Count == 0)
                {
                    return false;
                }

                game.TagIds = (game.TagIds ?? new List<Guid>()).Concat(missing).ToList();
                return true;
            };
        }

        protected override int Finished(int updatedCount, List<JObject> journal)
        {
            var tags = created;
            created = null;
            if (tags == null || tags.Count == 0)
            {
                return 0;
            }

            if (updatedCount == 0)
            {
                // Every game failed to save: don't leave tags behind that no game has.
                foreach (var tag in tags)
                {
                    Api.Database.Tags.Remove(tag.Id);
                }

                return 0;
            }

            journal.AddRange(tags.Select(t => JournalEntry(new JObject { ["created_tag"] = new JObject { ["id"] = t.Id.ToString(), ["name"] = t.Name } })));
            return tags.Count;
        }
    }

    public class RemoveTagsTool : WriteTool
    {
        public RemoveTagsTool(IPlayniteAPI api, WriteGate gate = null) : base(api, gate) { }

        protected override JToken ValueOf(Game game) => Ids(game.TagIds);

        public override string Name => "remove_tags";

        public override string Description => "Remove tags from games. The tags themselves stay in the library.";

        protected override JObject Properties => new JObject
        {
            ["tags"] = StringArrayProp("Tag names to remove (case-insensitive).")
        };

        protected override Func<Game, bool> Prepare(JObject args, LibraryIndex index)
        {
            var names = Args.StringList(args, "tags") ?? throw new McpToolException("'tags' is required.");
            var tagIds = index.Resolve(ValueField.Tags, names);

            return game =>
            {
                if (game.TagIds?.Any(tagIds.Contains) != true)
                {
                    return false;
                }

                game.TagIds = game.TagIds.Where(id => !tagIds.Contains(id)).ToList();
                return true;
            };
        }
    }

    public class SetFavoriteTool : WriteTool
    {
        public SetFavoriteTool(IPlayniteAPI api, WriteGate gate = null) : base(api, gate) { }

        protected override JToken ValueOf(Game game) => new JValue(game.Favorite);

        public override string Name => "set_favorite";

        public override string Description => "Mark games as favorites, or remove them from favorites.";

        protected override JObject Properties => new JObject
        {
            ["favorite"] = Prop("boolean", "true to mark as favorite, false to unmark.")
        };

        protected override Func<Game, bool> Prepare(JObject args, LibraryIndex index)
        {
            var favorite = Args.Bool(args, "favorite") ?? throw new McpToolException("'favorite' is required.");
            return game =>
            {
                if (game.Favorite == favorite)
                {
                    return false;
                }

                game.Favorite = favorite;
                return true;
            };
        }
    }

    public class SetHiddenTool : WriteTool
    {
        public SetHiddenTool(IPlayniteAPI api, WriteGate gate = null) : base(api, gate) { }

        protected override JToken ValueOf(Game game) => new JValue(game.Hidden);

        public override string Name => "set_hidden";

        public override string Description =>
            "Hide games from the Playnite library view, or unhide them. Hidden games are excluded from search_games unless requested.";

        protected override JObject Properties => new JObject
        {
            ["hidden"] = Prop("boolean", "true to hide, false to unhide.")
        };

        protected override Func<Game, bool> Prepare(JObject args, LibraryIndex index)
        {
            var hidden = Args.Bool(args, "hidden") ?? throw new McpToolException("'hidden' is required.");
            return game =>
            {
                if (game.Hidden == hidden)
                {
                    return false;
                }

                game.Hidden = hidden;
                return true;
            };
        }
    }

    public class SetUserScoreTool : WriteTool
    {
        public SetUserScoreTool(IPlayniteAPI api, WriteGate gate = null) : base(api, gate) { }

        protected override JToken ValueOf(Game game) => game.UserScore == null ? JValue.CreateNull() : new JValue(game.UserScore.Value);

        public override string Name => "set_user_score";

        public override string Description => "Set the user's own score for games (0-100), or clear it with null.";

        protected override JObject Properties => new JObject
        {
            ["score"] = new JObject
            {
                ["type"] = new JArray("integer", "null"),
                ["description"] = "Score from 0 to 100, or null to clear."
            }
        };

        protected override Func<Game, bool> Prepare(JObject args, LibraryIndex index)
        {
            if (args.Property("score") == null)
            {
                throw new McpToolException("'score' is required (use null to clear).");
            }

            int? score = args["score"].Type == JTokenType.Null ? (int?)null : Args.Int(args, "score", 0, 0, 100);
            return game =>
            {
                if (game.UserScore == score)
                {
                    return false;
                }

                game.UserScore = score;
                return true;
            };
        }
    }

    public class AppendNoteTool : WriteTool
    {
        private const int MaxLength = 5000;

        public AppendNoteTool(IPlayniteAPI api, WriteGate gate = null) : base(api, gate) { }

        protected override JToken ValueOf(Game game) => (JToken)game.Notes ?? JValue.CreateNull();

        public override string Name => "append_note";

        public override string Description =>
            "Append text to the notes of games, separated from existing notes by a blank line. Existing notes are kept.";

        protected override JObject Properties => new JObject
        {
            ["text"] = Prop("string", $"Text to append (max {MaxLength} characters).")
        };

        protected override Func<Game, bool> Prepare(JObject args, LibraryIndex index)
        {
            var text = Args.String(args, "text") ?? throw new McpToolException("'text' is required.");
            if (text.Length > MaxLength)
            {
                throw new McpToolException($"'text' is longer than {MaxLength} characters.");
            }

            return game =>
            {
                game.Notes = string.IsNullOrWhiteSpace(game.Notes) ? text : game.Notes.TrimEnd() + "\n\n" + text;
                return true;
            };
        }
    }
}
