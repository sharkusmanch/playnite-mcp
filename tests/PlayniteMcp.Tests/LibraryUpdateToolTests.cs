using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mono.Cecil;
using NSubstitute;
using NUnit.Framework;
using Playnite.SDK.Plugins;
using PlayniteMcp.Mcp;
using PlayniteMcp.Tools;

namespace PlayniteMcp.Tests
{
    /// <summary>Shaped like Playnite.PlayniteApplication (Playnite.dll 10.67).</summary>
    public class FakeApplication
    {
        public static FakeApplication Current { get; set; }
        public FakeMainModel MainModelBase { get; set; }
    }

    /// <summary>Shaped like Playnite.PlayniteSettings.</summary>
    public class FakeSettings
    {
        public bool DownloadMetadataOnImport { get; set; } = true;
    }

    /// <summary>
    /// Shaped like Playnite.ViewModels.MainViewModelBase: UpdateLibrary turns GameAdditionAllowed off at once and back on
    /// when the work finishes, and returns at once without doing anything while another update runs.
    /// </summary>
    public class FakeMainModel
    {
        public readonly List<string> Calls = new List<string>();
        public readonly List<Thread> Threads = new List<Thread>();
        public Func<Task> Work = () => Task.CompletedTask;

        public bool GameAdditionAllowed { get; set; } = true;
        public string ProgressStatus { get; set; }
        public FakeSettings AppSettings { get; set; } = new FakeSettings();

        public async Task UpdateLibrary(bool metaForNewGames, bool updateIntegrations, bool updateEmu)
        {
            await Run($"all meta={metaForNewGames} libs={updateIntegrations} emu={updateEmu}");
        }

        public async Task UpdateLibrary(LibraryPlugin plugin)
        {
            await Run("plugin " + plugin.Name);
        }

        private async Task Run(string call)
        {
            Calls.Add(call);
            Threads.Add(Thread.CurrentThread);
            if (!GameAdditionAllowed)
            {
                return;
            }

            GameAdditionAllowed = false;
            try
            {
                await Work();
            }
            finally
            {
                GameAdditionAllowed = true;
            }
        }
    }

    /// <summary>Lacks UpdateLibrary(LibraryPlugin), as if a Playnite update had renamed it.</summary>
    public class FakeChangedMainModel
    {
        public bool GameAdditionAllowed { get; set; } = true;
        public string ProgressStatus { get; set; }
        public FakeSettings AppSettings { get; set; }
        public Task UpdateLibrary(bool a, bool b, bool c) => Task.CompletedTask;
    }

    public class LibraryUpdateToolTests
    {
        private FakePlaynite playnite;
        private FakeMainModel model;
        private LibraryUpdates updates;
        private WriteGate gate;
        private TempDir dir;
        private string journal;

        public static Type Fakes(string name, Type mainModel = null)
        {
            switch (name)
            {
                case LibraryUpdater.Application: return typeof(FakeApplication);
                case LibraryUpdater.MainModel: return mainModel ?? typeof(FakeMainModel);
                case LibraryUpdater.Settings: return typeof(FakeSettings);
                default: return null;
            }
        }

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            model = new FakeMainModel();
            FakeApplication.Current = new FakeApplication { MainModelBase = model };
            updates = new LibraryUpdates(() => LibraryUpdater.Bind(n => Fakes(n)));
            dir = new TempDir();
            journal = Path.Combine(dir.Path, "changes.jsonl");
            gate = new WriteGate(new ChangeBudget(10), journal);
        }

        [TearDown]
        public void TearDown()
        {
            FakeApplication.Current = null;
            dir.Dispose();
            playnite.Dispose();
        }

        private UpdateLibraryTool Tool(WriteGate with = null) => new UpdateLibraryTool(playnite.Api, with ?? gate, updates);

        private static string Error(Action action) => Assert.Throws<McpToolException>(() => action()).Message;

        private LibraryPlugin Library(string name)
        {
            var plugin = Substitute.For<LibraryPlugin>(playnite.Api);
            plugin.Name.Returns(name);
            plugin.Id.Returns(Guid.NewGuid());
            return plugin;
        }

        /// <summary>Plugins are made before Returns: creating a substitute inside its argument confuses NSubstitute.</summary>
        private void Libraries(params string[] names)
        {
            var plugins = names.Select(n => (Plugin)Library(n)).ToList();
            playnite.Api.Addons.Plugins.Returns(plugins);
        }

        private List<Newtonsoft.Json.Linq.JObject> Journal() =>
            File.Exists(journal) ? File.ReadAllLines(journal).Select(Json.Parse).Cast<Newtonsoft.Json.Linq.JObject>().ToList() : new List<Newtonsoft.Json.Linq.JObject>();

        [Test]
        public void UpdateLibrary_IsAWriteTool()
        {
            Assert.That(Tool(), Is.InstanceOf<IMcpWriteTool>());
        }

        [Test]
        public void Default_RunsPlaynitesFullUpdate_OnTheUiThread_AndListsTheGamesAdded()
        {
            model.AppSettings.DownloadMetadataOnImport = false;
            model.Work = () =>
            {
                playnite.Game("Imported", g => g.Added = DateTime.Now);
                return Task.CompletedTask;
            };
            playnite.Game("Old", g => g.Added = DateTime.Now.AddDays(-3));

            var result = Tool().Run("{'wait_seconds':5}");

            Assert.That(model.Calls, Is.EqualTo(new[] { "all meta=False libs=True emu=True" }));
            Assert.That(model.Threads.Single(), Is.SameAs(UiThread.Dispatcher.Thread));
            Assert.That((string)result["scope"], Is.EqualTo("all libraries and emulator scanners"));
            Assert.That((bool)result["finished"], Is.True);
            Assert.That((int)result["games_added"], Is.EqualTo(1));
            Assert.That((string)result["added"][0]["name"], Is.EqualTo("Imported"));
            Assert.That(gate.Budget.Remaining, Is.EqualTo(9));

            var entries = Journal();
            Assert.That(entries.Select(e => (string)e["event"]), Is.EqualTo(new[] { "started", "finished" }));
            Assert.That((string)entries[1]["games_added"][0]["name"], Is.EqualTo("Imported"));
            Assert.That((string)entries[0]["call"], Is.EqualTo((string)entries[1]["call"]));
        }

        [Test]
        public void WithoutWaiting_ItReturnsAtOnce_AndGetRunningGameFollowsIt()
        {
            var release = new TaskCompletionSource<bool>();
            model.Work = () => release.Task;
            model.ProgressStatus = "Importing games from Steam...";

            var result = Tool().Run("{}");
            Assert.That((bool)result["finished"], Is.False);

            var running = new GetRunningGameTool(playnite.Api, updates).Run();
            Assert.That((bool)running["library_update"]["running"], Is.True);
            Assert.That((string)running["library_update"]["status"], Is.EqualTo("Importing games from Steam..."));

            // A second call while it runs starts nothing.
            Assert.That(Error(() => Tool().Run("{}")), Does.StartWith("Playnite is already updating its library or importing games (Importing games from Steam...)"));
            Assert.That(model.Calls, Has.Count.EqualTo(1));
            Assert.That(gate.Budget.Remaining, Is.EqualTo(9));

            UiThread.Dispatcher.Invoke(() => release.SetResult(true));
            SpinWait.SpinUntil(() => updates.Last.Finished != null, 5000);
            running = new GetRunningGameTool(playnite.Api, updates).Run();
            Assert.That((bool)running["library_update"]["running"], Is.False);
            Assert.That((int)running["library_update"]["last_started_here"]["games_added"], Is.EqualTo(0));
        }

        [Test]
        public void ChosenLibraries_RunOneAfterAnother_ThenTheEmulatorScannersWhenAsked()
        {
            var steam = Library("Steam");
            var gog = Library("GOG");
            var epic = Library("Epic");
            playnite.Api.Addons.Plugins.Returns(new List<Plugin> { steam, gog, epic });
            var release = new TaskCompletionSource<bool>();
            model.Work = () => release.Task;

            var result = Tool().Run("{'libraries':['gog','" + steam.Id + "'],'emulated':true}");
            Assert.That((string)result["scope"], Is.EqualTo("GOG, Steam and emulator scanners"));
            Assert.That(model.Calls, Is.EqualTo(new[] { "plugin GOG" }));

            // Each waits for the one before: Playnite ignores an update started while another runs.
            UiThread.Dispatcher.Invoke(() => release.SetResult(true));
            SpinWait.SpinUntil(() => updates.Last.Finished != null, 5000);
            Assert.That(model.Calls, Is.EqualTo(new[] { "plugin GOG", "plugin Steam", "all meta=True libs=False emu=True" }));
            Assert.That(model.Threads, Has.All.SameAs(UiThread.Dispatcher.Thread));
        }

        [Test]
        public void ChosenLibraries_SkipTheEmulatorScannersByDefault()
        {
            Libraries("Steam");
            Tool().Run("{'libraries':['Steam'],'wait_seconds':5}");
            Assert.That(model.Calls, Is.EqualTo(new[] { "plugin Steam" }));
        }

        [Test]
        public void UnknownLibrary_ClosedGate_SpentBudget_OrStartingPlaynite_StartNothing()
        {
            Libraries("Steam");
            Assert.That(Error(() => Tool().Run("{'libraries':['Steam','Origin']}")),
                Is.EqualTo("No library add-on matches 'Origin'. Libraries: Steam. Nothing was started."));

            var closed = new WriteGate(new ChangeBudget(10), null);
            closed.Close();
            Assert.That(Error(() => Tool(closed).Run("{}")), Is.EqualTo(WriteTool.GateClosedMessage));

            var spent = new WriteGate(new ChangeBudget(1), null);
            spent.Budget.Record(1);
            Assert.That(Error(() => Tool(spent).Run("{}")), Does.StartWith("No more changes are allowed"));

            FakeApplication.Current.MainModelBase = null;
            Assert.That(Error(() => Tool().Run("{}")), Is.EqualTo("Playnite is still starting. Try again in a moment."));

            Assert.That(model.Calls, Is.Empty);
            Assert.That(Journal(), Is.Empty);
        }

        [Test]
        public void PlayniteFailing_IsReportedWithTheGamesAddedSoFar()
        {
            model.Work = () =>
            {
                playnite.Game("Half", g => g.Added = DateTime.Now);
                throw new InvalidOperationException("plugin blew up");
            };
            var result = Tool().Run("{'wait_seconds':5}");
            Assert.That((string)result["error"], Does.Contain("plugin blew up"));
            Assert.That((int)result["games_added"], Is.EqualTo(1));
        }

        [Test]
        public void AChangedPlaynite_IsRefusedNamingWhatIsMissing_AndGetRunningGameStillWorks()
        {
            var changed = new LibraryUpdates(() => LibraryUpdater.Bind(n => Fakes(n, typeof(FakeChangedMainModel))));
            var message = Error(() => new UpdateLibraryTool(playnite.Api, gate, changed).Run("{}"));
            Assert.That(message, Does.StartWith("This Playnite version does not have the internal code update_library uses")
                .And.Contain("Playnite.ViewModels.MainViewModelBase.UpdateLibrary(Playnite.SDK.Plugins.LibraryPlugin) : System.Threading.Tasks.Task"));
            Assert.That(new GetRunningGameTool(playnite.Api, changed).Run()["library_update"], Is.Null);
        }

        [Test]
        public void WithoutPlaynite_BindingFailsCleanly()
        {
            // The test process has no Playnite.dll loaded, like a Playnite that renamed its assembly.
            Assert.That(Error(() => LibraryUpdater.BindToPlaynite()), Does.Contain("Missing: static Playnite.PlayniteApplication.Current"));
        }
    }

    /// <summary>
    /// Checks <see cref="LibraryUpdater.Contract"/> against the real Playnite.dll, read as metadata (it is a 32-bit
    /// assembly, so it cannot be loaded here). PLAYNITE_DIR names the Playnite folder; without it the installed Playnite
    /// is used. CI downloads the Playnite release the extension targets and sets PLAYNITEMCP_REQUIRE_PLAYNITE=1, so a
    /// Playnite that changed any of these members fails the build.
    /// </summary>
    public class PlayniteInternalsContractTests
    {
        private static string PlayniteDll()
        {
            var folder = Environment.GetEnvironmentVariable("PLAYNITE_DIR");
            if (string.IsNullOrEmpty(folder))
            {
                folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Playnite");
            }

            var dll = Path.Combine(folder, "Playnite.dll");
            if (!File.Exists(dll))
            {
                if (Environment.GetEnvironmentVariable("PLAYNITEMCP_REQUIRE_PLAYNITE") == "1")
                {
                    Assert.Fail($"Playnite.dll was not found at {dll} (set PLAYNITE_DIR).");
                }

                Assert.Ignore($"Playnite is not installed here ({dll}); set PLAYNITE_DIR to check the contract.");
            }

            return dll;
        }

        private static IEnumerable<TypeDefinition> SelfAndBases(TypeDefinition type)
        {
            for (var t = type; t != null; t = t.BaseType?.Resolve())
            {
                yield return t;
            }
        }

        private static bool Has(ModuleDefinition module, InternalMember member)
        {
            var type = module.GetType(member.Type);
            if (type == null)
            {
                return false;
            }

            foreach (var t in SafeSelfAndBases(type))
            {
                if (member.IsMethod)
                {
                    if (t.Methods.Any(m => m.Name == member.Name && m.IsPublic && m.IsStatic == member.IsStatic &&
                        m.ReturnType.FullName == member.Returns &&
                        m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(member.Parameters)))
                    {
                        return true;
                    }
                }
                else if (t.Properties.Any(p => p.Name == member.Name && p.GetMethod != null && p.GetMethod.IsPublic &&
                    p.GetMethod.IsStatic == member.IsStatic && p.PropertyType.FullName == member.Returns))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Base types outside Playnite.dll (ObservableObject in the SDK, WPF types) are not needed and may not resolve.</summary>
        private static IEnumerable<TypeDefinition> SafeSelfAndBases(TypeDefinition type)
        {
            var result = new List<TypeDefinition>();
            try
            {
                foreach (var t in SelfAndBases(type))
                {
                    result.Add(t);
                }
            }
            catch (AssemblyResolutionException)
            {
            }

            return result;
        }

        [Test]
        public void PlayniteDll_HasEveryMemberTheLibraryUpdateUses()
        {
            var dll = PlayniteDll();
            var resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(Path.GetDirectoryName(dll));
            using (var module = ModuleDefinition.ReadModule(dll, new ReaderParameters { AssemblyResolver = resolver }))
            {
                var missing = LibraryUpdater.Contract.Where(m => !Has(module, m)).Select(m => m.ToString()).ToList();
                Assert.That(missing, Is.Empty,
                    $"Playnite {module.Assembly.Name.Version} changed code update_library relies on. Update LibraryUpdater.Contract and the tool.");
            }
        }

        [Test]
        public void TheContractsSdkTypes_AreTheOnesThisBuildCompilesAgainst()
        {
            var sdkNames = LibraryUpdater.Contract.SelectMany(m => (m.Parameters ?? new string[0]).Concat(new[] { m.Returns }))
                .Where(n => n.StartsWith("Playnite.SDK.", StringComparison.Ordinal))
                .Distinct();
            foreach (var name in sdkNames)
            {
                Assert.That(typeof(LibraryPlugin).Assembly.GetType(name), Is.Not.Null, name);
            }
        }

        [Test]
        public void Binding_UsesExactlyTheContract()
        {
            // Every contract member resolves against the fakes, which have nothing more than the contract: if the binding
            // looked up anything else, it would fail here, and the Playnite.dll check would not cover it.
            Assert.DoesNotThrow(() => LibraryUpdater.Bind(n => LibraryUpdateToolTests.Fakes(n)));
            var members = typeof(FakeMainModel).GetProperties().Select(p => p.Name)
                .Concat(typeof(FakeMainModel).GetMethods().Where(m => m.DeclaringType == typeof(FakeMainModel) && !m.IsSpecialName).Select(m => m.Name))
                .Concat(typeof(FakeApplication).GetProperties().Select(p => p.Name))
                .Concat(typeof(FakeSettings).GetProperties().Select(p => p.Name))
                .Distinct();
            Assert.That(members, Is.SubsetOf(LibraryUpdater.Contract.Select(m => m.Name)));
        }
    }
}
