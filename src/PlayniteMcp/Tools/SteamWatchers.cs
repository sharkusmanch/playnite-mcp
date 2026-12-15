using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Playnite.SDK;

namespace PlayniteMcp.Tools
{
    public enum WatchKind
    {
        Install,
        Uninstall
    }

    /// <summary>
    /// Follows Steam installs and uninstalls that install_game and uninstall_game started with steam.exe console commands.
    /// Playnite's Steam add-on only watches the installs it started itself, so without this Playnite would not notice until
    /// its next library update. Each watcher polls like the add-on's own (SteamGameController.cs) and, when Steam is done,
    /// updates the game on Playnite's UI thread the way Playnite does when a game controller reports it (GamesEditor.cs).
    /// One instance per server run: stopping the server stops every watcher.
    /// </summary>
    public class SteamWatchers
    {
        public static readonly TimeSpan InstallPollInterval = TimeSpan.FromSeconds(10);
        public static readonly TimeSpan InstallTimeout = TimeSpan.FromHours(6);
        public static readonly TimeSpan UninstallPollInterval = TimeSpan.FromSeconds(5);
        public static readonly TimeSpan UninstallTimeout = TimeSpan.FromMinutes(5);

        private static readonly ILogger logger = LogManager.GetLogger();

        private readonly object sync = new object();
        private readonly Dictionary<Guid, SteamWatcher> active = new Dictionary<Guid, SteamWatcher>();
        private bool stopped;

        public SteamWatchers(IPlayniteAPI api, SteamLocal steam, WriteGate gate)
        {
            Api = api;
            Steam = steam;
            Gate = gate ?? WriteGate.Unrestricted();
        }

        internal IPlayniteAPI Api { get; }
        internal SteamLocal Steam { get; }
        internal WriteGate Gate { get; }

        /// <summary>False to create watchers without running their loop, so tests can call <see cref="SteamWatcher.Poll"/>.</summary>
        public bool RunLoops { get; set; } = true;

        public SteamWatcher Get(Guid gameId)
        {
            lock (sync)
            {
                return active.TryGetValue(gameId, out var watcher) ? watcher : null;
            }
        }

        public List<SteamWatcher> Active
        {
            get
            {
                lock (sync)
                {
                    return active.Values.ToList();
                }
            }
        }

        /// <summary>Starts watching a game; null when the server is stopping. Call on Playnite's UI thread.</summary>
        public SteamWatcher Watch(Guid gameId, string name, long appId, WatchKind kind, string tool, string callId)
        {
            SteamWatcher watcher;
            lock (sync)
            {
                if (stopped || active.ContainsKey(gameId))
                {
                    return null;
                }

                watcher = new SteamWatcher(this, gameId, name, appId, kind, tool, callId);
                active[gameId] = watcher;
            }

            if (RunLoops)
            {
                watcher.Run();
            }

            return watcher;
        }

        internal void Remove(SteamWatcher watcher)
        {
            lock (sync)
            {
                if (active.TryGetValue(watcher.GameId, out var current) && ReferenceEquals(current, watcher))
                {
                    active.Remove(watcher.GameId);
                }
            }
        }

        /// <summary>
        /// Stops every watcher and clears the installing/uninstalling flag they set, as Playnite does for its own controllers
        /// when it shuts down. Steam keeps going; Playnite's next library update picks up the result.
        /// </summary>
        public void StopAll()
        {
            List<SteamWatcher> watchers;
            lock (sync)
            {
                stopped = true;
                watchers = active.Values.ToList();
                active.Clear();
            }

            foreach (var watcher in watchers)
            {
                watcher.Cancel();
            }

            if (watchers.Count > 0)
            {
                OnUiThread(() =>
                {
                    foreach (var watcher in watchers)
                    {
                        watcher.Complete(WatchOutcome.Stopped, null, "The Playnite MCP server stopped watching; Steam continues on its own.");
                    }
                });
            }
        }

        /// <summary>Runs on Playnite's UI thread and never throws, so a failure cannot reach the UI thread or end a watcher's loop badly.</summary>
        internal void OnUiThread(Action action)
        {
            void Safe()
            {
                try
                {
                    action();
                }
                catch (Exception e)
                {
                    logger.Error(e, "Playnite MCP: updating a game after a Steam install or uninstall failed.");
                }
            }

            try
            {
                var dispatcher = Api.MainView.UIDispatcher;
                if (dispatcher.CheckAccess())
                {
                    Safe();
                }
                else
                {
                    dispatcher.Invoke(Safe);
                }
            }
            catch (Exception e)
            {
                // The dispatcher is shutting down.
                logger.Warn(e, "Playnite MCP: could not reach Playnite's UI thread to update a game.");
            }
        }
    }

    public enum WatchOutcome
    {
        Installed,
        Uninstalled,
        Failed,
        Canceled,
        TimedOut,
        Stopped
    }

    public class SteamWatcher
    {
        private static readonly ILogger logger = LogManager.GetLogger();

        private readonly SteamWatchers owner;
        private readonly CancellationTokenSource cancel = new CancellationTokenSource();
        private long logOffset;
        private bool manifestSeen;

        // Only read and written on Playnite's UI thread.
        private bool completed;

        internal SteamWatcher(SteamWatchers owner, Guid gameId, string name, long appId, WatchKind kind, string tool, string callId)
        {
            this.owner = owner;
            GameId = gameId;
            Name = name;
            AppId = appId;
            Kind = kind;
            Tool = tool;
            CallId = callId;
            Started = owner.Steam.Client.UtcNow;
            try
            {
                logOffset = owner.Steam.LogLength();
            }
            catch (Exception e) when (e is System.IO.IOException || e is UnauthorizedAccessException)
            {
                logOffset = 0;
            }
        }

        public Guid GameId { get; }
        public string Name { get; }
        public long AppId { get; }
        public WatchKind Kind { get; }
        public string Tool { get; }
        public string CallId { get; }
        public DateTime Started { get; }

        /// <summary>Set once the watcher has finished.</summary>
        public WatchOutcome? Outcome { get; private set; }

        public string Detail { get; private set; }

        public TimeSpan Interval => Kind == WatchKind.Install ? SteamWatchers.InstallPollInterval : SteamWatchers.UninstallPollInterval;

        public TimeSpan Timeout => Kind == WatchKind.Install ? SteamWatchers.InstallTimeout : SteamWatchers.UninstallTimeout;

        internal void Run()
        {
            var token = cancel.Token;
            Task.Run(() =>
            {
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        if (Poll())
                        {
                            return;
                        }

                        if (!owner.Steam.Client.Wait(Interval, token))
                        {
                            return;
                        }
                    }
                }
                catch (Exception e)
                {
                    logger.Error(e, $"Playnite MCP: watching the Steam {Kind.ToString().ToLowerInvariant()} of app {AppId} failed.");
                    owner.Remove(this);
                    owner.OnUiThread(() => Complete(WatchOutcome.Failed, null, "Watching Steam failed: " + e.Message));
                }
            }, token);
        }

        internal void Cancel() => cancel.Cancel();

        /// <summary>Checks Steam's files once; true when the watcher has finished (Playnite's game is then updated).</summary>
        public bool Poll()
        {
            if (cancel.IsCancellationRequested)
            {
                return true;
            }

            var steam = owner.Steam;
            AppManifest manifest = null;
            var lines = new List<string>();
            var readable = true;
            try
            {
                manifest = steam.FindManifest(AppId, steam.Libraries());
                lines = steam.ReadLog(ref logOffset);
            }
            catch (Exception e) when (e is System.IO.IOException || e is UnauthorizedAccessException || e is FormatException)
            {
                // Steam may be writing the file; read it again next time.
                logger.Debug($"Playnite MCP: could not read Steam's files for app {AppId}: {e.Message}");
                readable = false;
            }

            WatchOutcome? outcome = null;
            string detail = null;
            if (readable && Kind == WatchKind.Install)
            {
                manifestSeen |= manifest != null;
                var failure = SteamLocal.InstallFailure(lines, AppId);
                if (manifest != null && manifest.IsFullyInstalled)
                {
                    outcome = WatchOutcome.Installed;
                }
                else if (failure != null)
                {
                    outcome = failure.IndexOf("Failed installing", StringComparison.Ordinal) >= 0 ? WatchOutcome.Failed : WatchOutcome.Canceled;
                    detail = failure;
                }
                else if (manifest == null && manifestSeen)
                {
                    outcome = WatchOutcome.Canceled;
                    detail = "Steam removed the app's manifest: the install was canceled.";
                }
            }
            else if (readable && (manifest == null || !manifest.HasInstalledFlag))
            {
                // The Steam add-on's rule: a game is installed while a manifest has the FullyInstalled flag.
                outcome = WatchOutcome.Uninstalled;
            }

            if (outcome == null && steam.Client.UtcNow - Started >= Timeout)
            {
                outcome = WatchOutcome.TimedOut;
                detail = $"Steam did not finish within {(Kind == WatchKind.Install ? "6 hours" : "5 minutes")}; Playnite's next library update will pick up the result.";
            }

            if (outcome == null)
            {
                return false;
            }

            var directory = outcome == WatchOutcome.Installed ? steam.InstallDirectory(manifest) : null;
            owner.Remove(this);
            owner.OnUiThread(() => Complete(outcome.Value, manifest, detail, directory));
            return true;
        }

        /// <summary>Updates the game like Playnite does when a controller reports the result. Runs on the UI thread, once.</summary>
        internal void Complete(WatchOutcome outcome, AppManifest manifest, string detail, string installDirectory = null)
        {
            if (completed)
            {
                return;
            }

            completed = true;
            Outcome = outcome;
            Detail = detail;
            var entry = new JObject
            {
                ["time"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                ["tool"] = Tool,
                ["call"] = CallId,
                ["id"] = GameId.ToString(),
                ["name"] = Name,
                ["app_id"] = AppId,
                ["event"] = outcome.ToString().ToLowerInvariant(),
                // Not a change of its own: the call that started it was already counted.
                ["changes"] = 0
            };
            if (detail != null)
            {
                entry["detail"] = detail;
            }

            try
            {
                var game = owner.Api.Database.Games.Get(GameId);
                if (game == null)
                {
                    entry["error"] = "The game is no longer in the library.";
                    return;
                }

                if (Kind == WatchKind.Install)
                {
                    // GamesEditor.Controllers_Installed / Controllers_InstallationCancelled.
                    game.IsInstalling = false;
                    if (outcome == WatchOutcome.Installed)
                    {
                        game.IsInstalled = true;
                        game.InstallDirectory = installDirectory ?? string.Empty;
                        if (manifest?.SizeOnDisk > 0)
                        {
                            // Playnite scans the folder for this; Steam's own figure avoids reading a large game's files.
                            game.InstallSize = (ulong)manifest.SizeOnDisk.Value;
                        }

                        entry["install_directory"] = game.InstallDirectory;
                    }
                }
                else
                {
                    // GamesEditor.Controllers_Uninstalled; a stopped or timed-out uninstall only clears the flag.
                    game.IsUninstalling = false;
                    if (outcome == WatchOutcome.Uninstalled)
                    {
                        game.IsInstalled = false;
                        game.InstallDirectory = string.Empty;
                    }
                }

                owner.Api.Database.Games.Update(game);
            }
            catch (Exception e)
            {
                logger.Error(e, $"Playnite MCP: could not update {Name} after its Steam {Kind.ToString().ToLowerInvariant()}.");
                entry["error"] = e.Message;
            }
            finally
            {
                owner.Gate.Journal(new[] { entry });
                logger.Info($"Playnite MCP: Steam {Kind.ToString().ToLowerInvariant()} of {Name} ({AppId}): {outcome}.");
            }
        }

        public JObject Describe()
        {
            var result = new JObject
            {
                ["kind"] = Kind.ToString().ToLowerInvariant(),
                ["started"] = Started.ToString("o", CultureInfo.InvariantCulture),
                ["minutes_watched"] = Math.Round((owner.Steam.Client.UtcNow - Started).TotalMinutes, 1)
            };
            if (Outcome != null)
            {
                result["outcome"] = Outcome.ToString().ToLowerInvariant();
            }

            return result;
        }
    }
}
