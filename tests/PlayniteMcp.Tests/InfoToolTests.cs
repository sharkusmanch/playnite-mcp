using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using NSubstitute;
using NUnit.Framework;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using PlayniteMcp.Tools;

namespace PlayniteMcp.Tests
{
    public class GetPlayniteInfoToolTests
    {
        private FakePlaynite playnite;
        private TempDir config;
        private TempDir app;
        private GetPlayniteInfoTool tool;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            config = new TempDir();
            app = new TempDir();
            playnite.Api.Paths.ConfigurationPath.Returns(config.Path);
            playnite.Api.Paths.ApplicationPath.Returns(app.Path);
            tool = new GetPlayniteInfoTool(playnite.Api);
        }

        [TearDown]
        public void TearDown()
        {
            playnite.Dispose();
            config.Dispose();
            app.Dispose();
        }

        private LibraryPlugin Library(string name, Guid id)
        {
            var plugin = Substitute.For<LibraryPlugin>(playnite.Api);
            plugin.Name.Returns(name);
            plugin.Id.Returns(id);
            return plugin;
        }

        [Test]
        public void DescribesTheInstallation()
        {
            var info = playnite.Api.ApplicationInfo;
            info.ApplicationVersion.Returns(new Version(10, 67));
            info.Mode.Returns(ApplicationMode.Fullscreen);
            info.IsPortable.Returns(true);
            info.InOfflineMode.Returns(false);

            var settings = playnite.Api.ApplicationSettings;
            settings.DesktopTheme.Returns("Playnite_builtin_DefaultDesktop");
            settings.FullscreenTheme.Returns("Playnite_builtin_DefaultFullscreen");
            settings.Language.Returns("en_US");
            settings.FontFamilyName.Returns((string)null);
            settings.PlaytimeImportMode.Returns(PlaytimeImportMode.NewImportsOnly);
            settings.AgeRatingOrgPriority.Returns(AgeRatingOrg.ESRB);
            settings.UpdateLibStartup.Returns(true);
            settings.StartOnBoot.Returns(true);
            settings.CloseToTray.Returns(true);
            settings.DatabasePath.Returns(@"C:\secret\library");
            settings.CompletionStatus.DefaultStatus.Returns(FakePlaynite.Id(playnite.Statuses, "Not Played"));

            config.Write(@"Extensions\a\extension.yaml", "Id: SteamLibrary_1\nName: Steam\nVersion: 2.30\nType: GameLibrary\nModule: SteamLibrary.dll");
            config.Write(@"Extensions\b\extension.yaml", "Id: PlayniteMcp\nVersion: 0.3.0\nType: GenericPlugin");
            app.Write(@"Extensions\c\extension.yaml", "Id: SteamLibrary_1\nName: Steam\nVersion: 2.10\nType: GameLibrary");
            playnite.Api.Addons.DisabledAddons.Returns(new List<string> { "playnitemcp", "DevAddon" });
            playnite.Api.Addons.Addons.Returns(new List<string> { "SteamLibrary_1", "PlayniteMcp", "DevAddon", "" });

            var steam = Guid.NewGuid();
            var gog = Guid.NewGuid();
            var removed = Guid.NewGuid();
            var plugins = new List<Plugin> { Library("Steam", steam), Library("GOG", gog) };
            playnite.Api.Addons.Plugins.Returns(plugins);
            playnite.Game("A", g => g.PluginId = steam);
            playnite.Game("B", g => g.PluginId = steam);
            playnite.Game("C", g => g.PluginId = removed);
            playnite.Game("D");

            Assert.That(tool.Run().Compact(), Is.EqualTo(Json.Parse(@"{
                'app': {'version':'10.67','mode':'fullscreen','portable':true},
                'settings': {'desktop_theme':'Playnite_builtin_DefaultDesktop','fullscreen_theme':'Playnite_builtin_DefaultFullscreen','language':'en_US',
                    'playtime_import':'new_imports_only','age_rating_org':'ESRB','default_completion_status':'Not Played',
                    'enabled':['library_update_every_startup','start_on_boot','close_to_tray']},
                'addons': [
                    {'id':'PlayniteMcp','version':'0.3.0','type':'GenericPlugin','disabled':true},
                    {'id':'SteamLibrary_1','name':'Steam','version':'2.30','type':'GameLibrary'},
                    {'id':'DevAddon','disabled':true}],
                'libraries': [
                    {'name':'Steam','id':'" + steam + @"','games':2},
                    {'name':'(not loaded)','id':'" + removed + @"','games':1},
                    {'name':'Playnite','games':1},
                    {'name':'GOG','id':'" + gog + @"','games':0}]
            }").Compact()));
        }

        [Test]
        public void UnsetValues_AreLeftOut()
        {
            // NSubstitute's defaults: null version and lists, empty strings, false flags, first enum values.
            Assert.That(tool.Run().Compact(), Is.EqualTo(Json.Parse(@"{
                'app': {'mode':'desktop'},
                'settings': {'playtime_import':'always','age_rating_org':'PEGI','enabled':[]},
                'addons': [],
                'libraries': []
            }").Compact()));
        }

        [Test]
        public void Sections_ChooseWhatIsReturned()
        {
            Assert.That(tool.Run("{'sections':['libraries','APP']}").Compact(), Is.EqualTo("{\"app\":{\"mode\":\"desktop\"},\"libraries\":[]}"));
            Assert.That(tool.Run("{'sections':'app'}").Compact(), Is.EqualTo("{\"app\":{\"mode\":\"desktop\"}}"));
        }

        [Test]
        public void UnknownSection_IsRefused()
        {
            var e = Assert.Throws<PlayniteMcp.Mcp.McpToolException>(() => tool.Run("{'sections':['app','themes']}"));
            Assert.That(e.Message, Is.EqualTo("Unknown section(s): themes. Valid: app, settings, addons, libraries."));
        }

        [Test]
        public void FailingSection_IsReportedAndTheRestStillReturned()
        {
            playnite.Api.ApplicationSettings.Returns((IPlayniteSettingsAPI)null);
            var result = tool.Run("{'sections':['app','settings']}");
            Assert.That(result["app"].Compact(), Is.EqualTo("{\"mode\":\"desktop\"}"));
            Assert.That((string)result["settings_error"], Is.Not.Empty);
            Assert.That(result["settings"], Is.Null);
        }

        [Test]
        public void UnknownDefaultCompletionStatus_ShowsItsId()
        {
            var id = Guid.NewGuid();
            playnite.Api.ApplicationSettings.CompletionStatus.DefaultStatus.Returns(id);
            Assert.That((string)tool.Run("{'sections':['settings']}")["settings"]["default_completion_status"], Is.EqualTo($"(unknown {id})"));
        }
    }

    public class GetRunningGameToolTests
    {
        private FakePlaynite playnite;
        private GetRunningGameTool tool;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            tool = new GetRunningGameTool(playnite.Api);
        }

        [TearDown]
        public void TearDown() => playnite.Dispose();

        [Test]
        public void NothingActive_ReturnsAnEmptyList()
        {
            playnite.Game("Idle", g => { g.IsInstalled = true; g.LastActivity = DateTime.Now; });
            Assert.That(tool.Run().Compact(), Is.EqualTo("{\"playing\":false,\"games\":[]}"));
        }

        [Test]
        public void EmptyLibrary_ReturnsAnEmptyList()
        {
            Assert.That(tool.Run().Compact(), Is.EqualTo("{\"playing\":false,\"games\":[]}"));
        }

        [Test]
        public void ActiveGames_AreListedNewestFirst()
        {
            var running = playnite.Game("Hades", g =>
            {
                g.IsRunning = true;
                g.SourceId = FakePlaynite.Id(playnite.Sources, "Steam");
                g.LastActivity = new DateTime(2026, 12, 15, 20, 31, 59);
            });
            var installing = playnite.Game("Celeste", g => g.IsInstalling = true);
            var uninstalling = playnite.Game("Old", g => { g.IsUninstalling = true; g.LastActivity = new DateTime(2020, 1, 2); });
            playnite.Game("Idle");

            Assert.That(tool.Run().Compact(), Is.EqualTo(Json.Parse(@"{'playing':true,'games':[
                {'id':'" + running.Id + @"','name':'Hades','state':'running','source':'Steam','last_activity':'2026-12-15 20:31'},
                {'id':'" + uninstalling.Id + @"','name':'Old','state':'uninstalling','last_activity':'2020-01-02 00:00'},
                {'id':'" + installing.Id + @"','name':'Celeste','state':'installing'}]}").Compact()));
        }

        [Test]
        public void Launching_CountsAsPlaying_InstallingDoesNot()
        {
            var game = playnite.Game("G", g => g.IsInstalling = true);
            Assert.That((bool)tool.Run()["playing"], Is.False);

            game.IsInstalling = false;
            game.IsLaunching = true;
            var result = tool.Run();
            Assert.That((bool)result["playing"], Is.True);
            Assert.That((string)result["games"][0]["state"], Is.EqualTo("launching"));
        }

        [Test]
        public void RunningWinsOverOtherStates()
        {
            playnite.Game("G", g => { g.IsRunning = true; g.IsLaunching = true; });
            Assert.That((string)tool.Run()["games"][0]["state"], Is.EqualTo("running"));
        }
    }

    public class ListEmulatorsToolTests
    {
        private FakePlaynite playnite;
        private TempDir dirs;
        private ListEmulatorsTool tool;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            dirs = new TempDir();
            playnite.Api.Paths.ApplicationPath.Returns(dirs.Path);
            tool = new ListEmulatorsTool(playnite.Api);
        }

        [TearDown]
        public void TearDown()
        {
            playnite.Dispose();
            dirs.Dispose();
        }

        private string Dir(string name) => Directory.CreateDirectory(Path.Combine(dirs.Path, name)).FullName;

        [Test]
        public void NoEmulators_ReturnsAnEmptyList()
        {
            Assert.That(tool.Run().Compact(), Is.EqualTo("{\"emulators\":[]}"));
        }

        [Test]
        public void Emulators_WithProfilesAndScanners()
        {
            var n64 = new Platform("Nintendo 64") { SpecificationId = "nintendo_64" };
            var psx = new Platform("Sony PlayStation");
            playnite.Platforms.Add(n64);
            playnite.Platforms.Add(psx);
            playnite.Api.Emulation.GetEmulator("retroarch").Returns(new EmulatorDefinition
            {
                Id = "retroarch",
                Profiles = new List<EmulatorDefinitionProfile>
                {
                    new EmulatorDefinitionProfile { Name = "Nintendo 64 (Mupen)", Platforms = new List<string> { "nintendo_64", "nintendo_64dd", "made_up" } }
                }
            });
            playnite.Api.Emulation.GetPlatform("nintendo_64dd").Returns(new EmulatedPlatform { Id = "nintendo_64dd", Name = "Nintendo 64DD" });

            var unknownPlatform = Guid.NewGuid();
            var retroarch = new Emulator("RetroArch")
            {
                BuiltInConfigId = "retroarch",
                InstallDir = Dir("RetroArch"),
                BuiltinProfiles = new ObservableCollection<BuiltInEmulatorProfile>
                {
                    new BuiltInEmulatorProfile { Id = "#builtin_1", Name = "N64", BuiltInProfileName = "Nintendo 64 (Mupen)", OverrideDefaultArgs = true, CustomArguments = "-f" },
                    new BuiltInEmulatorProfile { Id = "#builtin_2", Name = "Gone", BuiltInProfileName = "Gone", PreScript = "x" }
                },
                CustomProfiles = new ObservableCollection<CustomEmulatorProfile>
                {
                    new CustomEmulatorProfile
                    {
                        Id = "#custom_1", Name = "PSX", Platforms = new List<Guid> { psx.Id, unknownPlatform },
                        Executable = @"{EmulatorDir}\retroarch.exe", Arguments = new string('a', 310), ImageExtensions = new List<string> { "cue", "chd" },
                        StartupScript = "Start-Process secret", ExitScript = " "
                    }
                }
            };
            var missing = new Emulator("Dolphin") { InstallDir = @"{PlayniteDir}\Emulators\Dolphin" };
            playnite.Emulators.Add(retroarch);
            playnite.Emulators.Add(missing);
            Dir("Roms");

            playnite.GameScanners.Add(new GameScannerConfig { Name = "N64 roms", EmulatorId = retroarch.Id, EmulatorProfileId = "#builtin_1", Directory = @"{PlayniteDir}\Roms" });
            playnite.GameScanners.Add(new GameScannerConfig
            {
                Name = "PS1", EmulatorId = retroarch.Id, EmulatorProfileId = "#custom_9", Directory = @"{EmulatorDir}\psx",
                OverridePlatformId = psx.Id, InGlobalUpdate = false
            });
            var orphan = Guid.NewGuid();
            playnite.GameScanners.Add(new GameScannerConfig { Name = "Orphan", EmulatorId = orphan });

            var result = tool.Run();

            Assert.That(result.Compact(), Is.EqualTo(Json.Parse(@"{
                'emulators': [
                    {'name':'Dolphin','id':'" + missing.Id + @"','install_dir':'missing'},
                    {'name':'RetroArch','id':'" + retroarch.Id + @"','builtin':'retroarch','install_dir':'found','profiles':[
                        {'name':'N64','id':'#builtin_1','builtin_profile':'Nintendo 64 (Mupen)','platforms':['Nintendo 64','Nintendo 64DD','made_up'],'args':'-f'},
                        {'name':'Gone','id':'#builtin_2','scripts':['pre']},
                        {'name':'PSX','id':'#custom_1','custom':true,'platforms':['Sony PlayStation','(unknown " + unknownPlatform + @")'],
                            'exe':'{EmulatorDir}\\retroarch.exe','args':'" + new string('a', 300) + @"...','extensions':['cue','chd'],'scripts':['startup']}]}],
                'scanners': [
                    {'name':'N64 roms','emulator':'RetroArch','profile':'N64','dir':'{PlayniteDir}\\Roms'},
                    {'name':'Orphan','emulator':'(unknown " + orphan + @")','dir_state':'not set'},
                    {'name':'PS1','emulator':'RetroArch','profile':'(unknown #custom_9)','dir':'{EmulatorDir}\\psx','dir_state':'missing','platform':'Sony PlayStation','manual_only':true}]
            }").Compact()));
        }

        [Test]
        public void NullsFromTheDatabase_AreHandled()
        {
            playnite.Emulators.Add(new Emulator { Name = null });
            playnite.Emulators.Add(new Emulator("Empty")
            {
                BuiltInConfigId = "unknown_def",
                BuiltinProfiles = new ObservableCollection<BuiltInEmulatorProfile> { null, new BuiltInEmulatorProfile { Id = null, Name = null } },
                CustomProfiles = new ObservableCollection<CustomEmulatorProfile> { new CustomEmulatorProfile { Id = "#custom_x", Name = "X" } }
            });
            playnite.Api.Emulation.Returns((IEmulationAPI)null);

            var rows = tool.Run()["emulators"];
            Assert.That(rows.Compact(), Does.Contain("{\"name\":null,").And.Contain("\"install_dir\":\"not set\""));
            Assert.That(rows[1]["profiles"].Compact(), Is.EqualTo("[{},{\"name\":\"X\",\"id\":\"#custom_x\",\"custom\":true}]"));
        }

        [Test]
        public void EmulatorFilter_AlsoLimitsTheScanners()
        {
            var a = new Emulator("Dolphin");
            var b = new Emulator("PCSX2");
            playnite.Emulators.Add(a);
            playnite.Emulators.Add(b);
            playnite.GameScanners.Add(new GameScannerConfig { Name = "Wii", EmulatorId = a.Id });
            playnite.GameScanners.Add(new GameScannerConfig { Name = "PS2", EmulatorId = b.Id });

            var result = tool.Run("{'emulator':'dolph'}");
            Assert.That(result["emulators"].Select(r => (string)r["name"]), Is.EqualTo(new[] { "Dolphin" }));
            Assert.That(result["scanners"].Select(r => (string)r["name"]), Is.EqualTo(new[] { "Wii" }));
            Assert.That(tool.Run("{'emulator':'nothing'}").Compact(), Is.EqualTo("{\"emulators\":[]}"));
        }
    }
}
