using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tools
{
    /// <summary>One member of Playnite's own code (Playnite.dll, not the SDK) that the library update depends on.</summary>
    public sealed class InternalMember
    {
        public string Type;
        public string Name;
        public bool IsStatic;

        /// <summary>Parameter type names for a method; null for a property.</summary>
        public string[] Parameters;

        /// <summary>The property type, or the method's return type.</summary>
        public string Returns;

        public bool IsMethod => Parameters != null;

        public override string ToString() =>
            IsMethod ? $"{Type}.{Name}({string.Join(", ", Parameters)}) : {Returns}" : $"{(IsStatic ? "static " : "")}{Type}.{Name} : {Returns}";
    }

    /// <summary>
    /// Runs Playnite's own library update, which the SDK does not offer, through its desktop and fullscreen view model:
    /// the same code as the "Update game library" menu, with its progress bar, metadata download for new games and
    /// add-on events. Everything it touches is listed in <see cref="Contract"/>; a test checks the list against the real
    /// Playnite.dll, so a Playnite update that changes any of it fails the build instead of the tool.
    /// </summary>
    public sealed class LibraryUpdater
    {
        public const string Application = "Playnite.PlayniteApplication";
        public const string MainModel = "Playnite.ViewModels.MainViewModelBase";
        public const string Settings = "Playnite.PlayniteSettings";

        public static readonly InternalMember[] Contract =
        {
            new InternalMember { Type = Application, Name = "Current", IsStatic = true, Returns = Application },
            new InternalMember { Type = Application, Name = "MainModelBase", Returns = MainModel },
            new InternalMember { Type = MainModel, Name = "UpdateLibrary", Parameters = new[] { "System.Boolean", "System.Boolean", "System.Boolean" }, Returns = "System.Threading.Tasks.Task" },
            new InternalMember { Type = MainModel, Name = "UpdateLibrary", Parameters = new[] { "Playnite.SDK.Plugins.LibraryPlugin" }, Returns = "System.Threading.Tasks.Task" },
            new InternalMember { Type = MainModel, Name = "GameAdditionAllowed", Returns = "System.Boolean" },
            new InternalMember { Type = MainModel, Name = "ProgressStatus", Returns = "System.String" },
            new InternalMember { Type = MainModel, Name = "AppSettings", Returns = Settings },
            new InternalMember { Type = Settings, Name = "DownloadMetadataOnImport", Returns = "System.Boolean" }
        };

        private readonly PropertyInfo current;
        private readonly PropertyInfo mainModelBase;
        private readonly MethodInfo updateAll;
        private readonly MethodInfo updatePlugin;
        private readonly PropertyInfo gameAdditionAllowed;
        private readonly PropertyInfo progressStatus;
        private readonly PropertyInfo appSettings;
        private readonly PropertyInfo downloadMetadata;

        private LibraryUpdater(Dictionary<InternalMember, MemberInfo> members)
        {
            current = (PropertyInfo)members[Contract[0]];
            mainModelBase = (PropertyInfo)members[Contract[1]];
            updateAll = (MethodInfo)members[Contract[2]];
            updatePlugin = (MethodInfo)members[Contract[3]];
            gameAdditionAllowed = (PropertyInfo)members[Contract[4]];
            progressStatus = (PropertyInfo)members[Contract[5]];
            appSettings = (PropertyInfo)members[Contract[6]];
            downloadMetadata = (PropertyInfo)members[Contract[7]];
        }

        /// <summary>
        /// Finds every member of <see cref="Contract"/>. <paramref name="typeByName"/> maps Playnite's type names to types
        /// (null for other names, which then match by full name). Throws <see cref="McpToolException"/> naming what is missing.
        /// </summary>
        public static LibraryUpdater Bind(Func<string, Type> typeByName)
        {
            var members = new Dictionary<InternalMember, MemberInfo>();
            var missing = new List<string>();
            foreach (var wanted in Contract)
            {
                var type = typeByName(wanted.Type);
                var member = type == null ? null : Find(type, wanted, typeByName);
                if (member == null)
                {
                    missing.Add(wanted.ToString());
                }
                else
                {
                    members[wanted] = member;
                }
            }

            if (missing.Count > 0)
            {
                throw new McpToolException(
                    "This Playnite version does not have the internal code update_library uses (it is not part of the SDK), so the " +
                    $"library update cannot be started from here. Missing: {string.Join("; ", missing)}. Update the Playnite MCP Server " +
                    "extension, or update the library in Playnite (Menu > Update game library).");
            }

            return new LibraryUpdater(members);
        }

        /// <summary>Binds to the Playnite.dll loaded in this process.</summary>
        public static LibraryUpdater BindToPlaynite()
        {
            var playnite = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Playnite");
            return Bind(name => playnite?.GetType(name, false));
        }

        private static MemberInfo Find(Type type, InternalMember wanted, Func<string, Type> typeByName)
        {
            var flags = BindingFlags.Public | (wanted.IsStatic ? BindingFlags.Static : BindingFlags.Instance);
            if (wanted.IsMethod)
            {
                return type.GetMethods(flags).FirstOrDefault(m =>
                    m.Name == wanted.Name &&
                    Is(m.ReturnType, wanted.Returns, typeByName) &&
                    m.GetParameters().Length == wanted.Parameters.Length &&
                    m.GetParameters().Select((p, i) => Is(p.ParameterType, wanted.Parameters[i], typeByName)).All(ok => ok));
            }

            var property = type.GetProperty(wanted.Name, flags);
            return property != null && property.CanRead && Is(property.PropertyType, wanted.Returns, typeByName) ? property : null;
        }

        private static bool Is(Type actual, string expected, Func<string, Type> typeByName)
        {
            var mapped = typeByName(expected);
            return mapped != null ? actual == mapped : actual.FullName == expected;
        }

        /// <summary>Playnite's main view model; null while Playnite is still starting. UI thread.</summary>
        public object Model()
        {
            var app = current.GetValue(null);
            return app == null ? null : mainModelBase.GetValue(app);
        }

        /// <summary>Playnite refuses a library update while another one (or a game import) runs. UI thread.</summary>
        public bool IsUpdating(object model) => !(bool)gameAdditionAllowed.GetValue(model);

        public string Status(object model) => progressStatus.GetValue(model) as string;

        public bool DownloadsMetadataOnImport(object model)
        {
            var settings = appSettings.GetValue(model);
            return settings != null && (bool)downloadMetadata.GetValue(settings);
        }

        /// <summary>Playnite's "Update game library": the given parts, then metadata for new games when asked. UI thread.</summary>
        public Task UpdateAll(object model, bool downloadMetadataForNewGames, bool libraries, bool emulated) =>
            Invoke(updateAll, model, downloadMetadataForNewGames, libraries, emulated);

        /// <summary>Playnite's per-library menu entry; uses Playnite's own metadata-on-import setting. UI thread.</summary>
        public Task UpdatePlugin(object model, LibraryPlugin plugin) => Invoke(updatePlugin, model, plugin);

        private static Task Invoke(MethodInfo method, object model, params object[] args)
        {
            try
            {
                return (Task)method.Invoke(model, args) ?? Task.CompletedTask;
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                throw;
            }
        }
    }

    /// <summary>The library update the tool started last, shared with get_running_game.</summary>
    public sealed class LibraryUpdates
    {
        public const int MaxListed = 25;

        private readonly object sync = new object();
        private readonly Lazy<LibraryUpdater> updater;
        private Run last;

        public LibraryUpdates(Func<LibraryUpdater> bind)
        {
            updater = new Lazy<LibraryUpdater>(bind, System.Threading.LazyThreadSafetyMode.PublicationOnly);
        }

        public LibraryUpdater Updater => updater.Value;

        public sealed class Run
        {
            public string Call;
            public string Scope;
            public DateTime Started;
            public Task Task;
            public DateTime? Finished;
            public List<Game> Added;
            public string Error;
        }

        public Run Last
        {
            get
            {
                lock (sync)
                {
                    return last;
                }
            }
        }

        public void Started(Run run)
        {
            lock (sync)
            {
                last = run;
            }
        }

        /// <summary>For get_running_game: Playnite's update state, or null if this Playnite cannot say. UI thread.</summary>
        public JObject Describe(IPlayniteAPI api)
        {
            LibraryUpdater bound;
            object model;
            try
            {
                bound = Updater;
                model = bound.Model();
            }
            catch (Exception)
            {
                return null;
            }

            var running = model != null && bound.IsUpdating(model);
            var run = Last;
            if (!running && run == null)
            {
                return null;
            }

            var json = new JObject { ["running"] = running };
            if (running)
            {
                LibraryIndex.AddIfSet(json, "status", bound.Status(model));
            }

            if (run != null)
            {
                json["last_started_here"] = Summary(run);
            }

            return json;
        }

        public static JObject Summary(Run run)
        {
            var json = new JObject
            {
                ["scope"] = run.Scope,
                ["started"] = run.Started.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            };
            if (run.Finished != null)
            {
                json["finished"] = run.Finished.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                AddedGames(json, run.Added);
            }

            if (run.Error != null)
            {
                json["error"] = run.Error;
            }

            return json;
        }

        public static void AddedGames(JObject json, List<Game> added)
        {
            if (added == null)
            {
                return;
            }

            json["games_added"] = added.Count;
            if (added.Count > 0)
            {
                json["added"] = new JArray(added.Take(MaxListed).Select(g => new JObject { ["id"] = g.Id.ToString(), ["name"] = g.Name }));
            }
        }
    }

    /// <summary>
    /// Starts Playnite's library update (import from library add-ons, emulator scanners), as the "Update game library"
    /// menu does. Playnite's SDK has no call for it, so this goes through Playnite's own code (see <see cref="LibraryUpdater"/>).
    /// </summary>
    public class UpdateLibraryTool : IMcpWriteTool
    {
        public const int MaxWaitSeconds = 300;

        private static readonly ILogger logger = LogManager.GetLogger();

        private readonly IPlayniteAPI api;
        private readonly WriteGate gate;
        private readonly LibraryUpdates updates;

        public UpdateLibraryTool(IPlayniteAPI api, WriteGate gate, LibraryUpdates updates)
        {
            this.api = api;
            this.gate = gate ?? WriteGate.Unrestricted();
            this.updates = updates;
        }

        public string Name => "update_library";

        public string Description =>
            "Run Playnite's library update (like Menu > Update game library): import new games and refresh install state from " +
            "library add-ons, and scan emulator folders. Default: every library and emulator scanner. Runs in the background " +
            "with Playnite's progress bar; 'wait_seconds' waits for it and lists the games it added. get_running_game shows progress.";

        public JObject InputSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["libraries"] = new JObject
                {
                    ["type"] = "array",
                    ["items"] = new JObject { ["type"] = "string" },
                    ["description"] = "Only these library add-ons (names or ids, as get_playnite_info lists them)."
                },
                ["emulated"] = new JObject { ["type"] = "boolean", ["description"] = "Run the emulator scanners too (default: true without 'libraries', false with)." },
                ["wait_seconds"] = new JObject { ["type"] = "integer", ["description"] = $"Wait up to this long for it to finish (default 0, max {MaxWaitSeconds})." }
            }
        };

        public object Execute(JObject arguments)
        {
            var requested = Args.StringList(arguments, "libraries");
            var emulated = Args.Bool(arguments, "emulated") ?? (requested == null || requested.Count == 0);
            var wait = Args.Int(arguments, "wait_seconds", 0, 0, MaxWaitSeconds);
            var updater = updates.Updater;
            var plugins = requested == null || requested.Count == 0 ? null : Libraries(requested);
            var scope = plugins == null
                ? (emulated ? "all libraries and emulator scanners" : "all libraries")
                : string.Join(", ", plugins.Select(p => p.Name)) + (emulated ? " and emulator scanners" : "");

            var run = PresetFormat.OnUiThread(api, () =>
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

                var model = updater.Model() ?? throw new McpToolException("Playnite is still starting. Try again in a moment.");
                if (updater.IsUpdating(model))
                {
                    var status = updater.Status(model);
                    throw new McpToolException("Playnite is already updating its library or importing games" +
                        (string.IsNullOrWhiteSpace(status) ? "" : $" ({status})") + ". Nothing new was started; get_running_game shows its progress.");
                }

                var started = new LibraryUpdates.Run
                {
                    Call = Guid.NewGuid().ToString("N").Substring(0, 12),
                    Scope = scope,
                    // Playnite stamps imported games with DateTime.Now; a second of slack covers the clock's resolution.
                    Started = DateTime.Now.AddSeconds(-1)
                };
                started.Task = plugins == null
                    ? updater.UpdateAll(model, updater.DownloadsMetadataOnImport(model), true, emulated)
                    : Sequence(updater, model, plugins, emulated);

                gate.Budget.Record(1);
                gate.Journal(new[]
                {
                    new JObject
                    {
                        ["time"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                        ["tool"] = Name,
                        ["call"] = started.Call,
                        ["event"] = "started",
                        ["scope"] = scope
                    }
                });
                updates.Started(started);
                return started;
            });

            run.Task.ContinueWith(t => Finish(run, t), TaskScheduler.Default);
            var result = new JObject
            {
                ["started"] = true,
                ["scope"] = scope
            };

            // A failed update is reported by Finish; here only the waiting matters.
            if (wait > 0 && ((IAsyncResult)run.Task).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(wait)) || run.Task.IsCompleted)
            {
                // The continuation records what was added; wait for it so the result can list it.
                for (var i = 0; i < 50 && run.Finished == null; i++)
                {
                    System.Threading.Thread.Sleep(20);
                }
            }

            if (run.Finished != null)
            {
                result["finished"] = true;
                LibraryUpdates.AddedGames(result, run.Added);
                if (run.Error != null)
                {
                    result["error"] = run.Error;
                }
            }
            else
            {
                result["finished"] = false;
                result["note"] = "Playnite is updating in the background; get_running_game shows its progress and, when done, the games added.";
            }

            return result;
        }

        /// <summary>The per-library entries in turn, then the emulator scanners; each waits for the one before, as Playnite runs one update at a time.</summary>
        private static async Task Sequence(LibraryUpdater updater, object model, List<LibraryPlugin> plugins, bool emulated)
        {
            foreach (var plugin in plugins)
            {
                await updater.UpdatePlugin(model, plugin);
            }

            if (emulated)
            {
                await updater.UpdateAll(model, updater.DownloadsMetadataOnImport(model), false, true);
            }
        }

        private void Finish(LibraryUpdates.Run run, Task task)
        {
            try
            {
                if (task.IsFaulted)
                {
                    var error = task.Exception?.GetBaseException();
                    run.Error = "Playnite reported an error during the library update: " + error?.Message;
                    logger.Error(error, "MCP update_library failed.");
                }

                // Playnite stamps imported games with the time they were added.
                run.Added = LibraryIndex.Snapshot(api.Database.Games)
                    .Where(g => g.Added != null && g.Added.Value >= run.Started)
                    .OrderBy(g => g.Added)
                    .ToList();

                gate.Journal(new[]
                {
                    new JObject
                    {
                        ["time"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                        ["tool"] = Name,
                        ["call"] = run.Call,
                        ["event"] = "finished",
                        ["changes"] = 0,
                        ["games_added"] = new JArray(run.Added.Select(g => new JObject { ["id"] = g.Id.ToString(), ["name"] = g.Name })),
                        ["error"] = run.Error
                    }
                });
            }
            catch (Exception e)
            {
                logger.Error(e, "MCP update_library could not record the finished update.");
                run.Error = run.Error ?? "Could not list the games added: " + e.Message;
            }
            finally
            {
                run.Finished = DateTime.Now;
            }
        }

        private List<LibraryPlugin> Libraries(List<string> requested)
        {
            var all = api.Addons.Plugins.OfType<LibraryPlugin>().ToList();
            var chosen = new List<LibraryPlugin>();
            var unknown = new List<string>();
            foreach (var text in requested)
            {
                var match = Guid.TryParse(text, out var id)
                    ? all.Where(p => p.Id == id).ToList()
                    : all.Where(p => string.Equals(p.Name, text.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
                if (match.Count == 1)
                {
                    if (!chosen.Contains(match[0]))
                    {
                        chosen.Add(match[0]);
                    }
                }
                else if (match.Count > 1)
                {
                    throw new McpToolException($"Several library add-ons are named '{text}'; give its id (get_playnite_info lists them). Nothing was started.");
                }
                else
                {
                    unknown.Add(text);
                }
            }

            if (unknown.Count > 0)
            {
                throw new McpToolException($"No library add-on matches {string.Join(", ", unknown.Select(u => $"'{u}'"))}. " +
                    $"Libraries: {string.Join(", ", all.Select(p => p.Name).OrderBy(n => n))}. Nothing was started.");
            }

            return chosen;
        }
    }
}
