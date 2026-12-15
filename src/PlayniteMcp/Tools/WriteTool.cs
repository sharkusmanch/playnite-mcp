using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.ExceptionServices;
using Newtonsoft.Json.Linq;
using Playnite.SDK;
using Playnite.SDK.Models;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tools
{
    /// <summary>
    /// Base for tools that modify games. Validation and changes run on Playnite's UI thread
    /// inside one buffered update, so the UI refreshes once per call.
    /// </summary>
    public abstract class WriteTool : IMcpWriteTool
    {
        public const int MaxIds = 200;

        public const string GateClosedMessage =
            "The Playnite MCP server was restarted (its settings were saved) before this change could run. " +
            "No changes were made; check whether modifications are still allowed and try again.";

        private static readonly ILogger logger = LogManager.GetLogger();

        protected readonly IPlayniteAPI Api;
        private readonly WriteGate gate;
        private JObject schema;

        protected WriteTool(IPlayniteAPI api, WriteGate gate = null)
        {
            Api = api;
            this.gate = gate ?? WriteGate.Unrestricted();
        }

        public abstract string Name { get; }
        public abstract string Description { get; }

        /// <summary>Tool-specific argument properties (besides 'ids').</summary>
        protected abstract JObject Properties { get; }

        /// <summary>Which of <see cref="Properties"/> are required; all of them unless a tool says otherwise.</summary>
        protected virtual IEnumerable<string> RequiredProperties => Properties.Properties().Select(p => p.Name);

        /// <summary>Most game ids one call may change.</summary>
        protected virtual int MaxIdsPerCall => MaxIds;

        /// <summary>
        /// Runs on the request thread before anything is checked on the UI thread, for slow work such as downloading a
        /// file. What it returns is available as <see cref="Preloaded"/> during the call and is passed to
        /// <see cref="ReleasePreload"/> afterwards, even if the call fails.
        /// </summary>
        protected virtual object Preload(JObject args) => null;

        protected virtual void ReleasePreload(object preloaded) { }

        /// <summary>The value <see cref="Preload"/> returned for the current call. Only valid on the UI thread during a call.</summary>
        protected object Preloaded { get; private set; }

        /// <summary>Where copies of files are kept before a change replaces or deletes them; null when not configured.</summary>
        protected string BackupDirectory => gate.BackupDirectory;

        private class CreatedItem
        {
            public string Kind;
            public Guid Id;
            public string Name;
            public Action Remove;
        }

        // Per-call state; calls never overlap because they all run on Playnite's UI thread.
        private List<CreatedItem> createdItems = new List<CreatedItem>();

        // Links the journal entries of one call, so a bulk change can be found and undone as a whole.
        private string callId;

        /// <summary>
        /// Finds a value (tag, genre, company, ...) by name, case-insensitively, or creates it. Created values count as
        /// changes, are journalled, and are removed again if no game could be saved. Count planned creations in
        /// <see cref="PlannedExtraChanges"/>.
        /// </summary>
        protected Guid GetOrCreate<T>(IItemCollection<T> items, string kind, string name) where T : DatabaseObject
        {
            // An exact match wins over one differing only in case, so names from the journal map back to the same value.
            var existing = items.FirstOrDefault(i => string.Equals(i.Name, name, StringComparison.Ordinal))
                ?? items.FirstOrDefault(i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                return existing.Id;
            }

            var item = items.Add(name, (i, n) => string.Equals(i.Name, n, StringComparison.OrdinalIgnoreCase));
            createdItems.Add(new CreatedItem { Kind = kind, Id = item.Id, Name = item.Name, Remove = () => items.Remove(item.Id) });
            return item.Id;
        }

        /// <summary>Names from the request that don't exist in a collection yet.</summary>
        protected static int CountMissing<T>(IItemCollection<T> items, IEnumerable<string> names) where T : DatabaseObject
        {
            var existing = new HashSet<string>(LibraryIndex.Snapshot(items).Select(i => i.Name).Where(n => n != null), StringComparer.OrdinalIgnoreCase);
            return names.Distinct(StringComparer.OrdinalIgnoreCase).Count(n => !existing.Contains(n));
        }

        private int FinishCreated(List<Game> saved, List<JObject> journal)
        {
            var items = createdItems;
            createdItems = new List<CreatedItem>();
            if (items.Count == 0)
            {
                return 0;
            }

            // A value created for games that then failed to save is not left behind with no game using it.
            var used = new HashSet<Guid>(saved.SelectMany(ReferencedIds));
            foreach (var item in items.Where(i => !used.Contains(i.Id)))
            {
                item.Remove();
            }

            var kept = items.Where(i => used.Contains(i.Id)).ToList();
            journal.AddRange(kept.Select(i => JournalEntry(new JObject
            {
                ["created_" + i.Kind] = new JObject { ["id"] = i.Id.ToString(), ["name"] = i.Name }
            })));
            return kept.Count;
        }

        private static IEnumerable<Guid> ReferencedIds(Game game) =>
            new[]
            {
                game.TagIds, game.GenreIds, game.DeveloperIds, game.PublisherIds, game.CategoryIds, game.FeatureIds,
                game.SeriesIds, game.PlatformIds, game.AgeRatingIds, game.RegionIds
            }.Where(ids => ids != null).SelectMany(ids => ids);

        /// <summary>
        /// Validates the arguments and returns the change to apply to one game,
        /// which returns false when the game already had the requested value.
        /// It is only called for games that exist, so it may create what the change needs (such as tags) lazily.
        /// </summary>
        protected abstract Func<Game, bool> Prepare(JObject args, LibraryIndex index);

        /// <summary>
        /// Changes besides game updates that this call may make (such as creating tags), counted against the hourly
        /// limit before anything changes. Set by <see cref="Prepare"/>; reset for every call. Calls never overlap: they
        /// all run on Playnite's UI thread.
        /// </summary>
        protected int PlannedExtraChanges { get; set; }

        /// <summary>
        /// Called on the UI thread after all games were processed, still inside the buffered update, with the number of
        /// games actually changed. May add journal entries; returns the extra changes made, to charge to the hourly limit.
        /// </summary>
        protected virtual int Finished(int updatedCount, List<JObject> journal) => 0;

        protected JObject JournalEntry(JObject details)
        {
            var entry = new JObject
            {
                ["time"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                ["tool"] = Name,
                ["call"] = callId
            };
            entry.Merge(details);
            return entry;
        }

        /// <summary>The value this tool changes, as recorded in the change journal.</summary>
        protected abstract JToken ValueOf(Game game);

        /// <summary>Most games a filter may select in one call.</summary>
        public const int MaxFilterMatches = 5000;

        /// <summary>Longer lists of updated, unchanged or failed games are cut to <see cref="ListedWhenCut"/> entries.</summary>
        public const int MaxListedGames = 20;

        public const int ListedWhenCut = 10;

        /// <summary>Whether games can be chosen with 'filter' instead of 'ids'.</summary>
        protected virtual bool SupportsFilter => MaxIdsPerCall > 1;

        /// <summary>The game ids a call names, or null if it names none. Tools with other ways to name games override it.</summary>
        protected virtual List<string> TargetIds(JObject args) => Args.StringList(args, "ids");

        /// <summary>Whether the current call selects games by filter, so it may change many games. Valid during Prepare.</summary>
        protected bool TargetsFilter { get; private set; }

        public JObject InputSchema
        {
            get
            {
                if (schema == null)
                {
                    var properties = new JObject
                    {
                        ["ids"] = new JObject
                        {
                            ["type"] = "array",
                            ["items"] = new JObject { ["type"] = "string" },
                            ["description"] = MaxIdsPerCall == 1
                                ? "Id of the game to change (from search_games), as a one-element array."
                                : $"Ids of the games to change (from search_games), up to {MaxIdsPerCall}."
                        }
                    };

                    if (SupportsFilter)
                    {
                        properties["filter"] = new JObject
                        {
                            ["type"] = "object",
                            ["description"] = "Instead of ids: search_games filters, e.g. {\"sources\":[\"Steam\"]}. Needs selection."
                        };
                        properties["selection"] = new JObject
                        {
                            ["type"] = "string",
                            ["description"] = "With filter: 'selection' from search_games with the same filters."
                        };
                    }

                    properties.Merge(Properties);

                    schema = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = properties,
                        ["required"] = new JArray((SupportsFilter ? Enumerable.Empty<string>() : new[] { "ids" }).Concat(RequiredProperties))
                    };
                }

                return schema;
            }
        }

        public object Execute(JObject arguments)
        {
            var ids = TargetIds(arguments);
            var filterToken = arguments["filter"];
            if (filterToken != null && filterToken.Type == JTokenType.Null)
            {
                filterToken = null;
            }

            JObject filter = null;
            string selection = null;
            if (filterToken == null && arguments["selection"] != null && arguments["selection"].Type != JTokenType.Null)
            {
                throw new McpToolException("'selection' only goes with 'filter'.");
            }

            if (filterToken != null)
            {
                if (!SupportsFilter)
                {
                    throw new McpToolException("This tool does not take 'filter'; give 'ids'.");
                }

                if (ids != null)
                {
                    throw new McpToolException("Give either 'ids' or 'filter', not both.");
                }

                filter = GameFilter.Validate(filterToken);
                selection = Args.String(arguments, "selection") ?? throw new McpToolException(
                    "'selection' is required with 'filter': run search_games with the same filters, check the games, and pass its 'selection'.");
            }
            else if (ids == null)
            {
                throw new McpToolException(SupportsFilter ? "Give 'ids' or 'filter' to choose the games." : "'ids' is required.");
            }
            else if (ids.Count > MaxIdsPerCall)
            {
                throw new McpToolException(MaxIdsPerCall == 1 ? "This tool changes one game per call." : $"At most {MaxIdsPerCall} ids per call.");
            }

            // Checked again on the UI thread; this only keeps slow preparation (downloads) from running when no change
            // could be made anyway.
            if (!gate.IsOpen)
            {
                throw new McpToolException(GateClosedMessage);
            }

            if (gate.Budget.Remaining <= 0)
            {
                throw new McpToolException(
                    $"No more changes are allowed in the next hour (limit {gate.Budget.MaxChangesPerHour} per hour, set in the Playnite MCP Server settings). No changes were made.");
            }

            JObject result = null;
            Exception error = null;
            var preloaded = Preload(arguments);
            try
            {
                Api.MainView.UIDispatcher.Invoke(() =>
                {
                    try
                    {
                        Preloaded = preloaded;
                        result = Apply(arguments, ids, filter, selection);
                    }
                    catch (Exception e)
                    {
                        error = e;
                    }
                    finally
                    {
                        Preloaded = null;
                        TargetsFilter = false;
                        createdItems = new List<CreatedItem>();
                    }
                });
            }
            finally
            {
                ReleasePreload(preloaded);
            }

            if (error != null)
            {
                ExceptionDispatchInfo.Capture(error).Throw();
            }

            return result;
        }

        private JObject Apply(JObject arguments, List<string> ids, JObject filter, string selection)
        {
            // Checked on the UI thread, where the plugin also closes the gate.
            if (!gate.IsOpen)
            {
                throw new McpToolException(GateClosedMessage);
            }

            PlannedExtraChanges = 0;
            createdItems = new List<CreatedItem>();
            TargetsFilter = filter != null;
            callId = Guid.NewGuid().ToString("N").Substring(0, 12);
            var index = new LibraryIndex(Api.Database);
            var change = Prepare(arguments, index);

            var games = new List<Game>();
            var notFound = new JArray();
            if (filter != null)
            {
                // Values are created lazily by the change, so refusing here leaves nothing behind.
                var predicate = GameFilter.Build(filter, index, out var preset);
                games = index.Games.Where(predicate).ToList();
                if (games.Count > MaxFilterMatches)
                {
                    throw new McpToolException($"The filter matches more than {MaxFilterMatches} games. Narrow it down; nothing was changed.");
                }

                // A filter whose conditions exclude nothing ({"min_playtime_hours": 0}) is almost always a mistake.
                var hiddenOnly = Args.Bool(filter, "hidden") ?? preset?.Settings?.Hidden ?? false;
                if (games.Count > 0 && games.Count == index.Games.Count(g => g.Hidden == hiddenOnly))
                {
                    throw new McpToolException(
                        $"The filter matches every {(hiddenOnly ? "hidden" : "visible")} game in the library. Add a condition that narrows it; nothing was changed.");
                }

                // The count alone is not enough: a library update can swap one game for another.
                if (!string.Equals(GameFilter.Selection(games), selection, StringComparison.OrdinalIgnoreCase))
                {
                    throw new McpToolException(
                        "The games matching the filter are not the ones in this selection: the library has changed, or the " +
                        "filter differs from the search. Nothing was changed. Run search_games with the same filters again, check the games, and use its new 'selection'.");
                }
            }
            else
            {
                // Ids are compared as GUIDs, so the same game written in another case or format is changed once.
                var seen = new HashSet<Guid>();
                foreach (var id in ids)
                {
                    var game = Guid.TryParse(id, out var guid) ? Api.Database.Games.Get(guid) : null;
                    if (game == null)
                    {
                        notFound.Add(id);
                    }
                    else if (seen.Add(game.Id))
                    {
                        games.Add(game);
                    }
                }
            }
            var budget = gate.Budget;
            var remaining = budget.Remaining;
            var planned = games.Count + (games.Count > 0 ? PlannedExtraChanges : 0);
            if (planned > remaining)
            {
                throw new McpToolException(
                    $"This call could make up to {planned} changes, but only {remaining} more changes are allowed in the " +
                    $"next hour (limit {budget.MaxChangesPerHour} per hour, set in the Playnite MCP Server settings). No changes were made.");
            }

            var updated = new JArray();
            var unchanged = new JArray();
            var failed = new JArray();
            var journal = new List<JObject>();
            var saved = new List<Game>();
            Exception afterSave = null;
            var extra = 0;
            var buffer = Api.Database.BufferedUpdate();
            try
            {
                foreach (var game in games)
                {
                    var original = game.GetCopy();
                    var before = ValueOf(game);
                    try
                    {
                        if (!change(game))
                        {
                            unchanged.Add(Summary(game));
                            continue;
                        }

                        Api.Database.Games.Update(game);
                    }
                    catch (Exception e)
                    {
                        // Undo the change on the live object, so the library shows what is actually saved and a
                        // retry is not reported as unchanged.
                        original.CopyDiffTo(game);
                        logger.Error(e, $"MCP {Name} could not change game {game.Id}.");
                        var summary = Summary(game);
                        summary["error"] = e.Message;
                        failed.Add(summary);
                        continue;
                    }

                    updated.Add(Summary(game));
                    saved.Add(game);
                    journal.Add(JournalEntry(new JObject
                    {
                        ["id"] = game.Id.ToString(),
                        ["name"] = game.Name,
                        ["before"] = before,
                        ["after"] = ValueOf(game)
                    }));
                }

                extra = FinishCreated(saved, journal) + Finished(updated.Count, journal);
            }
            finally
            {
                try
                {
                    // Playnite raises the buffered ItemUpdated events here, and another add-on's handler may throw.
                    // The games are saved by then, so this must not skip the budget and journal or turn the call into
                    // an error that an agent would retry (appending a note twice).
                    buffer.Dispose();
                }
                catch (Exception e)
                {
                    afterSave = e;
                    logger.Error(e, $"MCP {Name}: error after the changes were saved.");
                }
            }

            budget.Record(updated.Count + extra);
            gate.Journal(journal);
            logger.Info($"MCP {Name}: {updated.Count} updated, {unchanged.Count} unchanged, {failed.Count} failed, {notFound.Count} not found.");

            var result = new JObject();
            var shortened = AddList(result, "updated", updated, always: true) | AddList(result, "unchanged", unchanged, always: false) |
                AddList(result, "failed", failed, always: false);
            if (shortened)
            {
                result["note"] = $"Lists of more than {MaxListedGames} games show their first {ListedWhenCut}; '..._count' has the full number. " +
                    "Every game is recorded in the Playnite MCP change journal.";
            }

            if (notFound.Count > 0)
            {
                result["not_found"] = notFound;
            }

            if (afterSave != null)
            {
                result["warning"] = "The changes were saved, but Playnite reported an error afterwards (see its extensions.log): " +
                    afterSave.Message + " Do not repeat this call.";
            }

            return result;
        }

        private static bool AddList(JObject result, string key, JArray games, bool always)
        {
            if (games.Count > MaxListedGames)
            {
                result[key] = new JArray(games.Take(ListedWhenCut));
                result[key + "_count"] = games.Count;
                return true;
            }

            if (always || games.Count > 0)
            {
                result[key] = games;
            }

            return false;
        }
        private static JObject Summary(Game game)
        {
            return new JObject { ["id"] = game.Id.ToString(), ["name"] = game.Name };
        }

        protected static JObject Prop(string type, string description)
        {
            return new JObject { ["type"] = type, ["description"] = description };
        }

        protected static JObject StringArrayProp(string description)
        {
            return new JObject
            {
                ["type"] = "array",
                ["items"] = new JObject { ["type"] = "string" },
                ["description"] = description
            };
        }

        protected static JToken Ids(IEnumerable<Guid> ids) => new JArray((ids ?? Enumerable.Empty<Guid>()).Select(id => id.ToString()));
    }
}
