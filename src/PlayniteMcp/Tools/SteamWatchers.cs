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
    /// One instance for the plugin's lifetime: restarting the server (saving settings) keeps watching and only hands over
    /// the new gate; closing Playnite stops every watcher.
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
        private readonly HashSet<Guid> pendingPlayniteCalls = new HashSet<Guid>();
        private bool stopped;
        private volatile WriteGate gate;

        public SteamWatchers(IPlayniteAPI api, SteamLocal steam, WriteGate gate)
        {
            Api = api;
            Steam = steam;
            Gate = gate;
        }

        internal IPlayniteAPI Api { get; }
        internal SteamLocal Steam { get; }

        /// <summary>The current server's gate; finished watchers journal through it. Replaced when the server restarts.</summary>
        public WriteGate Gate
        {
            get => gate;
            set => gate = value ?? WriteGate.Unrestricted();
        }

        /// <summary>
        /// Marks a game as having a Playnite install, uninstall or start request queued or running on the UI thread. Playnite
        /// only sets IsInstalling/IsUninstalling/IsLaunching after its dialogs close, and a dialog's message loop still runs
        /// queued work, so without this a repeated call would ask Playnite again. False when one is already pending.
        /// </summary>
        public bool TryBeginPlayniteCall(Guid gameId)
        {
            lock (sync)
            {
                return pendingPlayniteCalls.Add(gameId);
            }
        }

        public void EndPlayniteCall(Guid gameId)
        {
            lock (sync)
            {
                pendingPlayniteCalls.Remove(gameId);
            }
        }

        public bool HasPendingPlayniteCall(Guid gameId)
        {
            lock (sync)
            {
                return pendingPlayniteCalls.Contains(gameId);
            }
        }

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

        /// <summary>
        /// Starts watching a game; null when Playnite is closing. Call on Playnite's UI thread. <paramref name="logOffset"/> is
        /// content_log.txt's length from before steam.exe was run, so lines Steam writes right away are not missed.
        /// </summary>
        public SteamWatcher Watch(Guid gameId, string name, long appId, WatchKind kind, string tool, string callId, long? logOffset = null)
        {
            SteamWatcher watcher;
            lock (sync)
            {
                if (stopped || active.ContainsKey(gameId))
                {
                    return null;
                }

                watcher = new SteamWatcher(this, gameId, name, appId, kind, tool, callId, logOffset);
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
        /// when it shuts down. Steam keeps going; Playnite's next library update picks up the result. Only for Playnite
        /// closing: a server restart keeps the watchers.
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
                        watcher.Complete(WatchOutcome.Stopped, null, "Playnite closed while watching; Steam continues on its own.");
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

        /// <summary>Checks in a row that found no manifest (or, uninstalling, no installed one); one alone may be a bad read.</summary>
        private int goneChecks;

        /// <summary>How many checks in a row must find the manifest gone before the watcher believes it.</summary>
        public const int GoneChecksNeeded = 2;

        // Only read and written on Playnite's UI thread.
        private bool completed;

        internal SteamWatcher(SteamWatchers owner, Guid gameId, string name, long appId, WatchKind kind, string tool, string callId, long? logOffset = null)
        {
            this.owner = owner;
            GameId = gameId;
            Name = name;
            AppId = appId;
            Kind = kind;
            Tool = tool;
            CallId = callId;
            Started = owner.Steam.Client.UtcNow;
            if (logOffset != null)
            {
                this.logOffset = logOffset.Value;
                return;
            }

            try
            {
                this.logOffset = owner.Steam.LogLength();
            }
            catch (Exception e) when (e is System.IO.IOException || e is UnauthorizedAccessException)
            {
                this.logOffset = 0;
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

        /// <summary>Polls on a timer-driven async loop, so no thread is held while waiting (an install can take hours).</summary>
        internal void Run() => Task.Run(Loop);

        private async Task Loop()
        {
            CancellationToken token;
            try
            {
                token = cancel.Token;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (Poll())
                    {
                        return;
                    }

                    if (!await owner.Steam.Client.Delay(Interval, token).ConfigureAwait(false))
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
            finally
            {
                lock (cancel)
                {
                    disposed = true;
                    cancel.Dispose();
                }
            }
        }

        private bool disposed;

        internal void Cancel()
        {
            lock (cancel)
            {
                if (!disposed)
                {
                    cancel.Cancel();
                }
                else
                {
                    canceledAfterLoop = true;
                }
            }
        }

        private bool canceledAfterLoop;

        private bool IsCanceled
        {
            get
            {
                lock (cancel)
                {
                    return canceledAfterLoop || (!disposed && cancel.IsCancellationRequested);
                }
            }
        }

        /// <summary>Checks Steam's files once; true when the watcher has finished (Playnite's game is then updated).</summary>
        public bool Poll()
        {
            if (IsCanceled)
            {
                return true;
            }

            var steam = owner.Steam;
            AppManifest manifest = null;
            var lines = new List<string>();

            // Whether the manifest's presence and content are known: a manifest Steam is writing or holds open is neither
            // absent nor final, so that check is skipped and the next one decides.
            var manifestKnown = false;
            try
            {
                manifest = steam.FindManifest(AppId, steam.Libraries(), out var unreadable);
                manifestKnown = !unreadable;
            }
            catch (Exception e) when (e is System.IO.IOException || e is UnauthorizedAccessException || e is FormatException)
            {
                logger.Debug($"Playnite MCP: could not read Steam's libraries for app {AppId}: {e.Message}");
            }

            try
            {
                lines = steam.ReadLog(ref logOffset);
            }
            catch (Exception e) when (e is System.IO.IOException || e is UnauthorizedAccessException)
            {
                // Steam may be writing the file; the offset is unchanged, so these lines are read next time.
                logger.Debug($"Playnite MCP: could not read Steam's content log for app {AppId}: {e.Message}");
            }

            WatchOutcome? outcome = null;
            string detail = null;
            if (Kind == WatchKind.Install)
            {
                var failure = SteamLocal.InstallFailure(lines, AppId);
                if (manifestKnown && manifest != null && manifest.IsFullyInstalled)
                {
                    outcome = WatchOutcome.Installed;
                }
                else if (failure != null)
                {
                    outcome = failure.IndexOf("Failed installing", StringComparison.Ordinal) >= 0 ? WatchOutcome.Failed : WatchOutcome.Canceled;
                    detail = failure;
                }
                else if (manifestKnown)
                {
                    manifestSeen |= manifest != null;
                    goneChecks = manifest == null && manifestSeen ? goneChecks + 1 : 0;
                    if (goneChecks >= GoneChecksNeeded)
                    {
                        outcome = WatchOutcome.Canceled;
                        detail = "Steam removed the app's manifest: the install was canceled.";
                    }
                }
            }
            else if (manifestKnown)
            {
                // The Steam add-on's rule: a game is installed while a manifest has the FullyInstalled flag.
                goneChecks = manifest == null || !manifest.HasInstalledFlag ? goneChecks + 1 : 0;
                if (goneChecks >= GoneChecksNeeded)
                {
                    outcome = WatchOutcome.Uninstalled;
                }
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
                    if (outcome == WatchOutcome.Installed && !HasGameFolder(installDirectory))
                    {
                        // The Steam add-on leaves out installs without a folder and soundtracks (SteamLocalService
                        // GetInstalledGamesFromFolder), so marking it installed would be undone at the next library update.
                        entry["event"] = "installed_without_folder";
                        entry["detail"] = string.IsNullOrEmpty(installDirectory)
                            ? "Steam reports the app installed, but its folder was not found; Playnite's next Steam library update decides."
                            : $"Steam installed it under steamapps\\music ({installDirectory}), which the Steam add-on does not treat as a game.";
                    }
                    else if (outcome == WatchOutcome.Installed)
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

        private static bool HasGameFolder(string directory) =>
            !string.IsNullOrEmpty(directory) && directory.IndexOf(@"steamapps\music", StringComparison.OrdinalIgnoreCase) < 0;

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
