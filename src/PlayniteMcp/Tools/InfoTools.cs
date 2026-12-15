using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tools
{
    /// <summary>Describes this Playnite installation, so two machines can be compared.</summary>
    public class GetPlayniteInfoTool : IMcpTool
    {
        public static readonly string[] Sections = { "app", "settings", "addons", "libraries" };

        private static readonly JObject schema = new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["sections"] = new JObject
                {
                    ["type"] = "array",
                    ["items"] = new JObject { ["type"] = "string", ["enum"] = new JArray(Sections) },
                    ["description"] = "Default: all."
                }
            }
        };

        private readonly IPlayniteAPI api;

        public GetPlayniteInfoTool(IPlayniteAPI api)
        {
            this.api = api;
        }

        public string Name => "get_playnite_info";

        public string Description =>
            "This Playnite installation: version, mode, settings (themes, language, startup, import and update options; " +
            "settings.enabled lists the on/off options that are on), installed extensions with versions and disabled state, " +
            "and library plugins with game counts. Use it to compare Playnite on different machines.";

        public JObject InputSchema => schema;

        public object Execute(JObject arguments)
        {
            var wanted = Args.StringList(arguments, "sections") ?? Sections.ToList();
            var unknown = wanted.Where(s => !Sections.Contains(s, StringComparer.OrdinalIgnoreCase)).ToList();
            if (unknown.Count > 0)
            {
                throw new McpToolException($"Unknown section(s): {string.Join(", ", unknown)}. Valid: {string.Join(", ", Sections)}.");
            }

            var result = new JObject();
            foreach (var section in Sections.Where(s => wanted.Contains(s, StringComparer.OrdinalIgnoreCase)))
            {
                try
                {
                    result[section] = Section(section);
                }
                catch (Exception e)
                {
                    result[section + "_error"] = e.Message;
                }
            }

            return result;
        }

        private JToken Section(string name)
        {
            switch (name)
            {
                case "app": return App();
                case "settings": return Settings();
                case "addons": return Addons();
                default: return Libraries();
            }
        }

        private JObject App()
        {
            var info = api.ApplicationInfo;
            var app = new JObject();
            LibraryIndex.AddIfSet(app, "version", info.ApplicationVersion?.ToString());
            app["mode"] = info.Mode.ToString().ToLowerInvariant();
            AddIfTrue(app, "portable", info.IsPortable);
            AddIfTrue(app, "offline", info.InOfflineMode);
            return app;
        }

        private JObject Settings()
        {
            var s = api.ApplicationSettings;
            var settings = new JObject();
            LibraryIndex.AddIfSet(settings, "desktop_theme", s.DesktopTheme);
            LibraryIndex.AddIfSet(settings, "fullscreen_theme", s.FullscreenTheme);
            LibraryIndex.AddIfSet(settings, "language", s.Language);
            LibraryIndex.AddIfSet(settings, "font", s.FontFamilyName);
            settings["playtime_import"] = PresetFormat.Snake(s.PlaytimeImportMode.ToString());
            settings["age_rating_org"] = s.AgeRatingOrgPriority.ToString();

            var status = s.CompletionStatus?.DefaultStatus ?? Guid.Empty;
            if (status != Guid.Empty)
            {
                settings["default_completion_status"] = api.Database.CompletionStatuses.Get(status)?.Name ?? $"(unknown {status})";
            }

            // UpdateLibStartup is only true for "on every startup", not for the daily or weekly checks.
            var flags = new[]
            {
                Tuple.Create("library_update_every_startup", s.UpdateLibStartup),
                Tuple.Create("download_metadata_on_import", s.DownloadMetadataOnImport),
                Tuple.Create("start_in_fullscreen", s.StartInFullscreen),
                Tuple.Create("start_minimized", s.StartMinimized),
                Tuple.Create("start_on_boot", s.StartOnBoot),
                Tuple.Create("tray", s.EnableTray),
                Tuple.Create("minimize_to_tray", s.MinimizeToTray),
                Tuple.Create("close_to_tray", s.CloseToTray),
                Tuple.Create("async_image_loading", s.AsyncImageLoading),
                Tuple.Create("disable_hw_acceleration", s.DisableHwAcceleration),
                Tuple.Create("discord_presence", s.DiscordPresenceEnabled)
            };
            settings["enabled"] = new JArray(flags.Where(f => f.Item2).Select(f => f.Item1));
            return settings;
        }

        private JArray Addons()
        {
            var disabled = new HashSet<string>(api.Addons?.DisabledAddons ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            var manifests = GetLibraryHealthTool.GetInstalledAddons(api);
            var rows = new JArray();
            foreach (var addon in manifests)
            {
                var row = new JObject { ["id"] = addon.Id };
                if (addon.Name != addon.Id)
                {
                    LibraryIndex.AddIfSet(row, "name", addon.Name);
                }

                LibraryIndex.AddIfSet(row, "version", addon.Version);
                LibraryIndex.AddIfSet(row, "type", addon.Type);
                AddIfTrue(row, "disabled", disabled.Contains(addon.Id));
                rows.Add(row);
            }

            // Playnite's own list also has add-ons loaded from developer paths, whose manifests are elsewhere.
            var found = new HashSet<string>(manifests.Select(a => a.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var id in (api.Addons?.Addons ?? new List<string>()).Where(id => !string.IsNullOrEmpty(id) && !found.Contains(id)).Distinct())
            {
                var row = new JObject { ["id"] = id };
                AddIfTrue(row, "disabled", disabled.Contains(id));
                rows.Add(row);
            }

            return rows;
        }

        private JArray Libraries()
        {
            var counts = LibraryIndex.Snapshot(api.Database.Games).GroupBy(g => g.PluginId).ToDictionary(g => g.Key, g => g.Count());
            var plugins = (api.Addons?.Plugins ?? new List<Plugin>()).OfType<LibraryPlugin>().ToList();
            var rows = new List<JObject>();
            foreach (var plugin in plugins.GroupBy(p => p.Id).Select(g => g.First()))
            {
                rows.Add(new JObject
                {
                    ["name"] = plugin.Name,
                    ["id"] = plugin.Id.ToString(),
                    ["games"] = counts.TryGetValue(plugin.Id, out var count) ? count : 0
                });
            }

            if (counts.TryGetValue(Guid.Empty, out var manual))
            {
                rows.Add(new JObject { ["name"] = "Playnite", ["games"] = manual });
            }

            // Games of a library add-on that is no longer installed or failed to load.
            var known = new HashSet<Guid>(plugins.Select(p => p.Id)) { Guid.Empty };
            foreach (var orphan in counts.Where(c => !known.Contains(c.Key)))
            {
                rows.Add(new JObject { ["name"] = "(not loaded)", ["id"] = orphan.Key.ToString(), ["games"] = orphan.Value });
            }

            return new JArray(rows.OrderByDescending(r => (int)r["games"]).ThenBy(r => (string)r["name"], StringComparer.OrdinalIgnoreCase));
        }

        internal static void AddIfTrue(JObject obj, string key, bool value)
        {
            if (value)
            {
                obj[key] = true;
            }
        }
    }

    /// <summary>Games that are running, launching, installing or uninstalling right now.</summary>
    public class GetRunningGameTool : IMcpTool
    {
        private readonly IPlayniteAPI api;

        private readonly LibraryUpdates libraryUpdates;

        public GetRunningGameTool(IPlayniteAPI api, LibraryUpdates libraryUpdates = null)
        {
            this.api = api;
            this.libraryUpdates = libraryUpdates;
        }

        public string Name => "get_running_game";

        public string Description =>
            "Games Playnite is running, launching, installing or uninstalling right now; 'playing' is true when one is " +
            "running or launching. Check it before anything that would disturb the user's game. last_activity of a running " +
            "game is when it started. 'library_update' shows a running library update and the last one update_library started.";

        public JObject InputSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject()
        };

        public object Execute(JObject arguments)
        {
            var active = LibraryIndex.Snapshot(api.Database.Games)
                .Select(g => new { Game = g, State = State(g) })
                .Where(x => x.State != null)
                .OrderByDescending(x => x.Game.LastActivity)
                .ToList();

            var sources = active.Count == 0 ? null : new LibraryIndex(api.Database);
            var rows = new JArray();
            foreach (var x in active)
            {
                var row = new JObject
                {
                    ["id"] = x.Game.Id.ToString(),
                    ["name"] = x.Game.Name,
                    ["state"] = x.State
                };
                LibraryIndex.AddIfSet(row, "source", sources.Name(ValueField.Sources, x.Game));
                LibraryIndex.AddIfSet(row, "last_activity", x.Game.LastActivity?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
                rows.Add(row);
            }

            var result = new JObject
            {
                ["playing"] = active.Any(x => x.State == "running" || x.State == "launching"),
                ["games"] = rows
            };
            var update = libraryUpdates == null ? null : PresetFormat.OnUiThread(api, () => libraryUpdates.Describe(api));
            if (update != null)
            {
                result["library_update"] = update;
            }

            return result;
        }

        private static string State(Game game) =>
            game.IsRunning ? "running" :
            game.IsLaunching ? "launching" :
            game.IsInstalling ? "installing" :
            game.IsUninstalling ? "uninstalling" : null;
    }

    /// <summary>Emulators, their profiles and the game scanners that import ROMs with them.</summary>
    public class ListEmulatorsTool : IMcpTool
    {
        public const int MaxText = 300;
        private static readonly TimeSpan PathCheckTime = TimeSpan.FromSeconds(3);

        private const string PlayniteDir = "{PlayniteDir}";
        private const string EmulatorDir = "{EmulatorDir}";

        private readonly IPlayniteAPI api;

        public ListEmulatorsTool(IPlayniteAPI api)
        {
            this.api = api;
        }

        public string Name => "list_emulators";

        public string Description =>
            "Emulators configured in Playnite: install folder found or not, built-in and custom profiles with their platforms " +
            "(custom ones with executable and arguments), and the game scanners that import ROMs with them.";

        public JObject InputSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["emulator"] = new JObject { ["type"] = "string", ["description"] = "Only emulators whose name contains this." }
            }
        };

        public object Execute(JObject arguments)
        {
            var query = LibraryIndex.SearchableQuery(Args.String(arguments, "emulator"), "emulator");
            var db = api.Database;
            var all = LibraryIndex.Snapshot(db.Emulators ?? Enumerable.Empty<Emulator>()).Where(e => e != null).ToList();
            var emulators = all
                .Where(e => query == null || LibraryIndex.ContainsText(e.Name, query))
                .OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            var ids = new HashSet<Guid>(emulators.Select(e => e.Id));
            var scanners = LibraryIndex.Snapshot(db.GameScanners ?? Enumerable.Empty<GameScannerConfig>())
                .Where(s => s != null && (query == null || ids.Contains(s.EmulatorId)))
                .OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            var platforms = LibraryIndex.Snapshot(db.Platforms).Where(p => p != null).ToList();
            var platformNames = platforms.GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First().Name);
            var specNames = platforms.Where(p => !string.IsNullOrEmpty(p.SpecificationId))
                .GroupBy(p => p.SpecificationId).ToDictionary(g => g.Key, g => g.First().Name);
            var byId = all.GroupBy(e => e.Id).ToDictionary(g => g.Key, g => g.First());

            // Folders can be on network drives or removed cards; check them together, with a time limit.
            var emulatorDirs = emulators.Select(e => Expand(e.InstallDir, null)).ToList();
            var scannerDirs = scanners.Select(s => Expand(s.Directory, byId.TryGetValue(s.EmulatorId, out var e) ? e.InstallDir : null)).ToList();
            var exists = PathsExist(emulatorDirs.Concat(scannerDirs));

            var rows = new JArray();
            for (var i = 0; i < emulators.Count; i++)
            {
                var emulator = emulators[i];
                var row = new JObject { ["name"] = emulator.Name, ["id"] = emulator.Id.ToString() };
                LibraryIndex.AddIfSet(row, "builtin", emulator.BuiltInConfigId);
                row["install_dir"] = Existence(emulatorDirs[i], exists);

                var definition = string.IsNullOrEmpty(emulator.BuiltInConfigId) ? null : api.Emulation?.GetEmulator(emulator.BuiltInConfigId);
                var profiles = new JArray();
                foreach (var profile in emulator.BuiltinProfiles ?? Enumerable.Empty<BuiltInEmulatorProfile>())
                {
                    if (profile == null)
                    {
                        continue;
                    }

                    var p = Profile(profile);
                    if (profile.BuiltInProfileName != profile.Name)
                    {
                        LibraryIndex.AddIfSet(p, "builtin_profile", profile.BuiltInProfileName);
                    }

                    var specs = definition?.Profiles?.FirstOrDefault(d => d?.Name == profile.BuiltInProfileName)?.Platforms;
                    LibraryIndex.AddIfSet(p, "platforms", specs?.Where(id => !string.IsNullOrEmpty(id))
                        .Select(id => specNames.TryGetValue(id, out var name) ? name : api.Emulation?.GetPlatform(id)?.Name ?? id)
                        .ToList());
                    if (profile.OverrideDefaultArgs)
                    {
                        p["args"] = Truncate(profile.CustomArguments) ?? "";
                    }

                    AddScripts(p, profile);
                    profiles.Add(p);
                }

                foreach (var profile in emulator.CustomProfiles ?? Enumerable.Empty<CustomEmulatorProfile>())
                {
                    if (profile == null)
                    {
                        continue;
                    }

                    var p = Profile(profile);
                    p["custom"] = true;
                    LibraryIndex.AddIfSet(p, "platforms", profile.Platforms?
                        .Select(id => platformNames.TryGetValue(id, out var name) ? name : $"(unknown {id})")
                        .ToList());
                    LibraryIndex.AddIfSet(p, "exe", Truncate(profile.Executable));
                    LibraryIndex.AddIfSet(p, "args", Truncate(profile.Arguments));
                    LibraryIndex.AddIfSet(p, "extensions", profile.ImageExtensions?.Where(x => !string.IsNullOrEmpty(x)).ToList());
                    AddScripts(p, profile);
                    profiles.Add(p);
                }

                if (profiles.Count > 0)
                {
                    row["profiles"] = profiles;
                }

                rows.Add(row);
            }

            var scannerRows = new JArray();
            for (var i = 0; i < scanners.Count; i++)
            {
                var scanner = scanners[i];
                var row = new JObject { ["name"] = scanner.Name };
                if (byId.TryGetValue(scanner.EmulatorId, out var emulator))
                {
                    row["emulator"] = emulator.Name;
                    var profile = string.IsNullOrEmpty(scanner.EmulatorProfileId) ? null : emulator.GetProfile(scanner.EmulatorProfileId);
                    LibraryIndex.AddIfSet(row, "profile", profile?.Name ?? (string.IsNullOrEmpty(scanner.EmulatorProfileId) ? null : $"(unknown {scanner.EmulatorProfileId})"));
                }
                else
                {
                    row["emulator"] = $"(unknown {scanner.EmulatorId})";
                }

                LibraryIndex.AddIfSet(row, "dir", scanner.Directory);
                var found = Existence(scannerDirs[i], exists);
                if (found != "found")
                {
                    row["dir_state"] = found;
                }

                if (scanner.OverridePlatformId != Guid.Empty)
                {
                    row["platform"] = platformNames.TryGetValue(scanner.OverridePlatformId, out var name) ? name : $"(unknown {scanner.OverridePlatformId})";
                }

                if (!scanner.InGlobalUpdate)
                {
                    row["manual_only"] = true;
                }

                scannerRows.Add(row);
            }

            var result = new JObject { ["emulators"] = rows };
            if (scannerRows.Count > 0)
            {
                result["scanners"] = scannerRows;
            }

            return result;
        }

        private static JObject Profile(EmulatorProfile profile)
        {
            var p = new JObject();
            LibraryIndex.AddIfSet(p, "name", profile.Name);
            LibraryIndex.AddIfSet(p, "id", profile.Id);
            return p;
        }

        /// <summary>Which scripts a profile runs; their text can hold anything, so it is not returned.</summary>
        private static void AddScripts(JObject p, EmulatorProfile profile)
        {
            var scripts = new List<string>();
            if (profile is CustomEmulatorProfile custom && !string.IsNullOrWhiteSpace(custom.StartupScript))
            {
                scripts.Add("startup");
            }

            if (!string.IsNullOrWhiteSpace(profile.PreScript))
            {
                scripts.Add("pre");
            }

            if (!string.IsNullOrWhiteSpace(profile.PostScript))
            {
                scripts.Add("post");
            }

            if (!string.IsNullOrWhiteSpace(profile.ExitScript))
            {
                scripts.Add("exit");
            }

            LibraryIndex.AddIfSet(p, "scripts", scripts);
        }

        /// <summary>Playnite's PlaynitePaths.ExpandVariables for {PlayniteDir} and {EmulatorDir}.</summary>
        private string Expand(string path, string emulatorDir)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            var playnite = api.Paths?.ApplicationPath ?? "";
            emulatorDir = emulatorDir?.Replace(PlayniteDir, playnite);
            return path.Replace(PlayniteDir, playnite).Replace(EmulatorDir, emulatorDir ?? "");
        }

        private static Dictionary<string, bool?> PathsExist(IEnumerable<string> paths)
        {
            var checks = paths
                .Where(p => p != null)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToDictionary(p => p, p => Task.Run(() => Directory.Exists(p)), StringComparer.OrdinalIgnoreCase);
            try
            {
                Task.WaitAll(checks.Values.ToArray(), PathCheckTime);
            }
            catch (AggregateException)
            {
                // Directory.Exists does not throw; a failed check counts as unknown below.
            }

            return checks.ToDictionary(
                c => c.Key,
                c => c.Value.Status == TaskStatus.RanToCompletion ? c.Value.Result : (bool?)null,
                StringComparer.OrdinalIgnoreCase);
        }

        private static string Existence(string path, Dictionary<string, bool?> exists)
        {
            if (path == null)
            {
                return "not set";
            }

            var found = exists[path];
            return found == null ? "check timed out" : found.Value ? "found" : "missing";
        }

        private static string Truncate(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= MaxText)
            {
                return text;
            }

            return text.Substring(0, MaxText) + "...";
        }
    }
}
