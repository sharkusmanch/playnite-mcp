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

        /// <summary>Tool-specific argument properties (besides 'ids'), all required.</summary>
        protected abstract JObject Properties { get; }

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
                ["tool"] = Name
            };
            entry.Merge(details);
            return entry;
        }

        /// <summary>The value this tool changes, as recorded in the change journal.</summary>
        protected abstract JToken ValueOf(Game game);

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
                            ["description"] = $"Ids of the games to change (from search_games), up to {MaxIds}."
                        }
                    };
                    properties.Merge(Properties);

                    schema = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = properties,
                        ["required"] = new JArray(properties.Properties().Select(p => p.Name))
                    };
                }

                return schema;
            }
        }

        public object Execute(JObject arguments)
        {
            var ids = Args.StringList(arguments, "ids") ?? throw new McpToolException("'ids' is required.");
            if (ids.Count > MaxIds)
            {
                throw new McpToolException($"At most {MaxIds} ids per call.");
            }

            JObject result = null;
            Exception error = null;
            Api.MainView.UIDispatcher.Invoke(() =>
            {
                try
                {
                    result = Apply(arguments, ids);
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

        private JObject Apply(JObject arguments, List<string> ids)
        {
            // Checked on the UI thread, where the plugin also closes the gate.
            if (!gate.IsOpen)
            {
                throw new McpToolException(GateClosedMessage);
            }

            PlannedExtraChanges = 0;
            var change = Prepare(arguments, new LibraryIndex(Api.Database));

            // Ids are compared as GUIDs, so the same game written in another case or format is changed once.
            var games = new List<Game>();
            var seen = new HashSet<Guid>();
            var notFound = new JArray();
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
                    journal.Add(JournalEntry(new JObject
                    {
                        ["id"] = game.Id.ToString(),
                        ["name"] = game.Name,
                        ["before"] = before,
                        ["after"] = ValueOf(game)
                    }));
                }

                extra = Finished(updated.Count, journal);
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

            var result = new JObject { ["updated"] = updated };
            if (unchanged.Count > 0)
            {
                result["unchanged"] = unchanged;
            }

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
                result["warning"] = "The changes were saved, but Playnite reported an error afterwards (see its extensions.log): " +
                    afterSave.Message + " Do not repeat this call.";
            }

            return result;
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
