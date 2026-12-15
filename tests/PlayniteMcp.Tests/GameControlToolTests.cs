using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NUnit.Framework;
using Playnite.SDK.Models;
using PlayniteMcp.Mcp;
using PlayniteMcp.Tools;

namespace PlayniteMcp.Tests
{
    public abstract class GameControlTestBase
    {
        protected const long AppId = 453090;

        protected FakePlaynite playnite;
        protected FakeSteam steam;
        protected TempDir dir;
        protected ChangeBudget budget;
        protected WriteGate gate;
        protected SteamWatchers watchers;

        [SetUp]
        public void SetUpBase()
        {
            playnite = new FakePlaynite();
            steam = new FakeSteam();
            dir = new TempDir();
            budget = new ChangeBudget(100);
            gate = new WriteGate(budget, Path.Combine(dir.Path, "changes.jsonl"));
            watchers = new SteamWatchers(playnite.Api, new SteamLocal(steam), gate) { RunLoops = false };
        }

        [TearDown]
        public void TearDownBase()
        {
            watchers.StopAll();
            FlushUi();
            playnite.Dispose();
            steam.Dispose();
            dir.Dispose();
        }

        /// <summary>Lets everything queued on the fake UI thread run.</summary>
        protected static void FlushUi() =>
            UiThread.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);

        protected Game SteamGame(string name = "Parkitect", long appId = AppId, Action<Game> setup = null) =>
            playnite.Game(name, g =>
            {
                g.PluginId = SteamLocal.PluginId;
                g.GameId = appId.ToString();
                setup?.Invoke(g);
            });

        protected Game OtherGame(string name, Action<Game> setup = null) =>
            playnite.Game(name, g =>
            {
                g.PluginId = Guid.NewGuid();
                g.GameId = "epic-" + name;
                setup?.Invoke(g);
            });

        protected static string Ids(params Game[] games) =>
            new JObject { ["ids"] = new JArray(games.Select(g => g.Id.ToString())) }.ToString();

        protected List<JObject> Journal()
        {
            var path = Path.Combine(dir.Path, "changes.jsonl");
            return File.Exists(path) ? File.ReadAllLines(path).Select(Json.Parse).ToList() : new List<JObject>();
        }

        protected static string Error(Func<object> call) => Assert.Throws<McpToolException>(() => call()).Message;
    }

    public class InstallGameToolTests : GameControlTestBase
    {
        private InstallGameTool Tool(TimeSpan? wait = null) => new InstallGameTool(playnite.Api, gate, watchers, wait);

        [Test]
        public void Steam_RunsTheSilentInstallCommandInTheLibraryWithTheMostFreeSpace()
        {
            var game = SteamGame();

            var result = Tool().Run(Ids(game));

            Assert.That(steam.Started.Single(), Is.EqualTo(new[] { steam.SteamExe, "-ifrunning -silent +app_install 453090 1" }));
            Assert.That(steam.SteamExe, Does.Contain(@"\Program Files (x86)\Steam\steam.exe"));
            var row = result["games"].Single();
            Assert.That((string)row["status"], Is.EqualTo("started"));
            Assert.That((string)row["method"], Is.EqualTo("steam"));
            Assert.That((long)row["app_id"], Is.EqualTo(AppId));
            Assert.That((string)row["library"], Is.EqualTo(steam.LibraryDir));
            Assert.That((bool)row["watching"], Is.True);
            Assert.That(result["steam_library"].Compact(), Is.EqualTo(new JObject
            {
                ["path"] = steam.LibraryDir, ["free_gb"] = 812.3, ["chosen"] = "most free space"
            }.Compact()));
            Assert.That((string)result["steam_note"], Does.Contain("EULA"));
            Assert.That(result["confirmation_note"], Is.Null);

            // Like Playnite, the game is marked as installing while Steam works, and saved on the UI thread.
            Assert.That(game.IsInstalling, Is.True);
            Assert.That(game.IsInstalled, Is.False);
            Assert.That(playnite.Games.Updates.Last().Thread, Is.SameAs(UiThread.Dispatcher.Thread));
            Assert.That(watchers.Get(game.Id).Kind, Is.EqualTo(WatchKind.Install));

            var entry = Journal().Single();
            Assert.That((string)entry["tool"], Is.EqualTo("install_game"));
            Assert.That((string)entry["id"], Is.EqualTo(game.Id.ToString()));
            Assert.That((string)entry["call"], Has.Length.EqualTo(12));
            Assert.That((string)entry["command"], Is.EqualTo($"\"{steam.SteamExe}\" -ifrunning -silent +app_install 453090 1"));
            Assert.That(budget.Remaining, Is.EqualTo(99));
        }

        [Test]
        public void Steam_RequestedLibraryByPath()
        {
            var game = SteamGame();
            var result = Tool().Run(new JObject { ["ids"] = new JArray(game.Id.ToString()), ["steam_library"] = steam.SteamDir + "\\" }.ToString());

            Assert.That(steam.Started.Single()[1], Is.EqualTo("-ifrunning -silent +app_install 453090 0"));
            Assert.That((string)result["steam_library"]["path"], Is.EqualTo(steam.SteamDir));
            Assert.That((string)result["steam_library"]["chosen"], Is.EqualTo("as requested"));
        }

        [Test]
        public void Steam_UnknownLibrary_IsRefusedAndListsTheLibraries()
        {
            var game = SteamGame();
            var message = Error(() => Tool().Run(new JObject { ["ids"] = new JArray(game.Id.ToString()), ["steam_library"] = @"Z:\Games" }.ToString()));

            Assert.That(message, Is.EqualTo($"No Steam library matches 'Z:\\Games'. Steam libraries: {steam.SteamDir} (100 GB free); {steam.LibraryDir} (812.3 GB free). Nothing was installed."));
            Assert.That(steam.Started, Is.Empty);
            Assert.That(game.IsInstalling, Is.False);
            Assert.That(Journal(), Is.Empty);
        }

        [Test]
        public void Steam_DriveLetterWithTwoLibraries_IsAmbiguous()
        {
            // Both fake libraries are in the temp folder, so on the same drive.
            var game = SteamGame();
            var drive = steam.Root.Substring(0, 1);
            var message = Error(() => Tool().Run(new JObject { ["ids"] = new JArray(game.Id.ToString()), ["steam_library"] = drive }.ToString()));
            Assert.That(message, Does.StartWith($"Several Steam libraries are on drive {drive.ToUpperInvariant()}:").And.EndWith("Give the full path as 'steam_library'. Nothing was installed."));
            Assert.That(steam.Started, Is.Empty);
        }

        [TestCase("E", @"E:\SteamLibrary")]
        [TestCase("e:", @"E:\SteamLibrary")]
        [TestCase(@"E:\", @"E:\SteamLibrary")]
        [TestCase(@"e:/steamlibrary/", @"E:\SteamLibrary")]
        [TestCase(@"C:\Program Files (x86)\Steam", @"C:\Program Files (x86)\Steam")]
        [TestCase(null, @"E:\SteamLibrary")]
        public void ChooseLibrary_ByDriveLetterOrPathOrMostFreeSpace(string requested, string expected)
        {
            var libraries = new List<SteamLibraryFolder>
            {
                new SteamLibraryFolder { Index = "0", Path = @"C:\Program Files (x86)\Steam", FreeBytes = 50 },
                new SteamLibraryFolder { Index = "1", Path = @"E:\SteamLibrary", FreeBytes = 900 },
                new SteamLibraryFolder { Index = "2", Path = @"F:\Unknown" }
            };
            Assert.That(GameControlTool.ChooseLibrary(libraries, requested).Path, Is.EqualTo(expected));
        }

        [Test]
        public void ChooseLibrary_UsesTheDefaultSetting_ButARequestWins_AndAMissingDefaultIsRefused()
        {
            var libraries = new List<SteamLibraryFolder>
            {
                new SteamLibraryFolder { Index = "0", Path = @"C:\Program Files (x86)\Steam", FreeBytes = 900 },
                new SteamLibraryFolder { Index = "1", Path = @"E:\SteamLibrary", FreeBytes = 50 }
            };

            // The default beats free space: C has more room, but the user chose E.
            Assert.That(GameControlTool.ChooseLibrary(libraries, null, "", "E", out var how).Path, Is.EqualTo(@"E:\SteamLibrary"));
            Assert.That(how, Is.EqualTo(GameControlTool.ChosenByDefault));
            Assert.That(GameControlTool.ChooseLibrary(libraries, "C", "", "E", out how).Path, Is.EqualTo(@"C:\Program Files (x86)\Steam"));
            Assert.That(how, Is.EqualTo(GameControlTool.ChosenAsRequested));
            Assert.That(GameControlTool.ChooseLibrary(libraries, null, "", null, out how).Path, Is.EqualTo(@"C:\Program Files (x86)\Steam"));
            Assert.That(how, Is.EqualTo(GameControlTool.ChosenByFreeSpace));

            // A default that is gone (drive removed) never falls back to another drive.
            var e = Assert.Throws<McpToolException>(() => GameControlTool.ChooseLibrary(libraries, null, "Nothing was installed.", "D", out _));
            Assert.That(e.Message, Does.StartWith("No Steam library matches the default Steam library 'D' (Playnite MCP Server settings)")
                .And.EndWith("ask the user to fix the default in the settings. Nothing was installed."));
        }

        [TestCase("E", true)]
        [TestCase("e:", true)]
        [TestCase(@"E:\", true)]
        [TestCase(@"E:\SteamLibrary", true)]
        [TestCase("E:/Games/Steam Library", true)]
        [TestCase("SteamLibrary", false)]
        [TestCase(@"\\nas\games", false)]
        [TestCase(@"E:\a:b", false)]
        public void LibraryReferences_AreDriveLettersOrFullPaths(string text, bool valid)
        {
            Assert.That(GameControlTool.IsLibraryReference(text), Is.EqualTo(valid));
        }

        [Test]
        public void Install_UsesTheDefaultLibrary_AndSaysSo()
        {
            var game = SteamGame();
            var tool = new InstallGameTool(playnite.Api, gate, watchers, defaultLibrary: steam.LibraryDir);
            Assert.That(tool.Description, Does.Contain($"default: '{steam.LibraryDir}', set by the user"));
            var result = tool.Run(Ids(game));
            Assert.That((string)result["steam_library"]["chosen"], Is.EqualTo(GameControlTool.ChosenByDefault));

            var refused = new InstallGameTool(playnite.Api, gate, watchers, defaultLibrary: @"Q:\Nowhere");
            var other = SteamGame(appId: 620);
            Assert.That(Error(() => refused.Run(Ids(other))), Does.Contain("default Steam library"));
            Assert.That(steam.Started, Has.Count.EqualTo(1));
        }

        [Test]
        public void InstallStatus_WithoutIds_ListsTheLibrariesAndTheDefault()
        {
            var result = new GetInstallStatusTool(playnite.Api, watchers).Run("{}");
            Assert.That(result["steam_libraries"].Select(l => (string)l["path"]), Does.Contain(steam.LibraryDir));
            Assert.That((string)result["install_default"]["chosen"], Is.EqualTo(GameControlTool.ChosenByFreeSpace));
            Assert.That(result["default_setting"], Is.Null);

            var missing = new GetInstallStatusTool(playnite.Api, watchers, "Q").Run("{}");
            Assert.That((string)missing["default_setting"], Is.EqualTo("Q"));
            Assert.That((string)missing["install_default_error"], Does.Contain("default Steam library 'Q'"));
        }

        [Test]
        public void SteamNotRunning_IsRefusedWithoutStartingIt()
        {
            var game = SteamGame();
            steam.Running = false;
            Assert.That(Error(() => Tool().Run(Ids(game))), Is.EqualTo(
                "Steam is not running. Ask the user to start Steam on the PC (it can stay in the tray), then try again. Nothing was installed."));
            Assert.That(steam.Started, Is.Empty);
            Assert.That(game.IsInstalling, Is.False);
        }

        [Test]
        public void SteamNotInstalled_IsRefused()
        {
            var game = SteamGame();
            steam.SteamPath = null;
            Assert.That(Error(() => Tool().Run(Ids(game))), Does.StartWith("Steam is not installed on this PC"));
        }

        [Test]
        public void InstalledOrInstallingGames_StopTheWholeCall()
        {
            var fresh = SteamGame("Fresh", 100);
            var installed = OtherGame("Installed", g => g.IsInstalled = true);
            var installing = OtherGame("Installing", g => g.IsInstalling = true);
            var inSteam = SteamGame("In Steam", 200);
            steam.WriteManifest(steam.LibraryDir, 200, "In Steam", 4, "InSteam");
            var downloading = SteamGame("Downloading", 300);
            steam.WriteManifest(steam.LibraryDir, 300, "Downloading", 1042, "Downloading", bytesDownloaded: 0);

            var message = Error(() => Tool().Run(Ids(fresh, installed, installing, inSteam, downloading)));

            Assert.That(message, Is.EqualTo(
                "'Installed' is already installed; 'Installing' is already being installed; " +
                "'In Steam' is already installed in Steam (Playnite has not noticed yet: update the Steam library in Playnite); " +
                "'Downloading' is already being installed by Steam. Nothing was installed."));
            Assert.That(steam.Started, Is.Empty);
            Assert.That(fresh.IsInstalling, Is.False);
            playnite.Api.DidNotReceive().InstallGame(Arg.Any<Guid>());
            Assert.That(budget.Remaining, Is.EqualTo(100));
        }

        [Test]
        public void UnknownIdsAndSteamMods_AreRefused()
        {
            var game = SteamGame();
            var missing = Guid.NewGuid();
            Assert.That(Error(() => Tool().Run($"{{\"ids\":[\"{game.Id}\",\"{missing}\"]}}")), Is.EqualTo($"No game with id {missing}. Nothing was installed."));
            Assert.That(Error(() => Tool().Run("{\"ids\":[\"nope\"]}")), Is.EqualTo("'nope' is not a game id. Use the ids search_games returns."));

            var mod = playnite.Game("Mod", g => { g.PluginId = SteamLocal.PluginId; g.GameId = "9223372036854775807"; });
            Assert.That(Error(() => Tool().Run(Ids(mod))), Is.EqualTo("'Mod' is a Steam mod or shortcut, which cannot be installed this way. Nothing was installed."));
            Assert.That(steam.Started, Is.Empty);
        }

        [Test]
        public void Limits()
        {
            var games = Enumerable.Range(0, 11).Select(i => OtherGame("G" + i)).ToArray();
            Assert.That(Error(() => Tool().Run(Ids(games))), Is.EqualTo("At most 10 games per call."));

            gate = new WriteGate(new ChangeBudget(1), null);
            Assert.That(Error(() => Tool().Run(Ids(SteamGame(), OtherGame("X")))), Does.StartWith("This call would make 2 changes, but only 1 more are allowed"));
            Assert.That(steam.Started, Is.Empty);

            var other = OtherGame("Y");
            Assert.That(Error(() => Tool().Run(new JObject { ["ids"] = new JArray(other.Id.ToString()), ["steam_library"] = "E" }.ToString())),
                Is.EqualTo("'steam_library' only applies to Steam games. Nothing was installed."));
        }

        [Test]
        public void ClosedGate_ChangesNothing()
        {
            var game = SteamGame();
            gate.Close();
            Assert.That(Error(() => Tool().Run(Ids(game))), Is.EqualTo(WriteTool.GateClosedMessage));
            Assert.That(steam.Started, Is.Empty);
        }

        [Test]
        public void GameThatCannotBeSaved_IsNotInstalled()
        {
            var game = SteamGame();
            playnite.Games.FailUpdate = g => g.Id == game.Id;

            var row = Tool().Run(Ids(game))["games"].Single();

            Assert.That((string)row["status"], Is.EqualTo("failed"));
            Assert.That((string)row["error"], Is.EqualTo("Playnite could not save the game, so the install was not started: Disk full"));
            Assert.That(steam.Started, Is.Empty);
            Assert.That(game.IsInstalling, Is.False);
            Assert.That(budget.Remaining, Is.EqualTo(100));
            Assert.That(watchers.Get(game.Id), Is.Null);
        }

        [Test]
        public void SteamExeFailing_ClearsTheInstallingFlag()
        {
            var game = SteamGame();
            steam.StartError = new System.ComponentModel.Win32Exception("The system cannot find the file specified");

            var row = Tool().Run(Ids(game))["games"].Single();

            Assert.That((string)row["status"], Is.EqualTo("failed"));
            Assert.That((string)row["error"], Is.EqualTo("Could not run steam.exe: The system cannot find the file specified"));
            Assert.That(game.IsInstalling, Is.False);
            Assert.That(Journal(), Is.Empty);
            Assert.That(budget.Remaining, Is.EqualTo(100));
        }

        [Test]
        public void OtherLaunchers_GoThroughPlayniteOnTheUiThreadAndNeedConfirmation()
        {
            var game = OtherGame("Epic Game");
            steam.Running = false;
            Thread thread = null;
            playnite.Api.When(a => a.InstallGame(game.Id)).Do(_ =>
            {
                thread = Thread.CurrentThread;
                game.IsInstalling = true;
            });

            var result = Tool().Run(Ids(game));

            Assert.That(thread, Is.SameAs(UiThread.Dispatcher.Thread));
            var row = result["games"].Single();
            Assert.That((string)row["status"], Is.EqualTo("requested"));
            Assert.That((string)row["method"], Is.EqualTo("playnite"));
            Assert.That((bool)row["needs_confirmation"], Is.True);
            Assert.That((bool)row["playnite_installing"], Is.True);
            Assert.That((string)result["confirmation_note"], Does.Contain("someone has to confirm it there"));
            Assert.That(result["steam_library"], Is.Null);
            Assert.That(steam.RunningChecks, Is.EqualTo(0), "Steam is not needed for other launchers");
            Assert.That((string)Journal().Single()["method"], Is.EqualTo("playnite"));
            Assert.That(budget.Remaining, Is.EqualTo(99));
        }

        [Test]
        public void ADialogOnThePc_IsReportedAndLaterGamesWait()
        {
            var first = OtherGame("First");
            var second = OtherGame("Second");
            using (var answered = new ManualResetEventSlim())
            {
                // Playnite shows a modal dialog: InstallGame does not return until someone answers it.
                playnite.Api.When(a => a.InstallGame(first.Id)).Do(_ => answered.Wait(10000));

                var result = Tool(TimeSpan.FromMilliseconds(300)).Run(Ids(first, second));

                var rows = result["games"];
                Assert.That((string)rows[0]["status"], Is.EqualTo("waiting_for_confirmation"));
                Assert.That((bool)rows[0]["needs_confirmation"], Is.True);
                Assert.That((string)rows[1]["status"], Is.EqualTo("not_started"));
                Assert.That((string)rows[1]["error"], Does.Contain("waiting for a confirmation on the PC for 'First'"));
                answered.Set();
                FlushUi();
            }

            playnite.Api.Received(1).InstallGame(first.Id);
            playnite.Api.DidNotReceive().InstallGame(second.Id);
            Assert.That(budget.Remaining, Is.EqualTo(99));
        }

        [Test]
        public void PlayniteErrorAfterTheRequest_IsReportedHonestly()
        {
            var game = OtherGame("Broken");
            playnite.Api.When(a => a.InstallGame(game.Id)).Do(_ => throw new InvalidOperationException("No install action"));

            var row = Tool().Run(Ids(game))["games"].Single();

            Assert.That((string)row["status"], Is.EqualTo("failed"));
            Assert.That((string)row["error"], Is.EqualTo("Playnite was asked to install the game but reported an error: No install action Check the PC before trying again."));
            Assert.That(Journal(), Has.Count.EqualTo(1), "the request was made, so it stays journaled");
        }

        [Test]
        public void SteamAndOtherGames_InOneCall()
        {
            var steamGame = SteamGame();
            var other = OtherGame("Other");

            var rows = Tool().Run(Ids(other, steamGame))["games"];

            Assert.That(rows.Select(r => (string)r["name"]), Is.EqualTo(new[] { "Parkitect", "Other" }));
            Assert.That(rows.Select(r => (string)r["status"]), Is.EqualTo(new[] { "started", "requested" }));
            Assert.That(Journal().Select(e => (string)e["call"]).Distinct().Count(), Is.EqualTo(1));
            Assert.That(budget.Remaining, Is.EqualTo(98));
        }
    }

    public class UninstallGameToolTests : GameControlTestBase
    {
        private UninstallGameTool Tool(TimeSpan? wait = null) => new UninstallGameTool(playnite.Api, gate, watchers, wait);

        private Game InstalledSteamGame(string name = "Parkitect", long appId = AppId, long flags = 4)
        {
            steam.WriteManifest(steam.LibraryDir, appId, name, flags, name);
            var folder = steam.MakeGameFolder(steam.LibraryDir, name);
            return SteamGame(name, appId, g => { g.IsInstalled = true; g.InstallDirectory = folder; });
        }

        [Test]
        public void Steam_RunsTheSilentUninstallCommand()
        {
            var game = InstalledSteamGame();

            var result = Tool().Run(Ids(game));

            Assert.That(steam.Started.Single(), Is.EqualTo(new[] { steam.SteamExe, "-silent -console +app_uninstall 453090" }));
            var row = result["games"].Single();
            Assert.That((string)row["status"], Is.EqualTo("started"));
            Assert.That((string)row["library"], Is.EqualTo(steam.LibraryDir));
            Assert.That(game.IsUninstalling, Is.True);
            Assert.That(game.IsInstalled, Is.True, "until Steam has finished");
            Assert.That(watchers.Get(game.Id).Kind, Is.EqualTo(WatchKind.Uninstall));
            var entry = Journal().Single();
            Assert.That((string)entry["command"], Is.EqualTo($"\"{steam.SteamExe}\" -silent -console +app_uninstall 453090"));
            Assert.That((string)entry["install_directory"], Is.EqualTo(game.InstallDirectory));
            Assert.That(budget.Remaining, Is.EqualTo(99));
        }

        [Test]
        public void RunningOrNotInstalledGames_StopTheWholeCall()
        {
            var ok = InstalledSteamGame("Ok", 100);
            var running = OtherGame("Running", g => { g.IsInstalled = true; g.IsRunning = true; });
            var launching = OtherGame("Launching", g => { g.IsInstalled = true; g.IsLaunching = true; });
            var steamRunning = InstalledSteamGame("Steam Running", 200, flags: 4 | 64);
            var notInstalled = OtherGame("Not Installed");
            var stale = SteamGame("Stale", 300, g => g.IsInstalled = true);

            var message = Error(() => Tool().Run(Ids(ok, running, launching, steamRunning, notInstalled)));
            Assert.That(message, Is.EqualTo("'Running' is running; 'Launching' is running; 'Steam Running' is running; 'Not Installed' is not installed. Nothing was uninstalled."));

            Assert.That(Error(() => Tool().Run(Ids(stale))), Is.EqualTo(
                "'Stale' is not installed in Steam (Playnite's state is out of date: update the Steam library in Playnite). Nothing was uninstalled."));
            Assert.That(steam.Started, Is.Empty);
            playnite.Api.DidNotReceive().UninstallGame(Arg.Any<Guid>());
            Assert.That(ok.IsUninstalling, Is.False);
        }

        [Test]
        public void AtMostFivePerCall_AndSteamMustRun()
        {
            var games = Enumerable.Range(0, 6).Select(i => OtherGame("G" + i, g => g.IsInstalled = true)).ToArray();
            Assert.That(Error(() => Tool().Run(Ids(games))), Is.EqualTo("At most 5 games per call."));

            var game = InstalledSteamGame();
            steam.Running = false;
            Assert.That(Error(() => Tool().Run(Ids(game))), Does.StartWith("Steam is not running.").And.EndWith("Nothing was uninstalled."));
            Assert.That(steam.Started, Is.Empty);
        }

        [Test]
        public void OtherLaunchers_GoThroughPlayniteOnTheUiThread()
        {
            var game = OtherGame("GOG Game", g => g.IsInstalled = true);
            Thread thread = null;
            playnite.Api.When(a => a.UninstallGame(game.Id)).Do(_ =>
            {
                thread = Thread.CurrentThread;
                game.IsUninstalling = true;
            });

            var result = Tool().Run(Ids(game));

            Assert.That(thread, Is.SameAs(UiThread.Dispatcher.Thread));
            var row = result["games"].Single();
            Assert.That((string)row["status"], Is.EqualTo("requested"));
            Assert.That((bool)row["needs_confirmation"], Is.False, "Playnite itself asks nothing; a launcher may");
            Assert.That((string)row["message"], Does.Contain("may show"));
            Assert.That((bool)row["playnite_uninstalling"], Is.True);
            Assert.That((string)result["confirmation_note"], Does.Contain("may show its own dialog"));
            Assert.That(budget.Remaining, Is.EqualTo(99));
        }

        [Test]
        public void SteamExitingBeforeTheCommand_DoesNotRunSteamExe()
        {
            var game = InstalledSteamGame();
            // Running when the call is planned, gone by the check right before steam.exe would run.
            steam.AfterRunningCheck = n => steam.Running = n < 1;

            var row = Tool().Run(Ids(game))["games"].Single();

            Assert.That(steam.RunningChecks, Is.EqualTo(2));
            Assert.That(steam.Started, Is.Empty, "steam.exe would start Steam");
            Assert.That((string)row["status"], Is.EqualTo("failed"));
            Assert.That((string)row["error"], Does.StartWith("Steam is no longer running"));
            Assert.That((game.IsUninstalling, game.IsInstalled), Is.EqualTo((false, true)));
            Assert.That(watchers.Get(game.Id), Is.Null);
            Assert.That(Journal(), Is.Empty);
            Assert.That(budget.Remaining, Is.EqualTo(100));
        }

        [Test]
        public void SteamGameRunningOutsidePlaynite_IsNotUninstalled()
        {
            var game = InstalledSteamGame();
            steam.RunningApps.Add(AppId);
            Assert.That(Error(() => Tool().Run(Ids(game))), Is.EqualTo("'Parkitect' is running. Nothing was uninstalled."));
            Assert.That(steam.Started, Is.Empty);
        }

        [Test]
        public void Description_WarnsThatFilesAreDeleted()
        {
            Assert.That(Tool().Description, Does.Contain("deleting their game files").And.Contain("not guaranteed"));
        }
    }

    public class StartGameToolTests : GameControlTestBase
    {
        private StartGameTool Tool(TimeSpan? wait = null) => new StartGameTool(playnite.Api, gate, watchers, wait);

        private static string Args(Game game, bool? allow = null)
        {
            var args = new JObject { ["id"] = game.Id.ToString() };
            if (allow != null)
            {
                args["allow_while_running"] = allow.Value;
            }

            return args.ToString();
        }

        [Test]
        public void InstalledGame_IsStartedThroughPlayniteOnTheUiThread()
        {
            var game = OtherGame("Hades", g => g.IsInstalled = true);
            Thread thread = null;
            playnite.Api.When(a => a.StartGame(game.Id)).Do(_ =>
            {
                thread = Thread.CurrentThread;
                game.IsLaunching = true;
            });

            var result = Tool().Run(Args(game));

            Assert.That(thread, Is.SameAs(UiThread.Dispatcher.Thread));
            Assert.That(result.Compact(), Is.EqualTo(new JObject
            {
                ["id"] = game.Id.ToString(), ["name"] = "Hades", ["status"] = "start_requested", ["needs_confirmation"] = false,
                ["is_launching"] = true, ["is_running"] = false
            }.Compact()));
            var entry = Journal().Single();
            Assert.That(((string)entry["tool"], (bool)entry["started"]), Is.EqualTo(("start_game", true)));
            Assert.That(budget.Remaining, Is.EqualTo(99));
            Assert.That(steam.Started, Is.Empty);
        }

        [Test]
        public void Refusals()
        {
            var notInstalled = OtherGame("Not Installed");
            Assert.That(Error(() => Tool().Run(Args(notInstalled))), Is.EqualTo("'Not Installed' is not installed; install it first (install_game). Nothing was started."));

            var running = OtherGame("Running", g => { g.IsInstalled = true; g.IsRunning = true; });
            Assert.That(Error(() => Tool().Run(Args(running, allow: true))), Is.EqualTo("'Running' is already running. Nothing was started."));

            var other = OtherGame("Other", g => g.IsInstalled = true);
            Assert.That(Error(() => Tool().Run(Args(other))), Is.EqualTo(
                "'Running' is running or launching. Ask the user first; to start it anyway, call again with allow_while_running true. Nothing was started."));

            Assert.That(Error(() => Tool().Run("{\"id\":\"" + Guid.Empty + "\"}")), Does.StartWith("No game with id"));
            playnite.Api.DidNotReceive().StartGame(Arg.Any<Guid>());
            Assert.That(Journal(), Is.Empty);
            Assert.That(budget.Remaining, Is.EqualTo(100));
        }

        [Test]
        public void AllowWhileRunning_StartsAnyway()
        {
            OtherGame("Running", g => { g.IsInstalled = true; g.IsLaunching = true; });
            var other = OtherGame("Other", g => g.IsInstalled = true);

            Assert.That((string)Tool().Run(Args(other, allow: true))["status"], Is.EqualTo("start_requested"));
            playnite.Api.Received(1).StartGame(other.Id);
        }

        [Test]
        public void PlayActionChoiceOnThePc_IsReported()
        {
            var game = OtherGame("Two Actions", g => g.IsInstalled = true);
            using (var chosen = new ManualResetEventSlim())
            {
                playnite.Api.When(a => a.StartGame(game.Id)).Do(_ => chosen.Wait(10000));

                var result = Tool(TimeSpan.FromMilliseconds(300)).Run(Args(game));

                Assert.That((string)result["status"], Is.EqualTo("waiting_for_confirmation"));
                Assert.That((bool)result["needs_confirmation"], Is.True);
                Assert.That((string)result["message"], Does.Contain("which play action"));
                chosen.Set();
                FlushUi();
            }

            Assert.That(budget.Remaining, Is.EqualTo(99));
        }

        [Test]
        public void RepeatCallsWhileADialogIsOpen_DoNotAskPlayniteAgain()
        {
            // Playnite sets IsLaunching only after the play-action dialog closes, and the dialog's message loop runs
            // queued work, so the game's own flags cannot stop a second request.
            var game = OtherGame("Two Actions", g => g.IsInstalled = true);
            using (var chosen = new ManualResetEventSlim())
            {
                // A modal dialog: a nested message loop on the UI thread until someone answers.
                playnite.Api.When(a => a.StartGame(game.Id)).Do(_ =>
                {
                    var frame = new System.Windows.Threading.DispatcherFrame();
                    ThreadPool.QueueUserWorkItem(__ =>
                    {
                        chosen.Wait(10000);
                        frame.Continue = false;
                    });
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                });
                Assert.That((string)Tool(TimeSpan.FromMilliseconds(300)).Run(Args(game))["status"], Is.EqualTo("waiting_for_confirmation"));

                Assert.That(Error(() => Tool(TimeSpan.FromMilliseconds(300)).Run(Args(game))),
                    Is.EqualTo(GameControlTool.PendingMessage(game.Id.ToString()) + " Nothing was started."));
                Assert.That(Error(() => new UninstallGameTool(playnite.Api, gate, watchers).Run(Ids(game))),
                    Is.EqualTo("'Two Actions' has a Playnite request still waiting (possibly a dialog on the PC). Nothing was uninstalled."));
                playnite.Api.DidNotReceive().UninstallGame(Arg.Any<Guid>());

                chosen.Set();

                // The answer closes the dialog's loop a moment later; the request then finishes on the UI thread.
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (watchers.HasPendingPlayniteCall(game.Id) && DateTime.UtcNow < deadline)
                {
                    Thread.Sleep(10);
                }

                FlushUi();
                playnite.Api.Received(1).StartGame(game.Id);
                Assert.That(watchers.HasPendingPlayniteCall(game.Id), Is.False);

                // Once answered, the game can be started again (the dialog now closes at once).
                Assert.That((string)Tool().Run(Args(game))["status"], Is.EqualTo("start_requested"));
                playnite.Api.Received(2).StartGame(game.Id);
            }
        }

        [Test]
        public void PendingRequests_AreClaimedOncePerGame()
        {
            // Two calls that both passed the check claim the game; only the first gets it.
            var id = Guid.NewGuid();
            Assert.That(watchers.TryBeginPlayniteCall(id), Is.True);
            Assert.That(watchers.TryBeginPlayniteCall(id), Is.False);
            Assert.That(watchers.TryBeginPlayniteCall(Guid.NewGuid()), Is.True);
            watchers.EndPlayniteCall(id);
            Assert.That(watchers.TryBeginPlayniteCall(id), Is.True);
        }

        [Test]
        public void HourlyLimit_IsChecked()
        {
            var game = OtherGame("G", g => g.IsInstalled = true);
            gate = new WriteGate(new ChangeBudget(1), null);
            gate.Budget.Record(1);
            Assert.That(Error(() => Tool().Run(Args(game))), Does.StartWith("This call would make 1 changes, but only 0 more are allowed"));
            playnite.Api.DidNotReceive().StartGame(Arg.Any<Guid>());
        }

        [Test]
        public void BusyUiThread_DoesNotRunLater()
        {
            var game = OtherGame("G", g => g.IsInstalled = true);
            using (var release = new ManualResetEventSlim())
            {
                UiThread.Dispatcher.BeginInvoke(new Action(() => release.Wait(10000)));
                Assert.That(Error(() => Tool(TimeSpan.FromMilliseconds(200)).Run(Args(game))), Does.StartWith("Playnite's window is busy"));
                release.Set();
                FlushUi();
            }

            playnite.Api.DidNotReceive().StartGame(Arg.Any<Guid>());
            Assert.That(Journal(), Is.Empty);
        }
    }

    public class SteamWatcherTests : GameControlTestBase
    {
        private Game StartInstall()
        {
            var game = SteamGame();
            new InstallGameTool(playnite.Api, gate, watchers).Run(Ids(game));
            return game;
        }

        private Game StartUninstall()
        {
            steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 4, "Parkitect");
            var folder = steam.MakeGameFolder(steam.LibraryDir, "Parkitect");
            var game = SteamGame(setup: g => { g.IsInstalled = true; g.InstallDirectory = folder; });
            new UninstallGameTool(playnite.Api, gate, watchers).Run(Ids(game));
            return game;
        }

        private JObject LastJournal() => Journal().Last();

        [Test]
        public void Install_UpdatesTheGameLikePlayniteWhenSteamIsDone()
        {
            var game = StartInstall();
            var watcher = watchers.Get(game.Id);

            Assert.That(watcher.Poll(), Is.False, "no manifest yet");
            steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 1042, "Parkitect", bytesToDownload: 784710992, bytesDownloaded: 0, sizeOnDisk: 0);
            steam.Log("AppID 453090 update started : download 0/784710992, store 0/0, reuse 0/0, delta 0/0, stage 0/1363552134 ");
            Assert.That(watcher.Poll(), Is.False, "downloading");
            steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 4 | 1024 | 256, "Parkitect");
            Assert.That(watcher.Poll(), Is.False, "installed but the update is still running");
            Assert.That((game.IsInstalling, game.IsInstalled), Is.EqualTo((true, false)));

            var folder = steam.MakeGameFolder(steam.LibraryDir, "Parkitect");
            steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 4, "Parkitect", sizeOnDisk: 1363552134);
            steam.Log("AppID 453090 finished update, 4 mounted depots (BuildID 26639076) : 453092 (8812048072041698248),");
            var updates = playnite.Games.Updates.Count;
            Assert.That(watcher.Poll(), Is.True);

            // GamesEditor.Controllers_Installed: IsInstalling false, IsInstalled true, InstallDirectory from the controller.
            Assert.That((game.IsInstalling, game.IsInstalled, game.InstallDirectory), Is.EqualTo((false, true, folder)));
            Assert.That(game.InstallSize, Is.EqualTo(1363552134UL));
            Assert.That(playnite.Games.Updates.Skip(updates).Single().Thread, Is.SameAs(UiThread.Dispatcher.Thread));
            Assert.That(watcher.Outcome, Is.EqualTo(WatchOutcome.Installed));
            Assert.That(watchers.Get(game.Id), Is.Null);

            var entry = LastJournal();
            Assert.That(((string)entry["event"], (int)entry["changes"], (string)entry["install_directory"]), Is.EqualTo(("installed", 0, folder)));
            Assert.That((string)entry["call"], Is.EqualTo((string)Journal()[0]["call"]));
        }

        [Test]
        public void Install_FailureInTheContentLog_ClearsInstalling()
        {
            // A failure from before this install started is not about it.
            steam.Log("Failed installing AppID 453090 (No connection)");
            var game = StartInstall();
            var watcher = watchers.Get(game.Id);
            Assert.That(watcher.Poll(), Is.False);

            steam.Log("AppID 453090 update canceled : Priority (Suspended)", "AppID 4530901 state changed : Uninstalled,");
            Assert.That(watcher.Poll(), Is.False, "suspended downloads resume, and other apps don't count");

            steam.Log("Failed installing AppID 453090 (No connection)");
            Assert.That(watcher.Poll(), Is.True);
            Assert.That((game.IsInstalling, game.IsInstalled), Is.EqualTo((false, false)));
            Assert.That(watcher.Outcome, Is.EqualTo(WatchOutcome.Failed));
            Assert.That((string)LastJournal()["detail"], Does.EndWith("Failed installing AppID 453090 (No connection)"));
        }

        [Test]
        public void Install_ManifestRemoved_IsCanceled()
        {
            var game = StartInstall();
            var watcher = watchers.Get(game.Id);
            steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 1042, "Parkitect", bytesDownloaded: 0);
            Assert.That(watcher.Poll(), Is.False);
            steam.DeleteManifest(steam.LibraryDir, AppId);
            Assert.That(watcher.Poll(), Is.False, "one check without the manifest may be a bad read");
            Assert.That(watcher.Poll(), Is.True);
            Assert.That(watcher.Outcome, Is.EqualTo(WatchOutcome.Canceled));
            Assert.That(game.IsInstalling, Is.False);
        }

        [Test]
        public void Install_TimesOutAfterSixHours()
        {
            var game = StartInstall();
            var watcher = watchers.Get(game.Id);
            steam.UtcNow += TimeSpan.FromHours(6) - TimeSpan.FromSeconds(1);
            Assert.That(watcher.Poll(), Is.False);
            steam.UtcNow += TimeSpan.FromSeconds(1);
            Assert.That(watcher.Poll(), Is.True);
            Assert.That(watcher.Outcome, Is.EqualTo(WatchOutcome.TimedOut));
            Assert.That((game.IsInstalling, game.IsInstalled), Is.EqualTo((false, false)));
            Assert.That((string)LastJournal()["event"], Is.EqualTo("timedout"));
        }

        [Test]
        public void Uninstall_UpdatesTheGameLikePlayniteWhenSteamIsDone()
        {
            var game = StartUninstall();
            var watcher = watchers.Get(game.Id);
            steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 2 | 4 | 32 | 2048, "Parkitect");
            Assert.That(watcher.Poll(), Is.False, "uninstalling");

            steam.DeleteManifest(steam.LibraryDir, AppId);
            steam.Log("AppID 453090 state changed : Uninstalled,", "AppID 453090 finished uninstall (No Error)");
            Assert.That(watcher.Poll(), Is.False, "one check without the manifest may be a bad read");
            Assert.That(watcher.Poll(), Is.True);

            // GamesEditor.Controllers_Uninstalled: IsUninstalling false, IsInstalled false, InstallDirectory empty.
            Assert.That((game.IsUninstalling, game.IsInstalled, game.InstallDirectory), Is.EqualTo((false, false, string.Empty)));
            Assert.That((string)LastJournal()["event"], Is.EqualTo("uninstalled"));
        }

        [Test]
        public void Uninstall_TimesOutAfterFiveMinutes()
        {
            var game = StartUninstall();
            var watcher = watchers.Get(game.Id);
            steam.UtcNow += TimeSpan.FromMinutes(5);
            Assert.That(watcher.Poll(), Is.True);
            Assert.That((game.IsUninstalling, game.IsInstalled), Is.EqualTo((false, true)));
            Assert.That(watcher.Outcome, Is.EqualTo(WatchOutcome.TimedOut));
        }

        [Test]
        public void StopAll_ClearsTheFlagsAndStopsWatching()
        {
            var game = StartInstall();
            var watcher = watchers.Get(game.Id);

            watchers.StopAll();

            Assert.That(game.IsInstalling, Is.False);
            Assert.That(watcher.Outcome, Is.EqualTo(WatchOutcome.Stopped));
            Assert.That((string)LastJournal()["event"], Is.EqualTo("stopped"));
            steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 4, "Parkitect");
            Assert.That(watcher.Poll(), Is.True);
            Assert.That(game.IsInstalled, Is.False, "a stopped watcher changes nothing more");
            Assert.That(watchers.Watch(game.Id, "x", AppId, WatchKind.Install, "install_game", "c"), Is.Null);
        }

        [Test]
        public void GameThatCannotBeSaved_DoesNotThrowOnTheUiThread()
        {
            var game = StartInstall();
            var watcher = watchers.Get(game.Id);
            steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 4, "Parkitect");
            playnite.Games.FailUpdate = _ => true;

            Assert.That(watcher.Poll(), Is.True);
            Assert.That((string)LastJournal()["error"], Is.EqualTo("Disk full"));
        }

        [Test]
        public void RemovedGame_IsJournaled()
        {
            var game = StartInstall();
            var watcher = watchers.Get(game.Id);
            playnite.Games.Remove(game.Id);
            steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 4, "Parkitect");
            Assert.That(watcher.Poll(), Is.True);
            Assert.That((string)LastJournal()["error"], Is.EqualTo("The game is no longer in the library."));
        }

        // ---- review fixes ----

        private void TruncateManifest() =>
            File.WriteAllText(steam.ManifestPath(steam.LibraryDir, AppId), "\"AppState\"\n{\n\t\"appid\"\t\t\"453090\"\n\t\"StateFl");

        [Test]
        public void Install_AManifestSteamIsWriting_IsNotACancel()
        {
            var game = StartInstall();
            var watcher = watchers.Get(game.Id);
            steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 1042, "Parkitect", bytesDownloaded: 0);
            Assert.That(watcher.Poll(), Is.False);

            // Half-written, then held open with no sharing: neither says the manifest is gone.
            TruncateManifest();
            Assert.That(watcher.Poll(), Is.False);
            Assert.That(watcher.Poll(), Is.False);
            steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 1042, "Parkitect", bytesDownloaded: 0);
            using (steam.Lock(steam.ManifestPath(steam.LibraryDir, AppId)))
            {
                Assert.That(watcher.Poll(), Is.False);
                Assert.That(watcher.Poll(), Is.False);
            }

            Assert.That((watcher.Outcome, game.IsInstalling), Is.EqualTo(((WatchOutcome?)null, true)));

            // A missing manifest between two unreadable ones does not add up to two checks in a row.
            steam.DeleteManifest(steam.LibraryDir, AppId);
            Assert.That(watcher.Poll(), Is.False);
            steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 1042, "Parkitect", bytesDownloaded: 0);
            Assert.That(watcher.Poll(), Is.False);
            steam.DeleteManifest(steam.LibraryDir, AppId);
            Assert.That(watcher.Poll(), Is.False);
            Assert.That(watcher.Poll(), Is.True);
            Assert.That(watcher.Outcome, Is.EqualTo(WatchOutcome.Canceled));
        }

        [Test]
        public void Uninstall_AManifestSteamIsWriting_IsNotAnUninstall()
        {
            var game = StartUninstall();
            var watcher = watchers.Get(game.Id);

            TruncateManifest();
            for (var i = 0; i < 3; i++)
            {
                Assert.That(watcher.Poll(), Is.False);
            }

            steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 4, "Parkitect");
            using (steam.Lock(steam.ManifestPath(steam.LibraryDir, AppId)))
            {
                for (var i = 0; i < 3; i++)
                {
                    Assert.That(watcher.Poll(), Is.False);
                }
            }

            Assert.That((game.IsUninstalling, game.IsInstalled, watcher.Outcome), Is.EqualTo((true, true, (WatchOutcome?)null)));
            Assert.That(game.InstallDirectory, Is.Not.Empty);
        }

        [Test]
        public void Install_AFailureSteamLogsWhileStarting_IsSeen()
        {
            steam.Log("AppID 1 update started");
            steam.OnStart = _ => steam.Log("Failed installing AppID 453090 (Disk write failure)");
            var game = StartInstall();
            var watcher = watchers.Get(game.Id);

            Assert.That(watcher.Poll(), Is.True);
            Assert.That(watcher.Outcome, Is.EqualTo(WatchOutcome.Failed));
            Assert.That(game.IsInstalling, Is.False);
        }

        [Test]
        public void Install_AFailureLoggedJustBeforeSteamStartsANewLog_IsSeen()
        {
            steam.Log(Enumerable.Range(0, 50).Select(i => $"AppID 1 line {i}").ToArray());
            var game = StartInstall();
            var watcher = watchers.Get(game.Id);

            steam.Log("Failed installing AppID 453090 (No connection)");
            File.Move(steam.LogPath, steam.PreviousLogPath);
            File.WriteAllText(steam.LogPath, "[2026-12-15 12:00:00] new log\r\n");

            Assert.That(watcher.Poll(), Is.True);
            Assert.That(watcher.Outcome, Is.EqualTo(WatchOutcome.Failed));
        }

        [TestCase(null)]
        [TestCase("music")]
        public void Install_WithoutAGameFolder_IsNotMarkedInstalled(string folder)
        {
            var game = StartInstall();
            var watcher = watchers.Get(game.Id);
            if (folder != null)
            {
                Directory.CreateDirectory(Path.Combine(steam.LibraryDir, "steamapps", folder, "Parkitect"));
            }

            steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 4, "Parkitect");
            Assert.That(watcher.Poll(), Is.True);

            // Like the Steam add-on, which leaves such installs out of the library.
            Assert.That((game.IsInstalling, game.IsInstalled, game.InstallDirectory ?? ""), Is.EqualTo((false, false, "")));
            Assert.That((string)LastJournal()["event"], Is.EqualTo("installed_without_folder"));
        }

        [Test]
        public void RealClientDelay_HoldsNoThreadAndStopsWhenCanceled()
        {
            using (var cancel = new CancellationTokenSource())
            {
                var delay = new SteamClient().Delay(TimeSpan.FromMinutes(5), cancel.Token);
                Assert.That(delay.IsCompleted, Is.False);
                cancel.Cancel();
                Assert.That(delay.Wait(5000), Is.True);
                Assert.That(delay.Result, Is.False);
            }

            Assert.That(new SteamClient().Delay(TimeSpan.FromMilliseconds(1), CancellationToken.None).Result, Is.True);
        }

        [Test]
        public void Loop_PollsEveryTenSecondsUntilInstalled()
        {
            watchers = new SteamWatchers(playnite.Api, new SteamLocal(steam), gate);
            var game = SteamGame();
            var intervals = new List<DateTime>();
            steam.BeforeWait = n =>
            {
                intervals.Add(steam.UtcNow);
                if (n == 3)
                {
                    steam.MakeGameFolder(steam.LibraryDir, "Parkitect");
                    steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 4, "Parkitect");
                }
            };

            new InstallGameTool(playnite.Api, gate, watchers).Run(Ids(game));

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (game.IsInstalling && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(10);
            }

            Assert.That((game.IsInstalling, game.IsInstalled), Is.EqualTo((false, true)));
            Assert.That(intervals.Zip(intervals.Skip(1), (a, b) => b - a).Distinct(), Is.EqualTo(new[] { TimeSpan.FromSeconds(10) }));
            Assert.That(steam.Waits, Is.EqualTo(3));
        }

        [Test]
        public void Loop_StopsWhenTheServerStops()
        {
            watchers = new SteamWatchers(playnite.Api, new SteamLocal(steam), gate);
            var game = SteamGame();
            var waiting = new ManualResetEventSlim();
            steam.BeforeWait = _ => waiting.Set();
            new InstallGameTool(playnite.Api, gate, watchers).Run(Ids(game));
            Assert.That(waiting.Wait(5000), Is.True);

            watchers.StopAll();
            var waits = steam.Waits;
            Thread.Sleep(100);
            Assert.That(steam.Waits, Is.LessThanOrEqualTo(waits + 1));
            Assert.That(game.IsInstalling, Is.False);
        }
    }

    public class SteamFilesTests : GameControlTestBase
    {
        [Test]
        public void LibraryFolders_ParseSteamsFormat()
        {
            var local = new SteamLocal(steam);
            var libraries = local.Libraries(withFreeSpace: true);
            Assert.That(libraries.Select(l => (l.Index, l.Path, l.FreeBytes)), Is.EqualTo(new[]
            {
                ("0", steam.SteamDir, (long?)100_000_000_000),
                ("1", steam.LibraryDir, (long?)812_300_000_000)
            }));

            // A library whose folder is gone (an unplugged drive) is left out, like the Steam add-on does.
            steam.WriteLibraryFolders(steam.SteamDir, Path.Combine(steam.Root, "Unplugged"), steam.LibraryDir);
            Assert.That(local.Libraries().Select(l => l.Index), Is.EqualTo(new[] { "0", "2" }));
        }

        [Test]
        public void LibraryFolders_UseTheFilesKeys_AndNeverAddASecondZero()
        {
            var local = new SteamLocal(steam);

            // Steam's own folder written differently (case, slashes, trailing separator) is the same library.
            steam.WriteLibraryFolders(steam.SteamDir.ToUpperInvariant().Replace('\\', '/') + "/", steam.LibraryDir);
            Assert.That(local.Libraries().Select(l => l.Index), Is.EqualTo(new[] { "0", "1" }));

            // Keys with a gap after a library was removed: the key, not the position, is what +app_install takes.
            var text = File.ReadAllText(Path.Combine(steam.SteamDir, "steamapps", "libraryfolders.vdf")).Replace("\t\"1\"\n", "\t\"3\"\n");
            File.WriteAllText(Path.Combine(steam.SteamDir, "steamapps", "libraryfolders.vdf"), text);
            var libraries = local.Libraries();
            Assert.That(libraries.Select(l => l.Index), Is.EqualTo(new[] { "0", "3" }));
            Assert.That(SteamLocal.SamePath(libraries[1].Path, steam.LibraryDir), Is.True);

            // "0" taken by another folder: Steam's own folder is not added with a duplicate key.
            steam.WriteLibraryFolders(steam.LibraryDir);
            Assert.That(local.Libraries().Select(l => (l.Index, l.Path)), Is.EqualTo(new[] { ("0", steam.LibraryDir) }));
        }

        [Test]
        public void ContentLog_AfterSteamStartsANewLog_ReadsTheRestOfThePreviousOneFirst()
        {
            var local = new SteamLocal(steam);
            File.WriteAllText(steam.LogPath, "[2026-12-15 11:00:00] old 1\r\n");
            long offset = 0;
            Assert.That(local.ReadLog(ref offset), Is.EqualTo(new[] { "[2026-12-15 11:00:00] old 1" }));

            File.AppendAllText(steam.LogPath, "[2026-12-15 11:00:01] old 2\r\n");
            File.Move(steam.LogPath, steam.PreviousLogPath);
            File.WriteAllText(steam.LogPath, "[2026-12-15 11:00:02] new\r\n");

            Assert.That(local.ReadLog(ref offset), Is.EqualTo(new[] { "[2026-12-15 11:00:01] old 2", "[2026-12-15 11:00:02] new" }));
            Assert.That(offset, Is.EqualTo(new FileInfo(steam.LogPath).Length));
            Assert.That(local.ReadLog(ref offset), Is.Empty);
        }

        [Test]
        public void Vdf_HandlesEscapesCommentsAndOldStyleLibraries()
        {
            var root = Vdf.Parse("// comment\n\"LibraryFolders\"\n{\n\t\"TimeNextStatsReport\"\t\t\"1\"\n\t\"1\"\t\t\"D:\\\\Games\\\\Steam \\\"x\\\"\"\n}\n");
            Assert.That(root["libraryfolders"].Get("1"), Is.EqualTo("D:\\Games\\Steam \"x\""));
            Assert.Throws<FormatException>(() => Vdf.Parse("\"a\" { \"b\" \"c\""));
        }

        [Test]
        public void AppManifest_ParsesSteamsFormat()
        {
            steam.WriteManifest(steam.LibraryDir, 2844850, "FANTASIAN Neo Dimension", 1042, "FANTASIAN Neo Dimension",
                bytesToDownload: 11457697024, bytesDownloaded: 2864424256, sizeOnDisk: 0);
            var manifest = AppManifest.Parse(File.ReadAllText(steam.ManifestPath(steam.LibraryDir, 2844850)));

            Assert.That((manifest.AppId, manifest.Name, manifest.StateFlags, manifest.InstallDir), Is.EqualTo((2844850L, "FANTASIAN Neo Dimension", 1042L, "FANTASIAN Neo Dimension")));
            Assert.That((manifest.BytesToDownload, manifest.BytesDownloaded), Is.EqualTo(((long?)11457697024, (long?)2864424256)));
            Assert.That(manifest.StateNames, Is.EqualTo(new[] { "UpdateRequired", "Locked", "UpdateStarted" }));
            Assert.That((manifest.HasInstalledFlag, manifest.IsFullyInstalled, manifest.IsUpdating), Is.EqualTo((false, false, true)));
        }

        [Test]
        public void ContentLog_TailReadsWholeLinesOnly()
        {
            var local = new SteamLocal(steam);
            var filler = new string('x', 1000);
            File.WriteAllText(steam.LogPath, string.Concat(Enumerable.Range(0, 400).Select(i => $"[2026-12-15 11:00:00] line {i} {filler}\r\n")));

            long offset = 0;
            var lines = local.ReadLog(ref offset);
            Assert.That(lines.First(), Does.StartWith("[2026-12-15 11:00:00] line "), "a line cut by the size limit is dropped");
            Assert.That(lines.Last(), Does.StartWith("[2026-12-15 11:00:00] line 399 "));
            Assert.That(offset, Is.EqualTo(new FileInfo(steam.LogPath).Length));

            File.AppendAllText(steam.LogPath, "[2026-12-15 11:00:01] AppID 1 finished uninstall (No Error)\r\n[2026-12-15 11:00:01] half");
            Assert.That(local.ReadLog(ref offset), Is.EqualTo(new[] { "[2026-12-15 11:00:01] AppID 1 finished uninstall (No Error)" }));
            File.AppendAllText(steam.LogPath, " written\r\n");
            Assert.That(local.ReadLog(ref offset), Is.EqualTo(new[] { "[2026-12-15 11:00:01] half written" }));

            // Steam started a new log.
            File.WriteAllText(steam.LogPath, "[2026-12-15 12:00:00] new\r\n");
            Assert.That(local.ReadLog(ref offset), Is.EqualTo(new[] { "[2026-12-15 12:00:00] new" }));
        }

        [Test]
        public void ContentLog_LinesAboutAnApp()
        {
            var lines = new[]
            {
                "[2026-12-15 11:47:43] AppID 453090 state changed : Uninstalled,",
                "[2026-12-15 11:47:44] AppID 4530901 state changed : Fully Installed,",
                "[2026-12-15 11:48:00] Failed installing AppID 453090 (No connection)"
            };
            Assert.That(SteamLocal.LinesAbout(lines, 453090, 5), Is.EqualTo(new[] { lines[0], lines[2] }));
            Assert.That(SteamLocal.InstallFailure(lines, 453090), Is.EqualTo(lines[2]));
            Assert.That(SteamLocal.InstallFailure(lines, 4530901), Is.Null);
            Assert.That(SteamLocal.LineTime(lines[0]), Is.EqualTo(new DateTime(2026, 12, 15, 11, 47, 43)));
        }

        [Test]
        public void SteamAppIds()
        {
            var steamGame = SteamGame();
            var other = OtherGame("Other");
            other.GameId = "453090";
            Assert.That(SteamLocal.AppIdOf(steamGame), Is.EqualTo(AppId));
            Assert.That(SteamLocal.AppIdOf(other), Is.Null);
            Assert.That(SteamLocal.PluginId, Is.EqualTo(Guid.Parse("CB91DFC9-B977-43BF-8E70-55F46E410FAB")));
        }
    }

    public class GetInstallStatusToolTests : GameControlTestBase
    {
        [Test]
        public void ReportsPlaynitesAndSteamsView()
        {
            var downloading = SteamGame(setup: g => g.IsInstalling = true);
            steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 1042, "Parkitect", bytesToDownload: 784710992, bytesDownloaded: 392355496, sizeOnDisk: 0);
            steam.Log("AppID 453090 update started : download 0/784710992, store 0/0, reuse 0/0, delta 0/0, stage 0/1363552134 ",
                "AppID 453090 App update changed : Running Update,Downloading,Staging,");
            var gone = SteamGame("Gone", 100);
            var other = OtherGame("Other", g => { g.IsInstalled = true; g.InstallDirectory = @"D:\Games\Other"; });
            watchers.Watch(downloading.Id, downloading.Name, AppId, WatchKind.Install, "install_game", "abc");

            var result = new GetInstallStatusTool(playnite.Api, watchers).Run(new JObject
            {
                ["ids"] = new JArray(downloading.Id.ToString(), gone.Id.ToString(), other.Id.ToString(), "missing")
            }.ToString());

            Assert.That((bool)result["steam_running"], Is.True);
            var rows = result["games"];
            Assert.That(rows[0]["playnite"].Compact(), Is.EqualTo(
                "{\"installed\":false,\"installing\":true,\"uninstalling\":false,\"running\":false,\"launching\":false,\"install_directory\":null}"));
            var status = rows[0]["steam"];
            Assert.That((string)status["state"], Is.EqualTo("UpdateRequired, Locked, UpdateStarted"));
            Assert.That(((long)status["state_flags"], (bool)status["installed"], (string)status["library"]), Is.EqualTo((1042L, false, steam.LibraryDir)));
            Assert.That(((long)status["bytes_downloaded"], (long)status["bytes_to_download"], (double)status["download_percent"]), Is.EqualTo((392355496L, 784710992L, 50.0)));
            Assert.That((string)status["last_log_line"], Does.EndWith("AppID 453090 App update changed : Running Update,Downloading,Staging,"));
            Assert.That((string)rows[0]["watching"]["kind"], Is.EqualTo("install"));

            Assert.That((string)rows[1]["steam"]["state"], Is.EqualTo("not installed (no app manifest in any Steam library)"));
            Assert.That(rows[1]["steam"]["last_log_line"], Is.Null);
            Assert.That(rows[2]["steam"], Is.Null);
            Assert.That((string)rows[2]["playnite"]["install_directory"], Is.EqualTo(@"D:\Games\Other"));
            Assert.That(result["not_found"].Strings(), Is.EqualTo(new[] { "missing" }));
            Assert.That(steam.Started, Is.Empty);
        }

        [Test]
        public void Progress_SaysWhetherBytesMoveBetweenCalls()
        {
            var game = SteamGame(setup: g => g.IsInstalling = true);
            var clock = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
            var tool = new GetInstallStatusTool(playnite.Api, watchers, progress: new InstallProgress(() => clock));
            JToken Progress() => tool.Run(Ids(game))["games"][0]["steam"]["progress"];

            steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 1026, "Parkitect", bytesToDownload: 1000000000, bytesDownloaded: 100000000,
                bytesToStage: 2000000000, bytesStaged: 0);
            var first = Progress();
            Assert.That(((bool)first["done"], first["progressing"].Type), Is.EqualTo((false, JTokenType.Null)));
            Assert.That(((double)first["download_percent"], (double)first["install_percent"]), Is.EqualTo((10.0, 0.0)));
            Assert.That((string)first["summary"], Does.StartWith("running; call again"));

            clock = clock.AddSeconds(10);
            steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 1026, "Parkitect", bytesToDownload: 1000000000, bytesDownloaded: 400000000,
                bytesToStage: 2000000000, bytesStaged: 100000000);
            var moving = Progress();
            Assert.That(((bool)moving["progressing"], (string)moving["summary"]), Is.EqualTo((true, "progressing")));
            Assert.That(moving["since_last_check"].Compact(), Is.EqualTo("{\"seconds\":10.0,\"bytes\":400000000,\"mb_per_second\":40.0}"));

            // Staging alone (downloaded bytes steady) is still progress.
            clock = clock.AddSeconds(10);
            steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 1026, "Parkitect", bytesToDownload: 1000000000, bytesDownloaded: 400000000,
                bytesToStage: 2000000000, bytesStaged: 300000000);
            Assert.That((bool)Progress()["progressing"], Is.True);

            clock = clock.AddSeconds(60);
            var quiet = Progress();
            Assert.That((quiet["progressing"].Type, (long)quiet["no_progress_for_seconds"]), Is.EqualTo((JTokenType.Null, 60L)));
            Assert.That((string)quiet["summary"], Does.StartWith("running, no new bytes"));

            clock = clock.AddMinutes(3);
            var stalled = Progress();
            Assert.That(((bool)stalled["progressing"], (long)stalled["no_progress_for_seconds"]), Is.EqualTo((false, 240L)));
            Assert.That((string)stalled["summary"], Does.StartWith("stalled: no bytes downloaded or installed for 4 minutes"));

            steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 1026 | 512, "Parkitect", bytesToDownload: 1000000000, bytesDownloaded: 400000000,
                bytesToStage: 2000000000, bytesStaged: 300000000, updateResult: 12);
            var paused = Progress();
            Assert.That(((bool)paused["progressing"], (long)paused["update_result"]), Is.EqualTo((false, 12L)));
            Assert.That((string)paused["summary"], Does.StartWith("paused"));

            steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 4, "Parkitect");
            var done = Progress();
            Assert.That(done.Compact(), Is.EqualTo("{\"done\":true,\"summary\":\"done: installed and no download or update running\"}"));
        }

        [Test]
        public void WaitSeconds_ReturnsAsSoonAsTheInstallFinishes()
        {
            var game = SteamGame(setup: g => g.IsInstalling = true);
            steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 1026, "Parkitect", bytesToDownload: 1000, bytesDownloaded: 10);
            var tool = new GetInstallStatusTool(playnite.Api, watchers, progress: new InstallProgress(), pollInterval: TimeSpan.FromMilliseconds(50));
            var finisher = System.Threading.Tasks.Task.Run(() =>
            {
                System.Threading.Thread.Sleep(300);
                steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 4, "Parkitect");
            });

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var result = tool.Run(new JObject { ["ids"] = new JArray(game.Id.ToString()), ["wait_seconds"] = 60 }.ToString());
            finisher.Wait();
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(10)));
            Assert.That((bool)result["games"][0]["steam"]["progress"]["done"], Is.True);
        }

        [Test]
        public void WaitSeconds_MeasuresProgressOverTheWait()
        {
            var game = SteamGame(setup: g => g.IsInstalling = true);
            steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 1026, "Parkitect", bytesToDownload: 1000, bytesDownloaded: 10);
            var tool = new GetInstallStatusTool(playnite.Api, watchers, progress: new InstallProgress(), pollInterval: TimeSpan.FromMilliseconds(50));
            var mover = System.Threading.Tasks.Task.Run(() =>
            {
                System.Threading.Thread.Sleep(300);
                steam.WriteManifest(steam.LibraryDir, AppId, "Parkitect", 1026, "Parkitect", bytesToDownload: 1000, bytesDownloaded: 500);
            });

            var result = tool.Run(new JObject { ["ids"] = new JArray(game.Id.ToString()), ["wait_seconds"] = 1 }.ToString());
            mover.Wait();
            var progress = result["games"][0]["steam"]["progress"];
            Assert.That(((bool)progress["done"], (bool)progress["progressing"], (long)progress["since_last_check"]["bytes"]), Is.EqualTo((false, true, 490L)));
        }

        [Test]
        public void OtherGamesOnly_DoNotReadSteam()
        {
            var other = OtherGame("Other");
            var result = new GetInstallStatusTool(playnite.Api, watchers).Run(Ids(other));
            Assert.That(result["steam_running"], Is.Null);
            Assert.That(steam.RunningChecks, Is.EqualTo(0));
        }
    }

    public class ChangeJournalRestoreTests
    {
        [Test]
        public void LinesWithZeroChanges_AreNotCounted()
        {
            using (var dir = new TempDir())
            {
                var now = DateTime.UtcNow.ToString("o");
                var path = dir.Write("changes.jsonl",
                    $"{{\"time\":\"{now}\",\"tool\":\"install_game\"}}\n{{\"time\":\"{now}\",\"tool\":\"install_game\",\"event\":\"installed\",\"changes\":0}}\n");
                var budget = new ChangeBudget(10);
                budget.RestoreFrom(path);
                Assert.That(budget.Remaining, Is.EqualTo(9));
            }
        }
    }
}
