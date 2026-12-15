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
            "Show a filter preset in Playnite's library view (changes the view, not the library). Applying the active preset " +
            "again shows edits made with save_filter_preset. Returns the previously active preset and how many games the view shows.";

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

                if (previousId == preset.Id)
                {
                    // Unselecting keeps the current filter; applying the stored preset then runs Playnite's full apply.
                    view.ApplyFilterPreset((FilterPreset)null);
                    result["reapplied"] = true;
                }

                view.ApplyFilterPreset(preset);
                var warning = View.SwitchToLibrary(api);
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
            "Games the current filter hides cannot be shown and are listed as not_shown; apply_filter_preset or clearing the " +
            "filter in Playnite shows them. Fullscreen mode selects only the first game.";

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
                var visible = shown == null ? games : games.Where(g => shown.Contains(g.Id)).ToList();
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
                    result["not_shown"] = new JArray(hidden.Select(g => new JObject { ["id"] = g.Id.ToString(), ["name"] = g.Name }));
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
