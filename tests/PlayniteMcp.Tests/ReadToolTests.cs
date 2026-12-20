using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NUnit.Framework;
using Playnite.SDK.Plugins;
using Playnite.SDK.Models;
using PlayniteMcp.Mcp;
using PlayniteMcp.Tools;

namespace PlayniteMcp.Tests
{
    public class GetGameToolTests
    {
        private FakePlaynite playnite;
        private GetGameTool tool;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            tool = new GetGameTool(playnite.Api);
        }

        [TearDown]
        public void TearDown() => playnite.Dispose();

        [Test]
        public void ReturnsEveryDetail()
        {
            var p = playnite;
            var game = p.Game("Full", g =>
            {
                g.SourceId = FakePlaynite.Id(p.Sources, "Steam");
                g.GenreIds = FakePlaynite.Ids(p.Genres, "A", "B", "C", "D", "E");
                g.TagIds = FakePlaynite.Ids(p.Tags, "t");
                g.FeatureIds = FakePlaynite.Ids(p.Features, "f");
                g.SeriesIds = FakePlaynite.Ids(p.Series, "s");
                g.CategoryIds = FakePlaynite.Ids(p.Categories, "c");
                g.AgeRatingIds = FakePlaynite.Ids(p.AgeRatings, "PEGI 12");
                g.RegionIds = FakePlaynite.Ids(p.Regions, "World");
                g.ReleaseDate = new ReleaseDate(2020, 5, 7);
                g.Added = new DateTime(2023, 1, 5);
                g.Modified = new DateTime(2023, 2, 6);
                g.Version = "1.4";
                g.IsInstalled = true;
                g.InstallDirectory = @"D:\Games\Full";
                g.Hidden = true;
                g.Links = new ObservableCollection<Link> { new Link("Site", "http://x"), new Link("Empty", "") };
                g.Notes = "my notes";
                g.Description = "<p>Hello &amp; bye</p>";
            });

            var result = tool.Run("{'ids':['" + game.Id + "']}");

            Assert.That(result["not_found"], Is.Null);
            Assert.That(result["games"].Single().Compact(), Is.EqualTo(Json.Parse(@"{
                'id':'" + game.Id + @"','name':'Full','source':'Steam','installed':true,'release_year':2020,
                'genres':['A','B','C','D','E'],'hidden':true,'tags':['t'],'features':['f'],'series':['s'],'categories':['c'],
                'added':'2023-01-05','release_date':'2020-05-07','modified':'2023-02-06','age_ratings':['PEGI 12'],'regions':['World'],
                'version':'1.4','install_directory':'D:\\Games\\Full','links':[{'name':'Site','url':'http://x'}],
                'notes':'my notes','description':'Hello & bye',
                'play_history':{'playtime_seconds':0,'play_count':0,'added':'2023-01-05'},
                'settings':{'enable_system_hdr':false,'include_library_plugin_action':" + game.IncludeLibraryPluginAction.ToString().ToLowerInvariant() + @",'override_install_state':false}
                }").Compact()));
        }

        [Test]
        public void ShowsStoreIdAndLibraryName_ForAGameFromALibraryAddOn_AndNeitherForAManualGame()
        {
            var steam = Substitute.For<LibraryPlugin>(playnite.Api);
            steam.Name.Returns("Steam");
            var steamId = Guid.NewGuid();
            steam.Id.Returns(steamId);
            var plugins = new List<Plugin> { steam };
            playnite.Api.Addons.Plugins.Returns(plugins);

            var fromSteam = playnite.Game("Steamed", g => { g.PluginId = steamId; g.GameId = "1295510"; });
            var manual = playnite.Game("Manual", g => g.PluginId = Guid.Empty);

            var result = tool.Run("{'ids':['" + fromSteam.Id + "','" + manual.Id + "']}");
            var rows = result["games"].Cast<JObject>().ToList();

            Assert.That((string)rows[0]["store_id"], Is.EqualTo("1295510"));
            Assert.That((string)rows[0]["library"], Is.EqualTo("Steam"));
            Assert.That(rows[1]["store_id"], Is.Null);
            Assert.That(rows[1]["library"], Is.Null);
        }

        [Test]
        public void Images_NameTheLibraryFilesOrUrls_AndOmitUnsetSlots()
        {
            var game = playnite.Game("Pics", g =>
            {
                g.CoverImage = "abc\\cover.png";
                g.BackgroundImage = "https://example.com/bg.jpg";
            });
            var bare = playnite.Game("Bare");

            var result = tool.Run("{'ids':['" + game.Id + "','" + bare.Id + "']}");
            var rows = result["games"].Cast<JObject>().ToList();

            Assert.That(rows[0]["images"].Compact(), Is.EqualTo(Json.Parse("{'cover':'cover.png','background':'https://example.com/bg.jpg'}").Compact()));
            Assert.That(rows[1]["images"], Is.Null);
        }

        [Test]
        public void Images_HandleIconForwardSlashesAndBlankOrTrailingSeparatorValues()
        {
            var game = playnite.Game("Mixed", g =>
            {
                g.Icon = "abc/icon.ico";
                g.CoverImage = "abc\\";
                g.BackgroundImage = "   ";
            });

            var result = tool.Run("{'ids':['" + game.Id + "']}");

            Assert.That(result["games"].Single()["images"].Compact(), Is.EqualTo(Json.Parse("{'icon':'icon.ico'}").Compact()));
        }

        [Test]
        public void Launch_ShowsActionsRomsAndWhichScriptsAreSet_NeverTheirCode()
        {
            var emulator = new Emulator("RetroArch") { CustomProfiles = new ObservableCollection<CustomEmulatorProfile> { new CustomEmulatorProfile { Name = "SNES" } } };
            playnite.Emulators.Add(emulator);
            var profile = emulator.CustomProfiles[0];
            var game = playnite.Game("G", g =>
            {
                g.Playtime = 3725;
                g.PlayCount = 4;
                g.LastActivity = new DateTime(2026, 12, 1, 21, 30, 5);
                g.GameActions = new ObservableCollection<GameAction>
                {
                    new GameAction { Name = "Play", Type = GameActionType.File, Path = "{InstallDir}\\game.exe", Arguments = "-windowed", WorkingDir = "{InstallDir}", IsPlayAction = true },
                    new GameAction { Name = "SNES", Type = GameActionType.Emulator, EmulatorId = emulator.Id, EmulatorProfileId = profile.Id, AdditionalArguments = "--fullscreen", IsPlayAction = true },
                    new GameAction { Name = "Fix", Type = GameActionType.Script, Script = "Remove-Item C:\\secret" },
                    new GameAction { Name = "Wiki", Type = GameActionType.URL, Path = "https://wiki" }
                };
                g.Roms = new ObservableCollection<GameRom> { new GameRom("Game (USA)", @"D:\Roms\game.sfc") };
                g.PreScript = "Start-Process x";
                g.UseGlobalPostScript = false;
                g.EnableSystemHdr = true;
            });

            var details = tool.Run("{'ids':['" + game.Id + "']}")["games"][0];
            Assert.That(details["play_history"].Compact(), Is.EqualTo(Json.Parse("{'playtime_seconds':3725,'play_count':4,'last_played':'2026-12-01T21:30:05'}").Compact()));
            Assert.That((bool)details["settings"]["enable_system_hdr"], Is.True);
            Assert.That(details["launch"].Compact(), Is.EqualTo(Json.Parse(@"{
                'actions':[
                    {'name':'Play','type':'file','play_action':true,'path':'{InstallDir}\\game.exe','arguments':'-windowed','working_directory':'{InstallDir}'},
                    {'name':'SNES','type':'emulator','play_action':true,'emulator':'RetroArch','emulator_profile':'SNES','additional_arguments':'--fullscreen'},
                    {'name':'Fix','type':'script'},
                    {'name':'Wiki','type':'url','path':'https://wiki'}],
                'roms':[{'name':'Game (USA)','path':'D:\\Roms\\game.sfc'}],
                'scripts_set':['before_start'],
                'global_scripts_skipped':['after_exit']}").Compact()));
            Assert.That(details.ToString(), Does.Not.Contain("Remove-Item").And.Not.Contain("Start-Process"));
        }

        [Test]
        public void ReportsUnknownAndInvalidIdsSeparately()
        {
            var game = playnite.Game("Known");
            var missing = Guid.NewGuid();
            var result = tool.Run("{'ids':['" + missing + "','" + game.Id + "','not-a-guid']}");
            Assert.That(result["games"].Select(g => (string)g["name"]), Is.EqualTo(new[] { "Known" }));
            Assert.That(result["not_found"].Strings(), Is.EqualTo(new[] { missing.ToString(), "not-a-guid" }));
        }

        [TestCase("", "0123456789")]
        [TestCase(",'description_max_chars':4", "0123…")]
        [TestCase(",'description_max_chars':0", null)]
        public void DescriptionLength(string argument, string expected)
        {
            var game = playnite.Game("G", g => g.Description = "0123456789");
            Assert.That((string)tool.Run("{'ids':['" + game.Id + "']" + argument + "}")["games"][0]["description"], Is.EqualTo(expected));
        }

        [Test]
        public void DescriptionsAreCutAt3000CharactersByDefault()
        {
            var game = playnite.Game("G", g => g.Description = new string('x', 3001));
            Assert.That((string)tool.Run("{'ids':['" + game.Id + "']}")["games"][0]["description"], Is.EqualTo(new string('x', 3000) + "…"));
        }

        [Test]
        public void InstallDirectory_IsOmittedWhenNotInstalled()
        {
            var game = playnite.Game("G", g => g.InstallDirectory = @"D:\Old");
            Assert.That(tool.Run("{'ids':['" + game.Id + "']}")["games"][0]["install_directory"], Is.Null);
        }

        [TestCase(2020, null, null, "2020")]
        [TestCase(2020, 5, null, "2020-05")]
        [TestCase(2020, 5, 7, "2020-05-07")]
        public void PartialReleaseDates_KeepTheirPrecision(int year, int? month, int? day, string expected)
        {
            var date = month == null ? new ReleaseDate(year) : day == null ? new ReleaseDate(year, month.Value) : new ReleaseDate(year, month.Value, day.Value);
            var game = playnite.Game("G", g => g.ReleaseDate = date);
            Assert.That((string)tool.Run("{'ids':['" + game.Id + "']}")["games"][0]["release_date"], Is.EqualTo(expected));
        }

        [Test]
        public void IdsAreRequiredAndLimitedTo25()
        {
            Assert.That(Assert.Throws<McpToolException>(() => tool.Run()).Message, Is.EqualTo("'ids' is required."));
            string Ids(int n) => "{'ids':[" + string.Join(",", Enumerable.Repeat("'" + Guid.NewGuid() + "'", n)) + "]}";
            Assert.That(tool.Run(Ids(25))["not_found"].Count(), Is.EqualTo(25));
            Assert.That(Assert.Throws<McpToolException>(() => tool.Run(Ids(26))).Message, Is.EqualTo("At most 25 ids per call."));
        }
    }

    public class ListValuesToolTests
    {
        private FakePlaynite playnite;
        private ListValuesTool tool;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            tool = new ListValuesTool(playnite.Api);
        }

        [TearDown]
        public void TearDown() => playnite.Dispose();

        private static string Values(JObject result) =>
            string.Join(",", result["values"].Select(v => $"{v["name"]}={v["games"]}"));

        [Test]
        public void MostUsedFirstThenByName_IncludingUnusedValues()
        {
            FakePlaynite.Ids(playnite.Genres, "Unused", "puzzle", "Action", "RPG");
            playnite.Game("1", g => g.GenreIds = FakePlaynite.Ids(playnite.Genres, "RPG", "puzzle"));
            playnite.Game("2", g => g.GenreIds = FakePlaynite.Ids(playnite.Genres, "RPG", "Action"));
            var result = tool.Run("{'field':'genres'}");
            Assert.That(Values(result), Is.EqualTo("RPG=2,Action=1,puzzle=1,Unused=0"));
            Assert.That((string)result["field"], Is.EqualTo("genres"));
            Assert.That((int)result["total"], Is.EqualTo(4));
        }

        [Test]
        public void Companies_AreListedOnlyInTheRoleTheyAreUsedIn()
        {
            playnite.Game("1", g =>
            {
                g.DeveloperIds = FakePlaynite.Ids(playnite.Companies, "Dev");
                g.PublisherIds = FakePlaynite.Ids(playnite.Companies, "Pub");
            });
            Assert.That(Values(tool.Run("{'field':'developers'}")), Is.EqualTo("Dev=1"));
            Assert.That(Values(tool.Run("{'field':'publishers'}")), Is.EqualTo("Pub=1"));
        }

        [Test]
        public void SingleValueFields_AreCounted()
        {
            playnite.Game("1", g => g.SourceId = FakePlaynite.Id(playnite.Sources, "Steam"));
            playnite.Game("2", g => g.SourceId = FakePlaynite.Id(playnite.Sources, "Steam"));
            playnite.Game("3");
            Assert.That(Values(tool.Run("{'field':'sources'}")), Is.EqualTo("Steam=2"));
        }

        [Test]
        public void QueryAndLimit_NarrowTheListButTotalCountsAllMatches()
        {
            FakePlaynite.Ids(playnite.Tags, "Co-op", "Online Co-Op", "Solo", "co-op local");
            var result = tool.Run("{'field':'tags','query':'CO-OP','limit':2}");
            Assert.That(Values(result), Is.EqualTo("Co-op=0,co-op local=0"));
            Assert.That((int)result["total"], Is.EqualTo(3));
        }

        [Test]
        public void ValuesDifferingOnlyInCase_AreMerged()
        {
            playnite.Game("1", g => g.TagIds = FakePlaynite.Ids(playnite.Tags, "RPG"));
            playnite.Game("2", g => g.TagIds = FakePlaynite.Ids(playnite.Tags, "rpg"));
            Assert.That(Values(tool.Run("{'field':'tags'}")), Is.EqualTo("RPG=2"));
        }

        [Test]
        public void GameWithBothSpellings_IsCountedOnce()
        {
            playnite.Game("1", g => g.TagIds = FakePlaynite.Ids(playnite.Tags, "RPG", "rpg"));
            Assert.That(Values(tool.Run("{'field':'tags'}")), Is.EqualTo("RPG=1"));
        }

        [Test]
        public void FieldIsRequiredAndValidated()
        {
            Assert.That(Assert.Throws<McpToolException>(() => tool.Run()).Message, Is.EqualTo("'field' is required."));
            Assert.That(Assert.Throws<McpToolException>(() => tool.Run("{'field':'regions'}")).Message, Is.EqualTo(
                "'field' must be one of: sources, platforms, genres, tags, features, completion_statuses, developers, publishers, series, categories."));
        }
    }

    public class GetLibraryStatsToolTests
    {
        private FakePlaynite playnite;

        [SetUp]
        public void SetUp() => playnite = new FakePlaynite();

        [TearDown]
        public void TearDown() => playnite.Dispose();

        [Test]
        public void SummarisesTheWholeLibrary()
        {
            var p = playnite;
            p.Game("1", g =>
            {
                g.SourceId = FakePlaynite.Id(p.Sources, "GOG");
                g.PlatformIds = FakePlaynite.Ids(p.Platforms, "PC", "Linux");
                g.CompletionStatusId = FakePlaynite.Id(p.Statuses, "Beaten");
                g.IsInstalled = true;
                g.Playtime = 5400;
            });
            p.Game("2", g =>
            {
                g.SourceId = FakePlaynite.Id(p.Sources, "Steam");
                g.PlatformIds = FakePlaynite.Ids(p.Platforms, "PC");
                g.Hidden = true;
                g.Playtime = 3600;
            });
            p.Game("3", g =>
            {
                g.SourceId = FakePlaynite.Id(p.Sources, "Steam");
                g.PlatformIds = FakePlaynite.Ids(p.Platforms, "PC");
                g.Hidden = true;
            });
            p.Game("4", g => g.Favorite = true);
            p.Game("5", g => g.Favorite = true);
            p.Game("6", g => g.Favorite = true);

            Assert.That(new GetLibraryStatsTool(p.Api).Run().Compact(), Is.EqualTo(Json.Parse(@"{
                'total_games':6,'installed':1,'hidden':2,'favorites':3,'total_playtime_hours':2.5,
                'by_source':{'(none)':3,'Steam':2,'GOG':1},
                'by_platform':{'PC':3,'(none)':3,'Linux':1},
                'by_completion_status':{'(none)':5,'Beaten':1}}").Compact()));
        }

        [Test]
        public void EmptyLibrary_IsAllZero()
        {
            Assert.That(new GetLibraryStatsTool(playnite.Api).Run().Compact(), Is.EqualTo(
                "{\"total_games\":0,\"installed\":0,\"hidden\":0,\"favorites\":0,\"total_playtime_hours\":0.0,\"by_source\":{},\"by_platform\":{},\"by_completion_status\":{}}"));
        }

        [Test]
        public void PlatformWithoutAName_DoesNotBreakTheSummary()
        {
            var nameless = new Platform();
            playnite.Platforms.Add(nameless);
            playnite.Game("1", g => g.PlatformIds = new List<Guid> { nameless.Id });
            Assert.That(new GetLibraryStatsTool(playnite.Api).Run()["by_platform"].Compact(), Is.EqualTo("{\"(unnamed)\":1}"));
        }
    }
}
