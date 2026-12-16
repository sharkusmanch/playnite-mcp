using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Playnite.SDK;
using Playnite.SDK.Models;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tools
{
    /// <summary>
    /// Tools that change what Playnite shows, not the library. They are write tools because they change the user's
    /// screen, so they need "Allow modifications" and the full-access token, but they make no journaled changes.
    /// </summary>
    internal static class View
    {
        private static readonly ILogger logger = LogManager.GetLogger();

        public static bool IsFullscreen(IPlayniteAPI api) => api.ApplicationInfo?.Mode == ApplicationMode.Fullscreen;

        /// <summary>Ids of the games the library view shows now, or null if Playnite did not say.</summary>
        public static HashSet<Guid> Shown(IPlayniteAPI api)
        {
            try
            {
                var games = api.MainView.FilteredGames;
                return games == null ? null : new HashSet<Guid>(games.Where(g => g != null).Select(g => g.Id));
            }
            catch (Exception e)
            {
                logger.Warn(e, "MCP could not read Playnite's filtered games.");
                return null;
            }
        }

        /// <summary>Shows the library in desktop mode; fullscreen mode has no other view to leave (Playnite throws there).</summary>
        public static string SwitchToLibrary(IPlayniteAPI api)
        {
            if (IsFullscreen(api))
            {
                return null;
            }

            try
            {
                api.MainView.SwitchToLibraryView();
                return null;
            }
            catch (Exception e)
            {
                logger.Warn(e, "MCP could not switch Playnite to the library view.");
                return "Could not switch to the library view: " + e.Message;
            }
        }
    }

    /// <summary>
    /// Shows a filter preset in Playnite's library view. Playnite ignores applying the preset that is already active (the
    /// view model compares the preset object and returns early), so an active preset is unselected and applied again,
    /// which also shows changes save_filter_preset made to it.
    /// </summary>
    public class ApplyFilterPresetTool : IMcpWriteTool
    {
        private readonly IPlayniteAPI api;
        private readonly WriteGate gate;

        public ApplyFilterPresetTool(IPlayniteAPI api, WriteGate gate = null)
        {
            this.api = api;
            this.gate = gate ?? WriteGate.Unrestricted();
        }

        public string Name => "apply_filter_preset";

        public string Description =>
            "Show a filter preset in Playnite's library view (changes the view, not the library). It replaces the current filter, and " +
            "the sorting and grouping if the preset has them. Applying the active preset again shows edits made with save_filter_preset. " +
            "Returns the previous preset and filter (save it with save_filter_preset to restore it) and how many games the view shows.";

        public JObject InputSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["preset"] = new JObject { ["type"] = "string", ["description"] = "Preset name or id." }
            },
            ["required"] = new JArray("preset")
        };

        public object Execute(JObject arguments)
        {
            var wanted = Args.String(arguments, "preset") ?? throw new McpToolException("'preset' is required.");
            return PresetFormat.OnUiThread(api, () =>
            {
                if (!gate.IsOpen)
                {
                    throw new McpToolException(WriteTool.GateClosedMessage);
                }

                if (gate.Budget.Remaining < 1)
                {
                    throw new McpToolException(
                        $"No more changes are allowed in the next hour (limit {gate.Budget.MaxChangesPerHour} per hour, set in the Playnite MCP Server settings).");
                }

                var db = api.Database;
                var preset = PresetFormat.Find(db, wanted, "preset");
                var view = api.MainView;
                var previousId = view.GetActiveFilterPreset();
                var previous = previousId == Guid.Empty ? null : db.FilterPresets.Get(previousId);

                var result = new JObject { ["applied"] = new JObject { ["id"] = preset.Id.ToString(), ["name"] = preset.Name } };
                if (previousId != Guid.Empty)
                {
                    result["previous"] = previous == null
                        ? new JObject { ["id"] = previousId.ToString() }
                        : new JObject { ["id"] = previous.Id.ToString(), ["name"] = previous.Name };
                }

                // Editing the filter by hand unselects the preset, so the user's own filter is only kept here.
                try
                {
                    var current = view.GetCurrentFilterSettings();
                    if (current != null)
                    {
                        result["previous_filter"] = PresetFormat.ToJson(current, new LibraryIndex(db), PresetFormat.Libraries(api));
                    }
                }
                catch (Exception e)
                {
                    LogManager.GetLogger().Warn(e, "MCP could not read Playnite's current filter.");
                }

                string warning = null;
                try
                {
                    if (previousId == preset.Id)
                    {
                        // Unselecting keeps the current filter; applying the stored preset then runs Playnite's full apply.
                        view.ApplyFilterPreset((FilterPreset)null);
                        result["reapplied"] = true;
                    }

                    view.ApplyFilterPreset(preset);
                }
                catch (Exception e)
                {
                    // Playnite selects the preset before applying it, so the view may already have changed.
                    LogManager.GetLogger().Error(e, $"MCP apply_filter_preset failed for preset {preset.Id}.");
                    warning = "Playnite reported an error while applying the preset; the view may be partly changed: " + e.Message;
                }

                gate.Budget.Record(1);
                gate.Journal(new[]
                {
                    new JObject
                    {
                        ["time"] = DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
                        ["tool"] = Name,
                        ["applied"] = result["applied"],
                        ["previous"] = result["previous"],
                        ["previous_filter"] = result["previous_filter"]
                    }
                });

                warning = warning ?? View.SwitchToLibrary(api);
                var shown = View.Shown(api);
                if (shown != null)
                {
                    result["games_shown"] = shown.Count;
                }

                if (warning != null)
                {
                    result["warning"] = warning;
                }

                return result;
            });
        }
    }

    /// <summary>The games selected in Playnite's library view right now, so "the game I have selected" can be acted on.</summary>
    public class GetSelectedGamesTool : IMcpTool
    {
        public const int MaxListed = 50;

        private readonly IPlayniteAPI api;

        public GetSelectedGamesTool(IPlayniteAPI api)
        {
            this.api = api;
        }

        public string Name => "get_selected_games";

        public string Description =>
            "The games selected in Playnite on the PC right now (in fullscreen mode, the focused game), with the same fields as " +
            $"search_games, up to {MaxListed}. Use it when the user says \"this game\" or \"the selected games\" while at Playnite.";

        public JObject InputSchema => new JObject { ["type"] = "object", ["properties"] = new JObject() };

        public object Execute(JObject arguments)
        {
            return PresetFormat.OnUiThread(api, () =>
            {
                var selected = (api.MainView.SelectedGames ?? Enumerable.Empty<Game>()).Where(g => g != null).ToList();
                var index = new LibraryIndex(api.Database);
                var result = new JObject
                {
                    ["mode"] = View.IsFullscreen(api) ? "fullscreen" : "desktop",
                    ["count"] = selected.Count,
                    ["games"] = new JArray(selected.Take(MaxListed).Select(g => index.Row(g, null)))
                };

                if (selected.Count == 0)
                {
                    result["note"] = "No game is selected in Playnite.";
                }
                else if (selected.Count > MaxListed)
                {
                    result["note"] = $"Only the first {MaxListed} of {selected.Count} selected games are listed.";
                }

                return result;
            });
        }
    }

    /// <summary>
    /// Selects games in Playnite's library view. Playnite selects only games the current filter shows: it picks entries
    /// from all games, but the list only displays the filtered ones, so games hidden by the filter are reported instead.
    /// </summary>
    public class SelectGamesTool : IMcpWriteTool
    {
        public const int MaxIds = 50;

        private readonly IPlayniteAPI api;
        private readonly WriteGate gate;

        public SelectGamesTool(IPlayniteAPI api, WriteGate gate = null)
        {
            this.api = api;
            this.gate = gate ?? WriteGate.Unrestricted();
        }

        public string Name => "select_games";

        public string Description =>
            $"Select up to {MaxIds} games in Playnite's library view, e.g. to show the user what changed (changes the view, not the library). " +
            "Games the current filter hides are listed as not_shown with a reason. A view shows either hidden or visible games, never " +
            "both: hidden games only appear with a preset whose filter has hidden:true (apply_filter_preset). Fullscreen mode selects only the first game.";

        public JObject InputSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["ids"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "string" }, ["description"] = "Game ids." }
            },
            ["required"] = new JArray("ids")
        };

        public object Execute(JObject arguments)
        {
            var ids = Args.StringList(arguments, "ids") ?? throw new McpToolException("'ids' is required.");
            if (ids.Count > MaxIds)
            {
                throw new McpToolException($"At most {MaxIds} games per call.");
            }

            return PresetFormat.OnUiThread(api, () =>
            {
                if (!gate.IsOpen)
                {
                    throw new McpToolException(WriteTool.GateClosedMessage);
                }

                var games = new List<Game>();
                var notFound = new JArray();
                foreach (var id in ids)
                {
                    var game = Guid.TryParse(id, out var guid) ? api.Database.Games.Get(guid) : null;
                    if (game == null)
                    {
                        notFound.Add(id);
                    }
                    else if (games.All(g => g.Id != game.Id))
                    {
                        games.Add(game);
                    }
                }

                if (games.Count == 0)
                {
                    throw new McpToolException($"No game has the id(s) {string.Join(", ", ids)}. Nothing was selected.");
                }

                var fullscreen = View.IsFullscreen(api);
                var warning = View.SwitchToLibrary(api);
                var shown = View.Shown(api);
                // Without Playnite's list, at least keep to the hidden state the view shows.
                var showsHidden = false;
                try
                {
                    showsHidden = api.MainView.GetCurrentFilterSettings()?.Hidden == true;
                }
                catch (Exception)
                {
                }

                var visible = shown == null ? games.Where(g => g.Hidden == showsHidden).ToList() : games.Where(g => shown.Contains(g.Id)).ToList();
                var hidden = games.Except(visible).ToList();
                var selected = fullscreen ? visible.Take(1).ToList() : visible;
                if (selected.Count > 0)
                {
                    if (fullscreen)
                    {
                        // Playnite's fullscreen API has no multi-select: SelectGames throws there.
                        api.MainView.SelectGame(selected[0].Id);
                    }
                    else
                    {
                        api.MainView.SelectGames(selected.Select(g => g.Id).ToList());
                    }
                }

                var result = new JObject { ["selected"] = selected.Count };
                if (fullscreen)
                {
                    result["mode"] = "fullscreen";
                    if (visible.Count > 1)
                    {
                        result["note"] = $"Fullscreen mode selects one game; selected '{selected[0].Name}'.";
                    }
                }

                if (hidden.Count > 0)
                {
                    result["not_shown"] = new JArray(hidden.Select(g => new JObject
                    {
                        ["id"] = g.Id.ToString(),
                        ["name"] = g.Name,
                        ["reason"] = g.Hidden != showsHidden ? (g.Hidden ? "hidden" : "view_shows_hidden_games") : "filtered"
                    }));
                }

                if (notFound.Count > 0)
                {
                    result["not_found"] = notFound;
                }

                if (warning != null)
                {
                    result["warning"] = warning;
                }

                return result;
            });
        }
    }
}
