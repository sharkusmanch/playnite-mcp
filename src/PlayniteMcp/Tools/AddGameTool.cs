using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Playnite.SDK;
using Playnite.SDK.Models;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tools
{
    /// <summary>
    /// add_game: adds a custom game (no library add-on), the way Playnite's "Add Game > Manually" and
    /// IGameDatabaseAPI.ImportGame do: a play action that runs a file, or an emulator with a ROM.
    /// It is a game-control tool because the game's play action later runs on the PC.
    /// </summary>
    public class AddGameTool : IMcpGameControlTool
    {
        public const int MaxNameLength = 200;
        public const int MaxTextLength = 1000;
        public const string Nothing = "No game was added.";

        public static readonly TimeSpan PathCheckTime = TimeSpan.FromSeconds(3);

        private static readonly ILogger logger = LogManager.GetLogger();

        private readonly IPlayniteAPI api;
        private readonly WriteGate gate;

        public AddGameTool(IPlayniteAPI api, WriteGate gate = null)
        {
            this.api = api;
            this.gate = gate ?? WriteGate.Unrestricted();
        }

        public string Name => "add_game";

        public string Description =>
            "Add a game to Playnite by hand, as a custom game (no library add-on): either a program to run ('path', with " +
            "optional 'arguments' and 'working_directory'), or an emulator ('emulator', 'emulator_profile', 'rom'; see " +
            "list_emulators). Paths must be full local paths that exist on the PC (not network paths). Refused if a game " +
            "with the same name exists, unless allow_duplicate. Nothing is started. Only when the user asks. To undo: " +
            "update_game_metadata installed: false, then remove_games.";

        public JObject InputSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["name"] = new JObject { ["type"] = "string", ["description"] = $"Game name, at most {MaxNameLength} characters." },
                ["platforms"] = new JObject
                {
                    ["type"] = "array",
                    ["items"] = new JObject { ["type"] = "string" },
                    ["description"] = "Existing platform names (list_values platforms), e.g. 'PC (Windows)'."
                },
                ["source"] = new JObject { ["type"] = "string", ["description"] = "Source name, e.g. 'itch.io'; created if new." },
                ["path"] = new JObject { ["type"] = "string", ["description"] = "File the play action runs (.exe, .bat, .lnk, ...)." },
                ["arguments"] = new JObject { ["type"] = "string", ["description"] = "Arguments for 'path'." },
                ["working_directory"] = new JObject { ["type"] = "string", ["description"] = "Working directory for 'path'; default its folder." },
                ["emulator"] = new JObject { ["type"] = "string", ["description"] = "Emulator name or id (list_emulators)." },
                ["emulator_profile"] = new JObject { ["type"] = "string", ["description"] = "Profile name or id; needed when the emulator has several." },
                ["rom"] = new JObject { ["type"] = "string", ["description"] = "ROM or image file for the emulator." },
                ["install_directory"] = new JObject { ["type"] = "string", ["description"] = "Game folder. Default: the folder of 'path' or 'rom'." },
                ["installed"] = new JObject { ["type"] = "boolean", ["description"] = "Default true; false adds it as not installed." },
                ["allow_duplicate"] = new JObject { ["type"] = "boolean", ["description"] = "Add even if a game with this name exists." }
            },
            ["required"] = new JArray("name")
        };

        private class Request
        {
            public string Name;
            public List<string> Platforms;
            public string Source;
            public string Path;
            public string Arguments;
            public string WorkingDirectory;
            public string Emulator;
            public string Profile;
            public string Rom;
            public string InstallDirectory;
            public bool Installed;
            public bool AllowDuplicate;
        }

        public object Execute(JObject arguments)
        {
            var request = Parse(arguments);

            // Off the UI thread: a removed card or a sleeping disk should not freeze Playnite.
            CheckPaths(request);

            return PresetFormat.OnUiThread(api, () => Add(request));
        }

        private static Request Parse(JObject args)
        {
            var name = Args.String(args, "name")?.Trim();
            if (string.IsNullOrEmpty(name))
            {
                throw new McpToolException($"'name' is required. {Nothing}");
            }

            if (name.Length > MaxNameLength)
            {
                throw new McpToolException($"'name' can be at most {MaxNameLength} characters. {Nothing}");
            }

            var request = new Request
            {
                Name = name,
                Platforms = Args.StringList(args, "platforms")?.Select(p => p?.Trim()).Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                Source = Text(args, "source", MaxNameLength),
                Path = LocalPath(args, "path"),
                Arguments = Text(args, "arguments", MaxTextLength),
                WorkingDirectory = LocalPath(args, "working_directory"),
                Emulator = Text(args, "emulator", MaxNameLength),
                Profile = Text(args, "emulator_profile", MaxNameLength),
                Rom = LocalPath(args, "rom"),
                InstallDirectory = LocalPath(args, "install_directory"),
                Installed = Args.Bool(args, "installed") ?? true,
                AllowDuplicate = Args.Bool(args, "allow_duplicate") ?? false
            };

            var program = request.Path != null || request.Arguments != null || request.WorkingDirectory != null;
            var emulated = request.Emulator != null || request.Profile != null || request.Rom != null;
            if (program && emulated)
            {
                throw new McpToolException($"Give either 'path' (a program) or 'emulator' and 'rom', not both. {Nothing}");
            }

            if (program && request.Path == null)
            {
                throw new McpToolException($"'arguments' and 'working_directory' need 'path'. {Nothing}");
            }

            if (emulated && (request.Emulator == null || request.Rom == null))
            {
                throw new McpToolException($"An emulated game needs both 'emulator' and 'rom'. {Nothing}");
            }

            if (request.Platforms?.Count > 10)
            {
                throw new McpToolException($"At most 10 platforms. {Nothing}");
            }

            return request;
        }

        private static string Text(JObject args, string key, int max)
        {
            var text = Args.String(args, key)?.Trim();
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            if (text.Length > max)
            {
                throw new McpToolException($"'{key}' can be at most {max} characters. {Nothing}");
            }

            return text;
        }

        /// <summary>A full path on a local drive letter. Network paths are refused: opening one sends the PC's credentials.</summary>
        private static string LocalPath(JObject args, string key)
        {
            var path = Text(args, key, 260)?.Replace('/', '\\');
            if (path == null)
            {
                return null;
            }

            bool Local(string p) => Regex.IsMatch(p, @"^[A-Za-z]:\\") && p.IndexOfAny(System.IO.Path.GetInvalidPathChars()) < 0 && p.IndexOf(':', 2) < 0;
            var message = $"'{key}' must be a full path on a drive of the PC, like C:\\Games\\Game\\game.exe. {Nothing}";
            if (!Local(path))
            {
                throw new McpToolException(message);
            }

            string full;
            try
            {
                full = System.IO.Path.GetFullPath(path);
            }
            catch (Exception e) when (e is ArgumentException || e is NotSupportedException || e is PathTooLongException)
            {
                throw new McpToolException($"'{key}' is not a valid path. {Nothing}");
            }

            // Normalizing can turn a device name (C:\x\CON) into a \\.\ path.
            return Local(full) ? full : throw new McpToolException(message);
        }

        private static void CheckPaths(Request request)
        {
            var checks = new[]
            {
                new { Key = "path", Path = request.Path, File = true },
                new { Key = "rom", Path = request.Rom, File = true },
                new { Key = "working_directory", Path = request.WorkingDirectory, File = false },
                new { Key = "install_directory", Path = request.InstallDirectory, File = false }
            }.Where(c => c.Path != null).ToList();

            foreach (var check in checks)
            {
                var task = Task.Run(() => check.File ? File.Exists(check.Path) : Directory.Exists(check.Path));
                bool exists;
                try
                {
                    exists = task.Wait(PathCheckTime) && task.Result;
                }
                catch (AggregateException)
                {
                    exists = false;
                }

                if (!task.IsCompleted)
                {
                    throw new McpToolException($"Checking '{check.Key}' ({check.Path}) took too long; is the drive connected? {Nothing}");
                }

                if (!exists)
                {
                    throw new McpToolException($"'{check.Key}': there is no {(check.File ? "file" : "folder")} {check.Path} on the PC. {Nothing}");
                }
            }
        }

        private JObject Add(Request request)
        {
            if (!gate.IsOpen)
            {
                throw new McpToolException(WriteTool.GateClosedMessage);
            }

            var db = api.Database;
            if (!request.AllowDuplicate)
            {
                var same = LibraryIndex.Snapshot(db.Games).FirstOrDefault(g => string.Equals(g.Name?.Trim(), request.Name, StringComparison.OrdinalIgnoreCase));
                if (same != null)
                {
                    throw new McpToolException($"The library already has '{same.Name}' (id {same.Id}). Set allow_duplicate to add another. {Nothing}");
                }
            }

            var platforms = new List<Platform>();
            foreach (var name in request.Platforms ?? new List<string>())
            {
                var platform = LibraryIndex.Snapshot(db.Platforms).FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new McpToolException($"There is no platform named '{name}'. list_values with field platforms shows them. {Nothing}");
                platforms.Add(platform);
            }

            Emulator emulator = null;
            EmulatorProfile profile = null;
            if (request.Emulator != null)
            {
                var emulators = LibraryIndex.Snapshot(db.Emulators).Where(e => e != null).ToList();
                emulator = emulators.FirstOrDefault(e => e.Id.ToString().Equals(request.Emulator, StringComparison.OrdinalIgnoreCase))
                    ?? emulators.FirstOrDefault(e => string.Equals(e.Name, request.Emulator, StringComparison.OrdinalIgnoreCase))
                    ?? throw new McpToolException($"There is no emulator '{request.Emulator}'. list_emulators shows them. {Nothing}");
                var profiles = emulator.AllProfiles?.Where(p => p != null).ToList() ?? new List<EmulatorProfile>();
                if (request.Profile != null)
                {
                    profile = profiles.FirstOrDefault(p => string.Equals(p.Id, request.Profile, StringComparison.OrdinalIgnoreCase))
                        ?? profiles.FirstOrDefault(p => string.Equals(p.Name, request.Profile, StringComparison.OrdinalIgnoreCase))
                        ?? throw new McpToolException($"'{emulator.Name}' has no profile '{request.Profile}'. Its profiles: {Names(profiles)}. {Nothing}");
                }
                else if (profiles.Count == 1)
                {
                    profile = profiles[0];
                }
                else
                {
                    throw new McpToolException(profiles.Count == 0
                        ? $"'{emulator.Name}' has no profiles; set one up in Playnite first. {Nothing}"
                        : $"'{emulator.Name}' has several profiles; give 'emulator_profile': {Names(profiles)}. {Nothing}");
                }
            }

            var existingSource = request.Source == null ? null
                : LibraryIndex.Snapshot(db.Sources).FirstOrDefault(s => string.Equals(s.Name, request.Source, StringComparison.InvariantCultureIgnoreCase));
            var newSource = request.Source != null && existingSource == null;
            var planned = newSource ? 2 : 1;
            if (planned > gate.Budget.Remaining)
            {
                throw new McpToolException(
                    $"This call would make {planned} change(s), but only {gate.Budget.Remaining} more are allowed in the next hour " +
                    $"(limit {gate.Budget.MaxChangesPerHour} per hour, set in the Playnite MCP Server settings). {Nothing}");
            }

            var game = new Game(request.Name)
            {
                PluginId = Guid.Empty,
                Added = DateTime.Now,
                IsInstalled = request.Installed,
                IncludeLibraryPluginAction = true,
                InstallDirectory = request.InstallDirectory
                    ?? ((request.Path ?? request.Rom) is string file ? System.IO.Path.GetDirectoryName(file) : null)
            };

            if (platforms.Count > 0)
            {
                game.PlatformIds = platforms.Select(p => p.Id).ToList();
            }

            if (request.Path != null)
            {
                game.GameActions = new ObservableCollection<GameAction>
                {
                    new GameAction
                    {
                        Name = "Play",
                        IsPlayAction = true,
                        Type = GameActionType.File,
                        Path = request.Path,
                        Arguments = request.Arguments,
                        WorkingDir = request.WorkingDirectory ?? System.IO.Path.GetDirectoryName(request.Path)
                    }
                };
            }
            else if (emulator != null)
            {
                game.GameActions = new ObservableCollection<GameAction>
                {
                    new GameAction
                    {
                        Name = "Play",
                        IsPlayAction = true,
                        Type = GameActionType.Emulator,
                        EmulatorId = emulator.Id,
                        EmulatorProfileId = profile.Id
                    }
                };
                game.Roms = new ObservableCollection<GameRom> { new GameRom(System.IO.Path.GetFileNameWithoutExtension(request.Rom), request.Rom) };
            }

            var callId = Guid.NewGuid().ToString("N").Substring(0, 12);
            JObject Entry() => new JObject
            {
                ["time"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                ["tool"] = Name,
                ["call"] = callId
            };

            GameSource created = null;
            try
            {
                if (existingSource != null)
                {
                    game.SourceId = existingSource.Id;
                }
                else if (newSource)
                {
                    created = new GameSource(request.Source);
                    db.Sources.Add(created);
                    game.SourceId = created.Id;
                }

                db.Games.Add(game);
            }
            catch (Exception e)
            {
                logger.Error(e, $"MCP add_game could not add '{request.Name}'.");
                if (created != null && db.Sources.Get(created.Id) != null)
                {
                    try
                    {
                        db.Sources.Remove(created.Id);
                    }
                    catch (Exception removeError)
                    {
                        logger.Error(removeError, $"MCP add_game could not remove the source it created, {created.Id}.");
                    }
                }

                throw new McpToolException($"Playnite could not add the game: {e.Message}. {Nothing}");
            }

            gate.Budget.Record(planned);
            var details = Details(game, request, platforms, emulator, profile);
            var journal = new List<JObject>();
            if (created != null)
            {
                var source = Entry();
                source["created_source"] = new JObject { ["id"] = created.Id.ToString(), ["name"] = created.Name };
                journal.Add(source);
            }

            var entry = Entry();
            entry["id"] = game.Id.ToString();
            entry["name"] = game.Name;
            entry["added"] = details;
            journal.Add(entry);
            gate.Journal(journal);

            return new JObject
            {
                ["added"] = new JObject { ["id"] = game.Id.ToString(), ["name"] = game.Name },
                ["game"] = details,
                ["note"] = "Nothing was started. fetch_metadata and update_game_metadata / set_game_image can fill in details and images."
            };
        }

        private static JObject Details(Game game, Request request, List<Platform> platforms, Emulator emulator, EmulatorProfile profile)
        {
            var details = new JObject { ["installed"] = game.IsInstalled };
            LibraryIndex.AddIfSet(details, "install_directory", game.InstallDirectory);
            if (platforms.Count > 0)
            {
                details["platforms"] = new JArray(platforms.Select(p => p.Name));
            }

            LibraryIndex.AddIfSet(details, "source", request.Source);
            if (request.Path != null)
            {
                var action = game.GameActions[0];
                var play = new JObject { ["path"] = action.Path };
                LibraryIndex.AddIfSet(play, "arguments", action.Arguments);
                LibraryIndex.AddIfSet(play, "working_directory", action.WorkingDir);
                details["play"] = play;
            }
            else if (emulator != null)
            {
                details["play"] = new JObject { ["emulator"] = emulator.Name, ["emulator_profile"] = profile.Name, ["rom"] = request.Rom };
            }

            return details;
        }

        private static string Names(List<EmulatorProfile> profiles) =>
            string.Join(", ", profiles.Select(p => $"'{p.Name}'"));
    }
}
