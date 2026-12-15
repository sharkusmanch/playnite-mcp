using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json.Linq;
using Playnite.SDK;
using Playnite.SDK.Models;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tools
{
    /// <summary>
    /// Base for install_game, uninstall_game and start_game. Steam games are handled with steam.exe console commands
    /// that show no dialog; other games go through Playnite's own install, uninstall and start, which may show a
    /// dialog on the PC that someone has to answer.
    /// </summary>
    public abstract class GameControlTool : IMcpGameControlTool
    {
        /// <summary>How long a call waits for Playnite before reporting that it is waiting for someone at the PC.</summary>
        public static readonly TimeSpan DefaultConfirmationWait = TimeSpan.FromSeconds(5);

        public const string NoGameControlDone = "Nothing was installed, uninstalled or started.";

        protected static readonly ILogger Logger = LogManager.GetLogger();

        protected readonly IPlayniteAPI Api;
        protected readonly WriteGate Gate;
        protected readonly SteamWatchers Watchers;
        protected readonly TimeSpan ConfirmationWait;

        protected GameControlTool(IPlayniteAPI api, WriteGate gate, SteamWatchers watchers, TimeSpan? confirmationWait)
        {
            Api = api;
            Gate = gate ?? WriteGate.Unrestricted();
            Watchers = watchers;
            ConfirmationWait = confirmationWait ?? DefaultConfirmationWait;
        }

        protected SteamLocal Steam => Watchers.Steam;

        public abstract string Name { get; }
        public abstract string Description { get; }
        public abstract JObject InputSchema { get; }
        public abstract object Execute(JObject arguments);

        protected static JObject IdsProperty(int max, string what) => new JObject
        {
            ["type"] = "array",
            ["items"] = new JObject { ["type"] = "string" },
            ["description"] = $"Ids of the games {what} (from search_games), up to {max}."
        };

        protected static List<Guid> ParseIds(JObject args, int max)
        {
            var ids = Args.StringList(args, "ids") ?? throw new McpToolException("'ids' is required.");
            if (ids.Count > max)
            {
                throw new McpToolException($"At most {max} games per call.");
            }

            var result = new List<Guid>();
            foreach (var id in ids)
            {
                if (!Guid.TryParse(id, out var guid))
                {
                    throw new McpToolException($"'{id}' is not a game id. Use the ids search_games returns.");
                }

                if (!result.Contains(guid))
                {
                    result.Add(guid);
                }
            }

            return result;
        }

        protected T OnUiThread<T>(Func<T> action) => PresetFormat.OnUiThread(Api, action);

        protected static string Quote(string name) => $"'{name}'";

        public static string PendingMessage(string name) =>
            $"A Playnite request for {Quote(name)} is still waiting (possibly a dialog on the PC); try again once it has been answered.";

        /// <summary>content_log.txt's length before steam.exe runs, so the watcher sees every line Steam writes about it.</summary>
        protected long? LogOffsetBeforeStart()
        {
            try
            {
                return Steam.LogLength();
            }
            catch (Exception e) when (e is System.IO.IOException || e is UnauthorizedAccessException)
            {
                return null;
            }
        }

        protected JObject JournalEntry(string callId, Game game) => new JObject
        {
            ["time"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            ["tool"] = Name,
            ["call"] = callId,
            ["id"] = game.Id.ToString(),
            ["name"] = game.Name
        };

        protected static string NewCallId() => Guid.NewGuid().ToString("N").Substring(0, 12);

        protected void CheckBudget(int planned, string nothing)
        {
            var budget = Gate.Budget;
            if (planned > budget.Remaining)
            {
                throw new McpToolException(
                    $"This call would make {planned} changes, but only {budget.Remaining} more are allowed in the next hour " +
                    $"(limit {budget.MaxChangesPerHour} per hour, set in the Playnite MCP Server settings). {nothing}");
            }
        }

        /// <summary>What the Steam client says, read off Playnite's UI thread before anything changes.</summary>
        protected class SteamPlan
        {
            public string Exe;
            public List<SteamLibraryFolder> Libraries;
            public SteamLibraryFolder Target;
            public string ChosenBy;
            public Dictionary<long, AppManifest> Manifests = new Dictionary<long, AppManifest>();
        }

        protected SteamPlan PlanSteam(IEnumerable<long> appIds, bool chooseLibrary, string requestedLibrary, string nothing, string defaultLibrary = null)
        {
            var client = Steam.Client;
            var exe = client.SteamPath == null ? null : client.SteamExe;
            if (exe == null)
            {
                throw new McpToolException($"Steam is not installed on this PC (no SteamPath in the registry). {nothing}");
            }

            if (!client.IsRunning())
            {
                throw new McpToolException($"Steam is not running. Ask the user to start Steam on the PC (it can stay in the tray), then try again. {nothing}");
            }

            var plan = new SteamPlan { Exe = exe, Libraries = Steam.Libraries(withFreeSpace: chooseLibrary) };
            if (chooseLibrary)
            {
                plan.Target = ChooseLibrary(plan.Libraries, requestedLibrary, nothing, defaultLibrary, out plan.ChosenBy);
            }

            foreach (var appId in appIds)
            {
                plan.Manifests[appId] = Steam.FindManifest(appId, plan.Libraries);
            }

            return plan;
        }

        public const string ChosenAsRequested = "as requested";
        public const string ChosenByDefault = "default library (Playnite MCP Server settings)";
        public const string ChosenByFreeSpace = "most free space";

        /// <summary>A drive letter (E, E:, E:\) or a full drive path, as 'steam_library' and the default setting take.</summary>
        public static bool IsLibraryReference(string text)
        {
            text = text?.Trim().Replace('/', '\\') ?? "";
            return Regex.IsMatch(text, @"^[A-Za-z](:\\?)?$") || Regex.IsMatch(text, @"^[A-Za-z]:\\[^:*?""<>|]*$");
        }

        /// <summary>
        /// The library named by <paramref name="requested"/>, else by the user's default setting, else the one with the most
        /// free space. A default that matches no library is refused rather than silently replaced.
        /// </summary>
        public static SteamLibraryFolder ChooseLibrary(List<SteamLibraryFolder> libraries, string requested, string nothing = "") =>
            ChooseLibrary(libraries, requested, nothing, null, out _);

        public static SteamLibraryFolder ChooseLibrary(List<SteamLibraryFolder> libraries, string requested, string nothing, string defaultLibrary, out string chosenBy)
        {
            if (libraries.Count == 0)
            {
                throw new McpToolException($"No Steam library folder was found. {nothing}".Trim());
            }

            if (requested == null && !string.IsNullOrWhiteSpace(defaultLibrary))
            {
                chosenBy = ChosenByDefault;
                return Match(libraries, defaultLibrary, $"the default Steam library '{defaultLibrary}' (Playnite MCP Server settings)",
                    "Give 'steam_library', or ask the user to fix the default in the settings.", nothing);
            }

            if (requested == null)
            {
                chosenBy = ChosenByFreeSpace;
                return libraries.Where(l => l.FreeBytes != null).OrderByDescending(l => l.FreeBytes).FirstOrDefault() ?? libraries[0];
            }

            chosenBy = ChosenAsRequested;
            return Match(libraries, requested, $"'{requested}'", "", nothing);
        }

        private static SteamLibraryFolder Match(List<SteamLibraryFolder> libraries, string requested, string what, string notFoundHint, string nothing)
        {
            var hint = notFoundHint.Length > 0 && what.StartsWith("the default", StringComparison.Ordinal)
                ? notFoundHint
                : "Give the full path as 'steam_library'.";
            var text = requested.Trim().Replace('/', '\\');
            var drive = Regex.IsMatch(text, @"^[A-Za-z](:\\?)?$");
            var matches = drive
                ? libraries.Where(l => l.Path.StartsWith(text.Substring(0, 1) + ":", StringComparison.OrdinalIgnoreCase)).ToList()
                : libraries.Where(l => SteamLocal.SamePath(l.Path, text)).ToList();
            if (matches.Count == 1)
            {
                return matches[0];
            }

            var known = string.Join("; ", libraries.Select(DescribeLibrary));
            if (matches.Count > 1)
            {
                throw new McpToolException($"Several Steam libraries are on drive {text.Substring(0, 1).ToUpperInvariant()}: {string.Join("; ", matches.Select(DescribeLibrary))}. " +
                    $"{hint} {nothing}".Trim());
            }

            throw new McpToolException($"No Steam library matches {what}. Steam libraries: {known}. {notFoundHint} {nothing}".Replace("  ", " ").Trim());
        }

        public static string DescribeLibrary(SteamLibraryFolder library) =>
            library.FreeBytes == null
                ? library.Path
                : $"{library.Path} ({Gigabytes(library.FreeBytes.Value).ToString(CultureInfo.InvariantCulture)} GB free)";

        public static double Gigabytes(long bytes) => Math.Round(bytes / 1e9, 1);

        /// <summary>
        /// Runs <paramref name="work"/> on Playnite's UI thread and waits at most <see cref="ConfirmationWait"/>. The work calls
        /// <c>commit</c> with its result so far right before it calls into Playnite, which may show a modal dialog and not
        /// return until someone at the PC answers it. Returns the work's result, or the committed one with
        /// <paramref name="finished"/> false while Playnite is still waiting.
        /// </summary>
        protected JObject CallPlaynite(Guid gameId, string gameName, Func<Action<JObject>, JObject> work, out bool finished)
        {
            // One Playnite request per game at a time: Playnite marks the game only after its dialogs close, and a dialog's
            // message loop runs queued work, so a repeated call would otherwise ask Playnite a second time.
            if (!Watchers.TryBeginPlayniteCall(gameId))
            {
                finished = true;
                return new JObject
                {
                    ["id"] = gameId.ToString(),
                    ["name"] = gameName,
                    ["method"] = "playnite",
                    ["status"] = "not_started",
                    ["error"] = PendingMessage(gameName)
                };
            }

            var done = new ManualResetEventSlim();
            var sync = new object();
            JObject committed = null;
            JObject result = null;
            Exception error = null;
            System.Windows.Threading.DispatcherOperation operation;
            try
            {
                operation = Api.MainView.UIDispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        result = work(row =>
                        {
                            lock (sync)
                            {
                                committed = (JObject)row.DeepClone();
                            }
                        });
                    }
                    catch (Exception e)
                    {
                        error = e;
                    }
                    finally
                    {
                        Watchers.EndPlayniteCall(gameId);
                        done.Set();
                    }
                }));
            }
            catch
            {
                Watchers.EndPlayniteCall(gameId);
                throw;
            }

            if (done.Wait(ConfirmationWait))
            {
                finished = true;
                if (error != null)
                {
                    ExceptionDispatchInfo.Capture(error).Throw();
                }

                return result;
            }

            finished = false;
            if (operation.Abort())
            {
                Watchers.EndPlayniteCall(gameId);
                throw new McpToolException($"Playnite's window is busy (it may be showing a dialog). {NoGameControlDone} Try again later.");
            }

            lock (sync)
            {
                return committed ?? new JObject
                {
                    ["status"] = "unknown",
                    ["error"] = "Playnite did not answer in time; the request may still run. Check the PC before trying again."
                };
            }
        }
    }

    /// <summary>Installs games: Steam games silently through the Steam client, others through Playnite and their launcher.</summary>
    public class InstallGameTool : GameControlTool
    {
        public const int MaxIds = 10;
        private const string Nothing = "Nothing was installed.";

        private readonly string defaultLibrary;

        public InstallGameTool(IPlayniteAPI api, WriteGate gate, SteamWatchers watchers, TimeSpan? confirmationWait = null, string defaultLibrary = null)
            : base(api, gate, watchers, confirmationWait)
        {
            this.defaultLibrary = string.IsNullOrWhiteSpace(defaultLibrary) ? null : defaultLibrary.Trim();
        }

        public override string Name => "install_game";

        public override string Description =>
            $"Install up to {MaxIds} games on the PC. Steam games (Steam must be running) download silently into 'steam_library' " +
            $"(default: {DefaultText}; get_install_status without ids lists the libraries); follow with get_install_status. " +
            "Other games go through their launcher, which may need someone at the PC to confirm.";

        private string DefaultText => defaultLibrary == null ? "most free space" : $"'{defaultLibrary}', set by the user";

        public override JObject InputSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["ids"] = IdsProperty(MaxIds, "to install"),
                ["steam_library"] = new JObject
                {
                    ["type"] = "string",
                    ["description"] = "Steam games only: library folder path or drive letter (e.g. \"E\")."
                }
            },
            ["required"] = new JArray("ids")
        };

        private class Target
        {
            public Guid Id;
            public string Name;
            public bool IsSteam;
            public long? AppId;
        }

        public override object Execute(JObject arguments)
        {
            var ids = ParseIds(arguments, MaxIds);
            var requestedLibrary = Args.String(arguments, "steam_library");

            var targets = OnUiThread(() => Resolve(ids));
            var steamTargets = targets.Where(t => t.IsSteam).ToList();
            if (requestedLibrary != null && steamTargets.Count == 0)
            {
                throw new McpToolException($"'steam_library' only applies to Steam games. {Nothing}");
            }

            var plan = steamTargets.Count > 0 ? PlanSteam(steamTargets.Select(t => t.AppId.Value), true, requestedLibrary, Nothing, defaultLibrary) : null;
            var callId = NewCallId();
            var rows = OnUiThread(() => StartSteamInstalls(targets, plan, callId));

            var blockedBy = (string)null;
            foreach (var target in targets.Where(t => !t.IsSteam))
            {
                if (blockedBy != null)
                {
                    rows.Add(NotStarted(target, blockedBy));
                    continue;
                }

                var row = CallPlaynite(target.Id, target.Name, commit => RequestInstall(target, callId, commit), out var finished);
                rows.Add(row);
                if (!finished)
                {
                    blockedBy = target.Name;
                }
            }

            var result = new JObject { ["games"] = new JArray(rows) };
            if (plan != null)
            {
                result["steam_library"] = new JObject
                {
                    ["path"] = plan.Target.Path,
                    ["free_gb"] = plan.Target.FreeBytes == null ? null : (JToken)Gigabytes(plan.Target.FreeBytes.Value),
                    ["chosen"] = plan.ChosenBy
                };
                result["steam_note"] = "Steam downloads in the background; use get_install_status to follow it. Playnite is updated when Steam " +
                    "reports the game fully installed. Untested: a game with a EULA or other prompt before installing may wait for someone at the PC.";
            }

            if (targets.Any(t => !t.IsSteam))
            {
                result["confirmation_note"] = "For non-Steam games Playnite asked the game's launcher to install it. The launcher may show its own " +
                    "dialog on the PC's screen; someone has to confirm it there before anything downloads.";
            }

            return result;
        }

        private List<Target> Resolve(List<Guid> ids)
        {
            var targets = new List<Target>();
            var missing = new List<string>();
            foreach (var id in ids)
            {
                var game = Api.Database.Games.Get(id);
                if (game == null)
                {
                    missing.Add(id.ToString());
                    continue;
                }

                var steam = SteamLocal.IsSteamGame(game);
                var appId = SteamLocal.AppIdOf(game);
                if (steam && appId == null)
                {
                    throw new McpToolException($"{Quote(game.Name)} is a Steam mod or shortcut, which cannot be installed this way. {Nothing}");
                }

                targets.Add(new Target { Id = game.Id, Name = game.Name, IsSteam = steam, AppId = appId });
            }

            if (missing.Count > 0)
            {
                throw new McpToolException($"No game with id {string.Join(", ", missing)}. {Nothing}");
            }

            return targets;
        }

        private List<JObject> StartSteamInstalls(List<Target> targets, SteamPlan plan, string callId)
        {
            if (!Gate.IsOpen)
            {
                throw new McpToolException(WriteTool.GateClosedMessage);
            }

            // Check every game before installing any.
            var problems = new List<string>();
            var games = new Dictionary<Guid, Game>();
            foreach (var target in targets)
            {
                var game = Api.Database.Games.Get(target.Id);
                var manifest = target.IsSteam ? plan.Manifests[target.AppId.Value] : null;
                var problem =
                    game == null ? "was removed from the library" :
                    Watchers.HasPendingPlayniteCall(game.Id) ? "has a Playnite request still waiting (possibly a dialog on the PC)" :
                    game.IsInstalled ? "is already installed" :
                    game.IsInstalling || Watchers.Get(game.Id)?.Kind == WatchKind.Install ? "is already being installed" :
                    game.IsUninstalling ? "is being uninstalled" :
                    manifest?.IsUpdating == true ? "is already being installed by Steam" :
                    manifest?.HasInstalledFlag == true ? "is already installed in Steam (Playnite has not noticed yet: update the Steam library in Playnite)" :
                    null;
                if (problem != null)
                {
                    problems.Add($"{Quote(target.Name)} {problem}");
                }
                else
                {
                    games[target.Id] = game;
                }
            }

            if (problems.Count > 0)
            {
                throw new McpToolException(string.Join("; ", problems) + ". " + Nothing);
            }

            CheckBudget(targets.Count, Nothing);

            var rows = new List<JObject>();
            var journal = new List<JObject>();
            var changes = 0;
            foreach (var target in targets.Where(t => t.IsSteam))
            {
                var game = games[target.Id];
                var arguments = string.Format(CultureInfo.InvariantCulture, "-ifrunning -silent +app_install {0} {1}", target.AppId.Value, plan.Target.Index);
                var row = new JObject
                {
                    ["id"] = game.Id.ToString(),
                    ["name"] = game.Name,
                    ["method"] = "steam",
                    ["app_id"] = target.AppId.Value,
                    ["library"] = plan.Target.Path
                };
                rows.Add(row);

                // Like Playnite: the game is marked as installing before the install starts (GamesEditor.InstallGame).
                try
                {
                    game.IsInstalling = true;
                    Api.Database.Games.Update(game);
                }
                catch (Exception e)
                {
                    game.IsInstalling = false;
                    Logger.Error(e, $"MCP install_game could not mark {game.Name} as installing.");
                    row["status"] = "failed";
                    row["error"] = "Playnite could not save the game, so the install was not started: " + e.Message;
                    continue;
                }

                var logOffset = LogOffsetBeforeStart();
                try
                {
                    Steam.Client.Start(plan.Exe, arguments);
                }
                catch (Exception e)
                {
                    Logger.Error(e, $"MCP install_game could not run steam.exe for {game.Name}.");
                    row["status"] = "failed";
                    row["error"] = "Could not run steam.exe: " + e.Message;
                    try
                    {
                        game.IsInstalling = false;
                        Api.Database.Games.Update(game);
                    }
                    catch (Exception revert)
                    {
                        Logger.Error(revert, $"MCP install_game could not clear the installing flag of {game.Name}.");
                    }

                    continue;
                }

                changes++;
                row["status"] = "started";
                var entry = JournalEntry(callId, game);
                entry["method"] = "steam";
                entry["app_id"] = target.AppId.Value;
                entry["library"] = plan.Target.Path;
                entry["command"] = $"\"{plan.Exe}\" {arguments}";
                journal.Add(entry);
                try
                {
                    var watcher = Watchers.Watch(game.Id, game.Name, target.AppId.Value, WatchKind.Install, Name, callId, logOffset);
                    row["watching"] = watcher != null;
                    if (watcher == null)
                    {
                        row["warning"] = "Steam was asked to install the game, but Playnite is closing, so it will only notice at its next library update.";
                    }
                }
                catch (Exception e)
                {
                    Logger.Error(e, $"MCP install_game could not watch the install of {game.Name}.");
                    row["watching"] = false;
                    row["warning"] = "Steam was asked to install the game, but watching it failed: " + e.Message;
                }
            }

            Gate.Budget.Record(changes);
            Gate.Journal(journal);
            return rows;
        }

        private JObject RequestInstall(Target target, string callId, Action<JObject> commit)
        {
            var row = new JObject { ["id"] = target.Id.ToString(), ["name"] = target.Name, ["method"] = "playnite" };
            var game = Api.Database.Games.Get(target.Id);
            if (!Gate.IsOpen || game == null || game.IsInstalled || game.IsInstalling || Gate.Budget.Remaining < 1)
            {
                row["status"] = "not_started";
                row["error"] = !Gate.IsOpen ? WriteTool.GateClosedMessage
                    : game == null ? "The game was removed from the library."
                    : Gate.Budget.Remaining < 1 ? "The hourly change limit was reached."
                    : "The game was installed or started installing meanwhile.";
                return row;
            }

            Gate.Budget.Record(1);
            var entry = JournalEntry(callId, game);
            entry["method"] = "playnite";
            Gate.Journal(new[] { entry });

            row["status"] = "waiting_for_confirmation";
            row["needs_confirmation"] = true;
            row["message"] = "Playnite is waiting on the PC's screen: the launcher or Playnite shows a dialog someone has to answer there.";
            commit(row);

            try
            {
                Api.InstallGame(game.Id);
            }
            catch (Exception e)
            {
                Logger.Error(e, $"MCP install_game: Playnite reported an error installing {game.Name}.");
                row["status"] = "failed";
                row["error"] = "Playnite was asked to install the game but reported an error: " + e.Message + " Check the PC before trying again.";
                row.Remove("message");
                return row;
            }

            row["status"] = game.IsInstalled ? "installed" : "requested";
            row["playnite_installing"] = game.IsInstalling;
            row["message"] = game.IsInstalled ? "Playnite reports the game installed."
                : game.IsInstalling ? "Playnite handed the install to the game's launcher. It may show its own dialog on the PC that someone has to confirm."
                : "Playnite did not start an install (it may have shown an error or a choice on the PC). Check the PC.";
            return row;
        }

        private static JObject NotStarted(Target target, string blockedBy) => new JObject
        {
            ["id"] = target.Id.ToString(),
            ["name"] = target.Name,
            ["method"] = "playnite",
            ["status"] = "not_started",
            ["error"] = $"Playnite is still waiting for a confirmation on the PC for {Quote(blockedBy)}; install this game in another call afterwards."
        };
    }

    /// <summary>Uninstalls games: Steam games silently through the Steam client, others through Playnite and their launcher.</summary>
    public class UninstallGameTool : GameControlTool
    {
        public const int MaxIds = 5;
        private const string Nothing = "Nothing was uninstalled.";

        public UninstallGameTool(IPlayniteAPI api, WriteGate gate, SteamWatchers watchers, TimeSpan? confirmationWait = null)
            : base(api, gate, watchers, confirmationWait)
        {
        }

        public override string Name => "uninstall_game";

        public override string Description =>
            $"Uninstall up to {MaxIds} games from the PC, deleting their game files. Saves are usually kept by the launcher or cloud " +
            "sync, but that is not guaranteed. Steam games (Steam must be running) uninstall silently; follow with get_install_status. " +
            "Other games go through their launcher, which may need someone at the PC to confirm.";

        public override JObject InputSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject { ["ids"] = IdsProperty(MaxIds, "to uninstall") },
            ["required"] = new JArray("ids")
        };

        private class Target
        {
            public Guid Id;
            public string Name;
            public long? AppId;
            public bool IsSteam;
        }

        public override object Execute(JObject arguments)
        {
            var ids = ParseIds(arguments, MaxIds);
            var targets = OnUiThread(() =>
            {
                var found = new List<Target>();
                var missing = new List<string>();
                foreach (var id in ids)
                {
                    var game = Api.Database.Games.Get(id);
                    if (game == null)
                    {
                        missing.Add(id.ToString());
                        continue;
                    }

                    var steam = SteamLocal.IsSteamGame(game);
                    var appId = SteamLocal.AppIdOf(game);
                    if (steam && appId == null)
                    {
                        throw new McpToolException($"{Quote(game.Name)} is a Steam mod or shortcut, which cannot be uninstalled this way. {Nothing}");
                    }

                    found.Add(new Target { Id = game.Id, Name = game.Name, AppId = appId, IsSteam = steam });
                }

                if (missing.Count > 0)
                {
                    throw new McpToolException($"No game with id {string.Join(", ", missing)}. {Nothing}");
                }

                return found;
            });

            var steamTargets = targets.Where(t => t.IsSteam).ToList();
            var plan = steamTargets.Count > 0 ? PlanSteam(steamTargets.Select(t => t.AppId.Value), false, null, Nothing) : null;
            var callId = NewCallId();
            var rows = OnUiThread(() => StartSteamUninstalls(targets, plan, callId));

            string blockedBy = null;
            foreach (var target in targets.Where(t => !t.IsSteam))
            {
                if (blockedBy != null)
                {
                    rows.Add(new JObject
                    {
                        ["id"] = target.Id.ToString(),
                        ["name"] = target.Name,
                        ["method"] = "playnite",
                        ["status"] = "not_started",
                        ["error"] = $"Playnite is still waiting for a confirmation on the PC for {Quote(blockedBy)}; uninstall this game in another call afterwards."
                    });
                    continue;
                }

                rows.Add(CallPlaynite(target.Id, target.Name, commit => RequestUninstall(target, callId, commit), out var finished));
                if (!finished)
                {
                    blockedBy = target.Name;
                }
            }

            var result = new JObject { ["games"] = new JArray(rows) };
            if (plan != null)
            {
                result["steam_note"] = "Steam removes the game's files in the background (files the game created itself may stay in its folder); " +
                    "Playnite is updated when Steam is done. Use get_install_status to check.";
            }

            if (targets.Any(t => !t.IsSteam))
            {
                result["confirmation_note"] = "For non-Steam games Playnite asked the game's launcher to uninstall it. Depending on the launcher, " +
                    "it may show its own dialog on the PC's screen that someone has to confirm there.";
            }

            return result;
        }

        private List<JObject> StartSteamUninstalls(List<Target> targets, SteamPlan plan, string callId)
        {
            if (!Gate.IsOpen)
            {
                throw new McpToolException(WriteTool.GateClosedMessage);
            }

            var problems = new List<string>();
            var games = new Dictionary<Guid, Game>();
            foreach (var target in targets)
            {
                var game = Api.Database.Games.Get(target.Id);
                var manifest = target.IsSteam ? plan.Manifests[target.AppId.Value] : null;
                // Playnite's flags only cover games it launched; Steam's registry also knows games started from Steam itself.
                var problem =
                    game == null ? "was removed from the library" :
                    Watchers.HasPendingPlayniteCall(game.Id) ? "has a Playnite request still waiting (possibly a dialog on the PC)" :
                    game.IsRunning || game.IsLaunching || (manifest != null && (manifest.StateFlags & 64) != 0) ||
                        (target.IsSteam && Steam.Client.IsAppRunning(target.AppId.Value)) ? "is running" :
                    game.IsUninstalling || Watchers.Get(game.Id)?.Kind == WatchKind.Uninstall ? "is already being uninstalled" :
                    game.IsInstalling ? "is being installed" :
                    target.IsSteam && manifest?.HasInstalledFlag != true
                        ? (game.IsInstalled ? "is not installed in Steam (Playnite's state is out of date: update the Steam library in Playnite)" : "is not installed")
                        : !target.IsSteam && !game.IsInstalled ? "is not installed" :
                    null;
                if (problem != null)
                {
                    problems.Add($"{Quote(target.Name)} {problem}");
                }
                else
                {
                    games[target.Id] = game;
                }
            }

            if (problems.Count > 0)
            {
                throw new McpToolException(string.Join("; ", problems) + ". " + Nothing);
            }

            CheckBudget(targets.Count, Nothing);

            var rows = new List<JObject>();
            var journal = new List<JObject>();
            var changes = 0;
            foreach (var target in targets.Where(t => t.IsSteam))
            {
                var game = games[target.Id];
                var manifest = plan.Manifests[target.AppId.Value];
                var arguments = string.Format(CultureInfo.InvariantCulture, "-silent -console +app_uninstall {0}", target.AppId.Value);
                var row = new JObject
                {
                    ["id"] = game.Id.ToString(),
                    ["name"] = game.Name,
                    ["method"] = "steam",
                    ["app_id"] = target.AppId.Value,
                    ["library"] = manifest.Library?.Path
                };
                rows.Add(row);

                try
                {
                    game.IsUninstalling = true;
                    Api.Database.Games.Update(game);
                }
                catch (Exception e)
                {
                    game.IsUninstalling = false;
                    Logger.Error(e, $"MCP uninstall_game could not mark {game.Name} as uninstalling.");
                    row["status"] = "failed";
                    row["error"] = "Playnite could not save the game, so the uninstall was not started: " + e.Message;
                    continue;
                }

                var logOffset = LogOffsetBeforeStart();
                string failure = null;
                try
                {
                    // +app_uninstall has no verified -ifrunning form, and steam.exe starts the client when it is not running.
                    // Steam was checked when the call was planned; checking again right before running it leaves only the
                    // moment between this check and Start, in which Steam would have to exit.
                    if (!Steam.Client.IsRunning())
                    {
                        failure = "Steam is no longer running, so the uninstall was not started (running steam.exe would start Steam).";
                    }
                    else
                    {
                        Steam.Client.Start(plan.Exe, arguments);
                    }
                }
                catch (Exception e)
                {
                    Logger.Error(e, $"MCP uninstall_game could not run steam.exe for {game.Name}.");
                    failure = "Could not run steam.exe: " + e.Message;
                }

                if (failure != null)
                {
                    row["status"] = "failed";
                    row["error"] = failure;
                    try
                    {
                        game.IsUninstalling = false;
                        Api.Database.Games.Update(game);
                    }
                    catch (Exception revert)
                    {
                        Logger.Error(revert, $"MCP uninstall_game could not clear the uninstalling flag of {game.Name}.");
                    }

                    continue;
                }

                changes++;
                row["status"] = "started";
                var entry = JournalEntry(callId, game);
                entry["method"] = "steam";
                entry["app_id"] = target.AppId.Value;
                entry["install_directory"] = game.InstallDirectory;
                entry["command"] = $"\"{plan.Exe}\" {arguments}";
                journal.Add(entry);
                try
                {
                    var watcher = Watchers.Watch(game.Id, game.Name, target.AppId.Value, WatchKind.Uninstall, Name, callId, logOffset);
                    row["watching"] = watcher != null;
                    if (watcher == null)
                    {
                        row["warning"] = "Steam was asked to uninstall the game, but Playnite is closing, so it will only notice at its next library update.";
                    }
                }
                catch (Exception e)
                {
                    Logger.Error(e, $"MCP uninstall_game could not watch the uninstall of {game.Name}.");
                    row["watching"] = false;
                    row["warning"] = "Steam was asked to uninstall the game, but watching it failed: " + e.Message;
                }
            }

            Gate.Budget.Record(changes);
            Gate.Journal(journal);
            return rows;
        }

        private JObject RequestUninstall(Target target, string callId, Action<JObject> commit)
        {
            var row = new JObject { ["id"] = target.Id.ToString(), ["name"] = target.Name, ["method"] = "playnite" };
            var game = Api.Database.Games.Get(target.Id);
            if (!Gate.IsOpen || game == null || !game.IsInstalled || game.IsRunning || game.IsLaunching || game.IsUninstalling || Gate.Budget.Remaining < 1)
            {
                row["status"] = "not_started";
                row["error"] = !Gate.IsOpen ? WriteTool.GateClosedMessage
                    : game == null ? "The game was removed from the library."
                    : Gate.Budget.Remaining < 1 ? "The hourly change limit was reached."
                    : "The game was started, uninstalled or is uninstalling meanwhile.";
                return row;
            }

            Gate.Budget.Record(1);
            var entry = JournalEntry(callId, game);
            entry["method"] = "playnite";
            entry["install_directory"] = game.InstallDirectory;
            Gate.Journal(new[] { entry });

            // Playnite itself asks nothing before uninstalling (GamesEditor.UnInstallGame); a launcher may, or Playnite may
            // ask which uninstall action to use. Only a call still blocked after the wait says someone may need to answer.
            row["status"] = "waiting_for_confirmation";
            row["needs_confirmation"] = true;
            row["message"] = "Playnite has not returned yet: it or the launcher may be showing a dialog on the PC that someone has to answer.";
            commit(row);

            try
            {
                Api.UninstallGame(game.Id);
            }
            catch (Exception e)
            {
                Logger.Error(e, $"MCP uninstall_game: Playnite reported an error uninstalling {game.Name}.");
                row["status"] = "failed";
                row["error"] = "Playnite was asked to uninstall the game but reported an error: " + e.Message + " Check the PC before trying again.";
                row.Remove("message");
                return row;
            }

            row["status"] = game.IsInstalled ? "requested" : "uninstalled";
            row["needs_confirmation"] = false;
            row["playnite_uninstalling"] = game.IsUninstalling;
            row["message"] = !game.IsInstalled ? "Playnite reports the game uninstalled."
                : game.IsUninstalling ? "Playnite handed the uninstall to the game's launcher. It may show its own dialog on the PC that someone has to confirm."
                : "Playnite did not start an uninstall (it may have shown an error or a choice on the PC). Check the PC.";
            return row;
        }
    }

    /// <summary>Starts an installed game through Playnite, like clicking Play.</summary>
    public class StartGameTool : GameControlTool
    {
        private const string Nothing = "Nothing was started.";

        public StartGameTool(IPlayniteAPI api, WriteGate gate, SteamWatchers watchers, TimeSpan? confirmationWait = null)
            : base(api, gate, watchers, confirmationWait)
        {
        }

        public override string Name => "start_game";

        public override string Description =>
            "Start an installed game on the Playnite PC, as if Play was clicked. Refused if it is not installed, " +
            "or while another game is running or launching unless allow_while_running is true. A game with several play actions makes " +
            "Playnite ask on the PC's screen which one to use (needs_confirmation).";

        public override JObject InputSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["id"] = new JObject { ["type"] = "string", ["description"] = "Id of the game to start (from search_games)." },
                ["allow_while_running"] = new JObject
                {
                    ["type"] = "boolean",
                    ["description"] = "true to start it even though another game is running or launching."
                }
            },
            ["required"] = new JArray("id")
        };

        public override object Execute(JObject arguments)
        {
            var idText = Args.String(arguments, "id") ?? throw new McpToolException("'id' is required.");
            if (!Guid.TryParse(idText, out var id))
            {
                throw new McpToolException($"'{idText}' is not a game id. Use the ids search_games returns.");
            }

            var allowWhileRunning = Args.Bool(arguments, "allow_while_running") ?? false;
            // Checked without the UI thread, which may be inside that very dialog.
            if (Watchers.HasPendingPlayniteCall(id))
            {
                throw new McpToolException(PendingMessage(id.ToString()) + " " + Nothing);
            }

            var row = CallPlaynite(id, id.ToString(), commit => Start(id, allowWhileRunning, commit), out var finished);
            if (!finished)
            {
                row["message"] = "Playnite is waiting on the PC's screen, for example asking which play action to use or showing an error. " +
                    "Someone has to answer it there.";
            }

            return row;
        }

        private JObject Start(Guid id, bool allowWhileRunning, Action<JObject> commit)
        {
            if (!Gate.IsOpen)
            {
                throw new McpToolException(WriteTool.GateClosedMessage);
            }

            var game = Api.Database.Games.Get(id) ?? throw new McpToolException($"No game with id {id}. {Nothing}");
            if (!game.IsInstalled)
            {
                throw new McpToolException($"{Quote(game.Name)} is not installed; install it first (install_game). {Nothing}");
            }

            if (game.IsRunning || game.IsLaunching)
            {
                throw new McpToolException($"{Quote(game.Name)} is already running. {Nothing}");
            }

            if (game.IsInstalling || game.IsUninstalling)
            {
                throw new McpToolException($"{Quote(game.Name)} is being installed or uninstalled. {Nothing}");
            }

            if (!allowWhileRunning)
            {
                var running = Api.Database.Games.Where(g => g.IsRunning || g.IsLaunching).Select(g => Quote(g.Name)).Take(5).ToList();
                if (running.Count > 0)
                {
                    throw new McpToolException($"{string.Join(", ", running)} {(running.Count == 1 ? "is" : "are")} running or launching. " +
                        $"Ask the user first; to start it anyway, call again with allow_while_running true. {Nothing}");
                }
            }

            CheckBudget(1, Nothing);
            Gate.Budget.Record(1);
            var entry = JournalEntry(NewCallId(), game);
            entry["started"] = true;
            Gate.Journal(new[] { entry });

            var row = new JObject
            {
                ["id"] = game.Id.ToString(),
                ["name"] = game.Name,
                ["status"] = "waiting_for_confirmation",
                ["needs_confirmation"] = true
            };
            commit(row);

            try
            {
                Api.StartGame(game.Id);
            }
            catch (Exception e)
            {
                Logger.Error(e, $"MCP start_game: Playnite reported an error starting {game.Name}.");
                row["status"] = "failed";
                row["needs_confirmation"] = false;
                row["error"] = "Playnite was asked to start the game but reported an error: " + e.Message + " Check the PC before trying again.";
                return row;
            }

            row["status"] = "start_requested";
            row["needs_confirmation"] = false;
            row["is_launching"] = game.IsLaunching;
            row["is_running"] = game.IsRunning;
            if (!game.IsLaunching && !game.IsRunning)
            {
                row["message"] = "Playnite did not mark the game as launching; it may have been canceled by a script or add-on. Check the PC.";
            }

            return row;
        }
    }

    /// <summary>Install state of games as Playnite sees it, and for Steam games as the Steam client sees it.</summary>
    public class GetInstallStatusTool : IMcpTool
    {
        public const int MaxIds = 25;
        public const int MaxWaitSeconds = 300;

        /// <summary>Shared so progress is remembered across server restarts within one Playnite session.</summary>
        private static readonly InstallProgress SharedProgress = new InstallProgress();

        private readonly IPlayniteAPI api;
        private readonly SteamWatchers watchers;
        private readonly string defaultLibrary;
        private readonly InstallProgress progress;
        private readonly TimeSpan pollInterval;

        public GetInstallStatusTool(IPlayniteAPI api, SteamWatchers watchers, string defaultLibrary = null, InstallProgress progress = null,
            TimeSpan? pollInterval = null)
        {
            this.progress = progress ?? SharedProgress;
            this.pollInterval = pollInterval ?? TimeSpan.FromSeconds(2);
            this.api = api;
            this.watchers = watchers;
            this.defaultLibrary = string.IsNullOrWhiteSpace(defaultLibrary) ? null : defaultLibrary.Trim();
        }

        public string Name => "get_install_status";

        public string Description =>
            $"Install state of up to {MaxIds} games: Playnite's view (installed, installing, running, folder) and for Steam games the Steam " +
            "client's (state flags, bytes downloaded of total, library, last content-log line). Use it to follow install_game and uninstall_game: " +
            "steam.progress.done says the install finished, steam.progress.progressing whether bytes moved since your last call (null until " +
            "there are two readings, false when paused or stalled), and summary says it in words. 'wait_seconds' waits until the Steam games " +
            "finish or the time is up, so one call measures progress. " +
            "Without ids: the Steam libraries with free space and which one install_game uses by default.";

        public JObject InputSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["ids"] = new JObject
                {
                    ["type"] = "array",
                    ["items"] = new JObject { ["type"] = "string" },
                    ["description"] = $"Ids of the games (from search_games), up to {MaxIds}. Omit to list the Steam libraries."
                },
                ["wait_seconds"] = new JObject
                {
                    ["type"] = "integer",
                    ["description"] = $"Wait up to this long for the Steam installs or updates to finish, returning as soon as they do (default 0, max {MaxWaitSeconds}). The progress then covers the wait."
                }
            }
        };

        private class Row
        {
            public JObject Json;
            public long? AppId;
            public Guid Id;
        }

        public object Execute(JObject arguments)
        {
            var ids = Args.StringList(arguments, "ids");
            if (ids == null || ids.Count == 0)
            {
                return Libraries();
            }

            if (ids.Count > MaxIds)
            {
                throw new McpToolException($"At most {MaxIds} games per call.");
            }

            var wait = Args.Int(arguments, "wait_seconds", 0, 0, MaxWaitSeconds);
            var notFound = new JArray();
            var rows = PresetFormat.OnUiThread(api, () =>
            {
                var list = new List<Row>();
                foreach (var id in ids.Distinct())
                {
                    var game = Guid.TryParse(id, out var guid) ? api.Database.Games.Get(guid) : null;
                    if (game == null)
                    {
                        notFound.Add(id);
                        continue;
                    }

                    list.Add(new Row
                    {
                        Id = game.Id,
                        AppId = SteamLocal.AppIdOf(game),
                        Json = new JObject
                        {
                            ["id"] = game.Id.ToString(),
                            ["name"] = game.Name,
                            ["playnite"] = new JObject
                            {
                                ["installed"] = game.IsInstalled,
                                ["installing"] = game.IsInstalling,
                                ["uninstalling"] = game.IsUninstalling,
                                ["running"] = game.IsRunning,
                                ["launching"] = game.IsLaunching,
                                ["install_directory"] = string.IsNullOrEmpty(game.InstallDirectory) ? null : game.InstallDirectory
                            }
                        }
                    });
                }

                return list;
            });

            var result = new JObject();
            if (rows.Any(r => r.AppId != null))
            {
                var steam = watchers.Steam;
                if (steam.Client.SteamPath == null)
                {
                    result["steam_error"] = "Steam is not installed on this PC (no SteamPath in the registry).";
                }
                else
                {
                    result["steam_running"] = steam.Client.IsRunning();
                    try
                    {
                        var libraries = steam.Libraries();
                        if (wait > 0)
                        {
                            Wait(steam, libraries, rows.Where(r => r.AppId != null).Select(r => r.AppId.Value).ToList(), TimeSpan.FromSeconds(wait));
                        }

                        long offset = 0;
                        var log = steam.ReadLog(ref offset);
                        foreach (var row in rows.Where(r => r.AppId != null))
                        {
                            row.Json["steam"] = SteamStatus(steam, libraries, log, row.AppId.Value, progress);
                        }
                    }
                    catch (Exception e) when (e is System.IO.IOException || e is UnauthorizedAccessException || e is FormatException)
                    {
                        result["steam_error"] = "Could not read Steam's files (it may be writing them; try again): " + e.Message;
                    }
                }
            }

            foreach (var row in rows)
            {
                var watcher = watchers.Get(row.Id);
                if (watcher != null)
                {
                    row.Json["watching"] = watcher.Describe();
                }
            }

            result["games"] = new JArray(rows.Select(r => r.Json));
            if (notFound.Count > 0)
            {
                result["not_found"] = notFound;
            }

            return result;
        }

        /// <summary>Steam's libraries, their free space, and the one install_game picks when given no library.</summary>
        private JObject Libraries()
        {
            var steam = watchers.Steam;
            if (steam.Client.SteamPath == null)
            {
                return new JObject { ["steam_error"] = "Steam is not installed on this PC (no SteamPath in the registry)." };
            }

            List<SteamLibraryFolder> libraries;
            try
            {
                libraries = steam.Libraries(withFreeSpace: true);
            }
            catch (Exception e) when (e is System.IO.IOException || e is UnauthorizedAccessException || e is FormatException)
            {
                return new JObject { ["steam_error"] = "Could not read Steam's library list (it may be writing it; try again): " + e.Message };
            }

            var result = new JObject
            {
                ["steam_libraries"] = new JArray(libraries.Select(l => new JObject
                {
                    ["path"] = l.Path,
                    ["free_gb"] = l.FreeBytes == null ? null : (JToken)GameControlTool.Gigabytes(l.FreeBytes.Value)
                }))
            };

            try
            {
                var chosen = GameControlTool.ChooseLibrary(libraries, null, "", defaultLibrary, out var chosenBy);
                result["install_default"] = new JObject { ["path"] = chosen.Path, ["chosen"] = chosenBy };
            }
            catch (McpToolException e)
            {
                result["install_default_error"] = e.Message;
            }

            if (defaultLibrary != null)
            {
                result["default_setting"] = defaultLibrary;
            }

            result["note"] = "Only libraries Steam already has can be used; a new drive is added in Steam (Settings > Storage).";
            return result;
        }

        /// <summary>Reads the apps once (the start of the measured interval), then until none is running or the time is up.</summary>
        private void Wait(SteamLocal steam, List<SteamLibraryFolder> libraries, List<long> appIds, TimeSpan wait)
        {
            var until = DateTime.UtcNow + wait;
            foreach (var appId in appIds)
            {
                var manifest = steam.FindManifest(appId, libraries);
                if (manifest != null)
                {
                    progress.Observe(manifest);
                }
            }

            while (DateTime.UtcNow < until)
            {
                if (appIds.All(id => !StillRunning(steam, libraries, id)))
                {
                    return;
                }

                var left = until - DateTime.UtcNow;
                System.Threading.Thread.Sleep(left < pollInterval ? (left > TimeSpan.Zero ? left : TimeSpan.Zero) : pollInterval);
            }
        }

        private static bool StillRunning(SteamLocal steam, List<SteamLibraryFolder> libraries, long appId)
        {
            try
            {
                return steam.FindManifest(appId, libraries)?.IsUpdating == true;
            }
            catch (Exception e) when (e is System.IO.IOException || e is UnauthorizedAccessException || e is FormatException)
            {
                // Steam rewrites the manifest while it works; a read that fails mid-write is not the end of the install.
                return true;
            }
        }

        private static JObject SteamStatus(SteamLocal steam, List<SteamLibraryFolder> libraries, List<string> log, long appId, InstallProgress progress)
        {
            var status = new JObject { ["app_id"] = appId };
            var manifest = steam.FindManifest(appId, libraries);
            if (manifest == null)
            {
                status["state"] = "not installed (no app manifest in any Steam library)";
            }
            else
            {
                status["state_flags"] = manifest.StateFlags;
                status["state"] = string.Join(", ", manifest.StateNames);
                status["installed"] = manifest.IsFullyInstalled;
                status["library"] = manifest.Library?.Path;
                if (manifest.BytesToDownload > 0)
                {
                    status["bytes_downloaded"] = manifest.BytesDownloaded ?? 0;
                    status["bytes_to_download"] = manifest.BytesToDownload;
                    status["download_percent"] = Math.Round(100.0 * (manifest.BytesDownloaded ?? 0) / manifest.BytesToDownload.Value, 1);
                }

                if (manifest.SizeOnDisk > 0)
                {
                    status["size_on_disk_gb"] = GameControlTool.Gigabytes(manifest.SizeOnDisk.Value);
                }

                status["progress"] = progress.Observe(manifest);
            }

            var last = SteamLocal.LinesAbout(log, appId, 1).FirstOrDefault();
            if (last != null)
            {
                status["last_log_line"] = last;
            }

            return status;
        }
    }
}
