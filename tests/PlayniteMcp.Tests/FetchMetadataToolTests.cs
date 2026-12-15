using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NUnit.Framework;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using PlayniteMcp.Mcp;
using PlayniteMcp.Tools;

namespace PlayniteMcp.Tests
{
    public class FetchMetadataToolTests
    {
        private static readonly byte[] png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52 };

        private FakePlaynite playnite;
        private FetchMetadataTool tool;
        private List<Plugin> plugins;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            plugins = new List<Plugin>();
            playnite.Api.Addons.Plugins.Returns(_ => plugins);
            tool = new FetchMetadataTool(playnite.Api);
        }

        [TearDown]
        public void TearDown() => playnite.Dispose();

        private MetadataPlugin AddPlugin(string name, OnDemandMetadataProvider provider, params MetadataField[] supported)
        {
            var plugin = Substitute.For<MetadataPlugin>(playnite.Api);
            plugin.Name.Returns(name);
            plugin.Id.Returns(Guid.NewGuid());
            plugin.SupportedFields.Returns(supported.Length > 0 ? supported.ToList() : Enum.GetValues(typeof(MetadataField)).Cast<MetadataField>().ToList());
            plugin.GetMetadataProvider(Arg.Any<MetadataRequestOptions>()).Returns(provider);
            plugins.Add(plugin);
            return plugin;
        }

        private static OnDemandMetadataProvider Provider(params MetadataField[] available)
        {
            var provider = Substitute.For<OnDemandMetadataProvider>();
            provider.AvailableFields.Returns(available.ToList());
            return provider;
        }

        private JObject Fetch(Game game, string source, string extra = "") =>
            tool.Run("{\"ids\":[\"" + game.Id + "\"],\"source\":\"" + source + "\"" + extra + "}");

        [Test]
        public void MapsEveryKindOfValueToUpdateGameMetadataArguments()
        {
            var pc = new Platform("PC (Windows)") { SpecificationId = "pc_windows" };
            playnite.Platforms.Add(pc);
            var studio = new Company("Studio");
            playnite.Companies.Add(studio);
            var game = playnite.Game("Old name");

            var provider = Provider(MetadataField.Name, MetadataField.Description, MetadataField.ReleaseDate, MetadataField.Genres,
                MetadataField.Developers, MetadataField.Platform, MetadataField.CriticScore, MetadataField.CommunityScore,
                MetadataField.Links, MetadataField.Tags, MetadataField.Series);
            provider.GetName(Arg.Any<GetMetadataFieldArgs>()).Returns("New name");
            provider.GetDescription(Arg.Any<GetMetadataFieldArgs>()).Returns("<p>First &amp; best.</p><p>Second</p>");
            provider.GetReleaseDate(Arg.Any<GetMetadataFieldArgs>()).Returns(new ReleaseDate(2001, 5));
            provider.GetGenres(Arg.Any<GetMetadataFieldArgs>()).Returns(new MetadataProperty[] { new MetadataNameProperty("Action"), new MetadataNameProperty("action"), null });
            provider.GetDevelopers(Arg.Any<GetMetadataFieldArgs>()).Returns(new MetadataProperty[] { new MetadataIdProperty(studio.Id), new MetadataIdProperty(Guid.NewGuid()) });
            provider.GetPlatforms(Arg.Any<GetMetadataFieldArgs>()).Returns(new MetadataProperty[] { new MetadataSpecProperty("pc_windows") });
            provider.GetCriticScore(Arg.Any<GetMetadataFieldArgs>()).Returns(88);
            provider.GetCommunityScore(Arg.Any<GetMetadataFieldArgs>()).Returns(71);
            provider.GetLinks(Arg.Any<GetMetadataFieldArgs>()).Returns(new[] { new Link("Official", "https://example.com"), new Link("", "https://wiki.example.com"), null });
            provider.GetTags(Arg.Any<GetMetadataFieldArgs>()).Returns(new MetadataProperty[] { new MetadataNameProperty("Indie") });
            provider.GetSeries(Arg.Any<GetMetadataFieldArgs>()).Returns((IEnumerable<MetadataProperty>)null);
            AddPlugin("IGDB-like", provider);

            var result = Fetch(game, "igdb-like");

            Assert.That((string)result["source"]["name"], Is.EqualTo("IGDB-like"));
            var row = result["games"][0];
            Assert.That((string)row["id"], Is.EqualTo(game.Id.ToString()));
            var metadata = row["metadata"];
            Assert.That((string)metadata["name"], Is.EqualTo("New name"));
            Assert.That((string)metadata["description"], Is.EqualTo("First & best.\nSecond"));
            Assert.That((bool)row["description_is_html"], Is.True);
            Assert.That(row["description_truncated"], Is.Null);
            Assert.That((string)metadata["release_date"], Is.EqualTo("2001-05"));
            Assert.That(metadata["genres"].Strings(), Is.EqualTo(new[] { "Action" }));
            Assert.That(metadata["developers"].Strings(), Is.EqualTo(new[] { "Studio" }));
            Assert.That(metadata["platforms"].Strings(), Is.EqualTo(new[] { "PC (Windows)" }));
            Assert.That((int)metadata["critic_score"], Is.EqualTo(88));
            Assert.That((int)metadata["community_score"], Is.EqualTo(71));
            Assert.That(metadata["links"].Compact(), Is.EqualTo("[{\"name\":\"Official\",\"url\":\"https://example.com\"},{\"name\":\"https://wiki.example.com\",\"url\":\"https://wiki.example.com\"}]"));
            Assert.That(metadata["tags"].Strings(), Is.EqualTo(new[] { "Indie" }));
            Assert.That(metadata["series"], Is.Null, "empty values are left out");
            Assert.That(row["no_data"], Is.Null, "only reported when fields were asked for");
            Assert.That((string)result["apply"], Does.Contain("update_game_metadata"));

            // The values are accepted by update_game_metadata as they are.
            var update = new JObject { ["updates"] = new JArray(new JObject(((JObject)metadata).Properties().Where(p => p.Name != "tags")) { ["id"] = game.Id.ToString() }) };
            Assert.That(new UpdateGameMetadataTool(playnite.Api).Run(update.Compact())["updated"].Count(), Is.EqualTo(1));
            Assert.That(game.Name, Is.EqualTo("New name"));
            Assert.That(game.PlatformIds, Is.EqualTo(new[] { pc.Id }));
        }

        [Test]
        public void LongDescriptions_ArePreviewedUnlessTheFullTextIsAskedFor()
        {
            var game = playnite.Game("G");
            var provider = Provider(MetadataField.Description);
            var text = string.Join(" ", Enumerable.Repeat("word", 400));
            provider.GetDescription(Arg.Any<GetMetadataFieldArgs>()).Returns(text);
            AddPlugin("P", provider);

            var preview = Fetch(game, "P")["games"][0];
            Assert.That(((string)preview["metadata"]["description"]).Length, Is.LessThanOrEqualTo(FetchMetadataTool.DefaultDescriptionChars + 1));
            Assert.That((bool)preview["description_truncated"], Is.True);
            Assert.That(preview["description_is_html"], Is.Null);

            var full = Fetch(game, "P", ",\"full_description\":true")["games"][0];
            Assert.That((string)full["metadata"]["description"], Is.EqualTo(text));
            Assert.That(full["description_truncated"], Is.Null);
        }

        [Test]
        public void ValuesEqualToTheGamesCurrentOnes_AreOmittedUnlessAskedFor()
        {
            var game = playnite.Game("Same", g =>
            {
                g.GenreIds = FakePlaynite.Ids(playnite.Genres, "Action", "RPG");
                g.ReleaseDate = new ReleaseDate(1998, 11, 19);
                g.CriticScore = 90;
                g.Description = "<b>Same</b> text";
                g.Links = new ObservableCollection<Link> { new Link("Site", "https://a.example") };
            });
            var provider = Provider(MetadataField.Name, MetadataField.Genres, MetadataField.ReleaseDate, MetadataField.CriticScore,
                MetadataField.Description, MetadataField.Links, MetadataField.CoverImage);
            provider.GetName(Arg.Any<GetMetadataFieldArgs>()).Returns("Same");
            provider.GetGenres(Arg.Any<GetMetadataFieldArgs>()).Returns(new MetadataProperty[] { new MetadataNameProperty("rpg"), new MetadataNameProperty("Action") });
            provider.GetReleaseDate(Arg.Any<GetMetadataFieldArgs>()).Returns(new ReleaseDate(1998, 11, 19));
            provider.GetCriticScore(Arg.Any<GetMetadataFieldArgs>()).Returns(91);
            provider.GetDescription(Arg.Any<GetMetadataFieldArgs>()).Returns("Same text");
            provider.GetLinks(Arg.Any<GetMetadataFieldArgs>()).Returns(new[] { new Link("Site", "https://a.example") });
            provider.GetCoverImage(Arg.Any<GetMetadataFieldArgs>()).Returns(new MetadataFile("https://img.example/c.jpg"));
            AddPlugin("P", provider);

            var row = Fetch(game, "P")["games"][0];
            Assert.That(((JObject)row["metadata"]).Properties().Select(p => p.Name), Is.EquivalentTo(new[] { "critic_score", "cover" }));
            Assert.That(row["unchanged"].Strings(), Is.EquivalentTo(new[] { "name", "genres", "release_date", "description", "links" }));

            var all = Fetch(game, "P", ",\"include_unchanged\":true")["games"][0];
            Assert.That(((JObject)all["metadata"]).Count, Is.EqualTo(7));
            Assert.That(all["unchanged"].Count(), Is.EqualTo(5));
        }

        [Test]
        public void AFailingField_IsReportedAndTheOthersStillCome()
        {
            var game = playnite.Game("G");
            var provider = Provider(MetadataField.Name, MetadataField.Genres, MetadataField.CoverImage);
            provider.GetName(Arg.Any<GetMetadataFieldArgs>()).Returns("N");
            provider.GetGenres(Arg.Any<GetMetadataFieldArgs>()).Returns(_ => throw new InvalidOperationException("IGDB said no"));
            provider.GetCoverImage(Arg.Any<GetMetadataFieldArgs>()).Returns(new MetadataFile("relative\\cover.jpg"));
            AddPlugin("P", provider);

            var row = Fetch(game, "P")["games"][0];
            Assert.That((string)row["metadata"]["name"], Is.EqualTo("N"));
            Assert.That((string)row["errors"]["genres"], Is.EqualTo("IGDB said no"));
            Assert.That((string)row["errors"]["cover"], Does.Contain("cannot use"));
            Assert.That(row["error"], Is.Null);
            provider.Received(1).Dispose();
        }

        [Test]
        public void AFailingProvider_IsReportedForThatGameAndStillDisposed()
        {
            var bad = playnite.Game("Bad");
            var good = playnite.Game("Good");
            var provider = Substitute.For<OnDemandMetadataProvider>();
            var calls = 0;
            provider.AvailableFields.Returns(_ => ++calls == 1 ? throw new System.Net.WebException("offline") : new List<MetadataField> { MetadataField.Name });
            provider.GetName(Arg.Any<GetMetadataFieldArgs>()).Returns("Fine");
            AddPlugin("P", provider);

            var result = tool.Run("{\"ids\":[\"" + bad.Id + "\",\"" + good.Id + "\",\"nope\"],\"source\":\"P\"}");

            Assert.That((string)result["games"][0]["error"], Is.EqualTo("offline"));
            Assert.That((string)result["games"][1]["metadata"]["name"], Is.EqualTo("Fine"));
            Assert.That(result["not_found"].Strings(), Is.EqualTo(new[] { "nope" }));
            provider.Received(2).Dispose();
        }

        [Test]
        public void AProviderThatReturnsNothing_IsReported()
        {
            var game = playnite.Game("G");
            AddPlugin("P", null);

            Assert.That((string)Fetch(game, "P")["games"][0]["error"], Does.Contain("no metadata"));
        }

        [Test]
        public void ASlowProvider_TimesOutIsCancelledAndIsDisposedWhenItReturns()
        {
            var game = playnite.Game("G");
            var release = new ManualResetEventSlim();
            var disposed = new ManualResetEventSlim();
            CancellationToken seen = default;
            var provider = Provider(MetadataField.Name, MetadataField.Genres);
            provider.GetName(Arg.Any<GetMetadataFieldArgs>()).Returns(call =>
            {
                seen = call.Arg<GetMetadataFieldArgs>().CancelToken;
                release.Wait(10000);
                return "Late";
            });
            provider.When(p => p.Dispose()).Do(_ => disposed.Set());
            AddPlugin("P", provider);
            tool.GameTimeoutOverride = TimeSpan.FromMilliseconds(300);

            var row = Fetch(game, "P")["games"][0];

            Assert.That((string)row["error"], Is.EqualTo("The source did not answer in time; fields it gave before that are included."));
            Assert.That(((JObject)row["metadata"]).Count, Is.EqualTo(0));
            Assert.That(seen.IsCancellationRequested, Is.True, "the provider's token is cancelled");
            Assert.That(disposed.IsSet, Is.False);
            release.Set();
            Assert.That(disposed.Wait(5000), Is.True, "disposed once the provider returns");
            provider.DidNotReceive().GetGenres(Arg.Any<GetMetadataFieldArgs>());
        }

        [Test]
        public void TheCallLimit_SkipsTheRemainingGames()
        {
            var first = playnite.Game("First");
            var second = playnite.Game("Second");
            var provider = Provider(MetadataField.Name);
            provider.GetName(Arg.Any<GetMetadataFieldArgs>()).Returns(_ => { Thread.Sleep(400); return "N"; });
            AddPlugin("P", provider);
            tool.CallLimit = TimeSpan.FromMilliseconds(1200);
            tool.GameTimeoutOverride = TimeSpan.FromSeconds(5);

            var result = tool.Run("{\"ids\":[\"" + first.Id + "\",\"" + second.Id + "\"],\"source\":\"P\"}");

            Assert.That((string)result["games"][0]["metadata"]["name"], Is.EqualTo("N"));
            Assert.That((string)result["games"][1]["error"], Does.StartWith("Not fetched: this call's time limit"));
        }

        [Test]
        public void ProvidersRunInBackgroundMode_OnACopy_OffTheUiThread()
        {
            var game = playnite.Game("G", g => g.GameId = "123");
            MetadataRequestOptions options = null;
            Thread thread = null;
            var provider = Provider(MetadataField.Name);
            provider.GetName(Arg.Any<GetMetadataFieldArgs>()).Returns(_ => { thread = Thread.CurrentThread; return "N"; });
            var plugin = AddPlugin("P", provider);
            plugin.GetMetadataProvider(Arg.Do<MetadataRequestOptions>(o => options = o));

            Fetch(game, plugin.Id.ToString());

            Assert.That(options.IsBackgroundDownload, Is.True);
            Assert.That(options.GameData.Id, Is.EqualTo(game.Id));
            Assert.That(options.GameData.GameId, Is.EqualTo("123"));
            Assert.That(options.GameData, Is.Not.SameAs(game), "providers get a copy, not the library's object");
            Assert.That(thread, Is.Not.Null.And.Not.SameAs(UiThread.Dispatcher.Thread).And.Not.SameAs(Thread.CurrentThread));
            provider.Received(1).Dispose();
        }

        [Test]
        public void OnlyTheRequestedFieldsAreFetched_AndMissingOnesAreNamed()
        {
            var game = playnite.Game("G");
            var provider = Provider(MetadataField.Name, MetadataField.Genres);
            provider.GetGenres(Arg.Any<GetMetadataFieldArgs>()).Returns(new MetadataProperty[] { new MetadataNameProperty("Action") });
            AddPlugin("P", provider, MetadataField.Name, MetadataField.Genres, MetadataField.CoverImage);

            var result = Fetch(game, "P", ",\"fields\":[\"genres\",\"cover\",\"regions\"]");

            Assert.That(result["not_supported"].Strings(), Is.EqualTo(new[] { "regions" }));
            Assert.That(result["games"][0]["metadata"]["genres"].Strings(), Is.EqualTo(new[] { "Action" }));
            Assert.That(result["games"][0]["no_data"].Strings(), Is.EqualTo(new[] { "cover" }));
            provider.DidNotReceive().GetName(Arg.Any<GetMetadataFieldArgs>());
            provider.DidNotReceive().GetCoverImage(Arg.Any<GetMetadataFieldArgs>());

            Assert.That(() => Fetch(game, "P", ",\"fields\":[\"playtime\"]"), Throws.TypeOf<McpToolException>().With.Message.Contains("Unknown field(s): playtime"));
        }

        [Test]
        public void Images_AreUrlsPathsOrSavedContent()
        {
            var game = playnite.Game("G");
            var provider = Provider(MetadataField.CoverImage, MetadataField.BackgroundImage, MetadataField.Icon);
            provider.GetCoverImage(Arg.Any<GetMetadataFieldArgs>()).Returns(new MetadataFile("https://images.igdb.com/t_original/abc.jpg"));
            provider.GetBackgroundImage(Arg.Any<GetMetadataFieldArgs>()).Returns(new MetadataFile("bg", png));
            provider.GetIcon(Arg.Any<GetMetadataFieldArgs>()).Returns(new MetadataFile("icon.exe", new byte[] { 0x4D, 0x5A, 0x90, 0 }));
            AddPlugin("P", provider);

            var row = Fetch(game, "P")["games"][0];

            Assert.That((string)row["metadata"]["cover"], Is.EqualTo("https://images.igdb.com/t_original/abc.jpg"));
            var saved = (string)row["metadata"]["background"];
            Assert.That(Path.GetDirectoryName(saved), Is.EqualTo(ImageFiles.TempFolder));
            Assert.That(Path.GetFileName(saved), Does.StartWith(FetchMetadataTool.FetchedPrefix).And.EndWith(".png"));
            Assert.That(File.ReadAllBytes(saved), Is.EqualTo(png));
            Assert.That((string)row["errors"]["icon"], Does.Contain("not PNG"));

            // set_game_image takes the saved file as its source.
            var set = new SetGameImageTool(playnite.Api).Run("{\"ids\":[\"" + game.Id + "\"],\"image\":\"background\",\"source\":" + new JValue(saved).Compact() + "}");
            Assert.That(set["updated"].Count(), Is.EqualTo(1));
            File.Delete(saved);
        }

        [Test]
        public void LocalImageFiles_AreReturnedAsTheyAre_ProgramsAndMissingFilesAreErrors()
        {
            using (var dir = new TempDir())
            {
                var png = System.IO.Path.Combine(dir.Path, "icon.png");
                System.IO.File.WriteAllBytes(png, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0 });
                // Epic and Battle.net give the game's exe as its icon.
                var exe = System.IO.Path.Combine(dir.Path, "game.exe");
                System.IO.File.WriteAllBytes(exe, new byte[] { 0x4D, 0x5A, 0x90, 0, 3, 0, 0, 0 });

                var game = playnite.Game("G");
                var provider = Provider(MetadataField.Icon);
                AddPlugin("P", provider);

                provider.GetIcon(Arg.Any<GetMetadataFieldArgs>()).Returns(new MetadataFile(png));
                Assert.That((string)Fetch(game, "P")["games"][0]["metadata"]["icon"], Is.EqualTo(png));

                provider.GetIcon(Arg.Any<GetMetadataFieldArgs>()).Returns(new MetadataFile(exe));
                Assert.That((string)Fetch(game, "P")["games"][0]["errors"]["icon"], Does.Contain("not an image file"));

                provider.GetIcon(Arg.Any<GetMetadataFieldArgs>()).Returns(new MetadataFile(System.IO.Path.Combine(dir.Path, "gone.png")));
                Assert.That((string)Fetch(game, "P")["games"][0]["errors"]["icon"], Does.Contain("cannot be read"));
            }
        }

        public enum Priority { First, Random, Select }

        public class PickerSettings { public Priority ImageSelectionPriority { get; set; } }

        public class PickerSettingsViewModel { public PickerSettings Settings { get; set; } = new PickerSettings(); }

        /// <summary>Shaped like IGDB's add-on: SettingsViewModel.Settings.ImageSelectionPriority.</summary>
        public class PickerPlugin : MetadataPlugin
        {
            private readonly Guid id;
            private readonly OnDemandMetadataProvider provider;

            public PickerPlugin(IPlayniteAPI api, Guid id, OnDemandMetadataProvider provider) : base(api)
            {
                this.id = id;
                this.provider = provider;
            }

            public PickerSettingsViewModel SettingsViewModel { get; } = new PickerSettingsViewModel();
            public override Guid Id => id;
            public override string Name => "IGDB";
            public override List<MetadataField> SupportedFields => new List<MetadataField> { MetadataField.Name, MetadataField.BackgroundImage };
            public override OnDemandMetadataProvider GetMetadataProvider(MetadataRequestOptions options) => provider;
        }

        [TestCase(Priority.Select, true)]
        [TestCase(Priority.First, false)]
        public void Backgrounds_AreSkippedWhenTheAddOnWouldOpenAPicker(Priority priority, bool skipped)
        {
            var game = playnite.Game("G");
            var provider = Provider(MetadataField.Name, MetadataField.BackgroundImage);
            provider.GetName(Arg.Any<GetMetadataFieldArgs>()).Returns("N");
            provider.GetBackgroundImage(Arg.Any<GetMetadataFieldArgs>()).Returns(new MetadataFile("https://img.example/bg.jpg"));
            var plugin = new PickerPlugin(playnite.Api, Guid.NewGuid(), provider);
            plugin.SettingsViewModel.Settings.ImageSelectionPriority = priority;
            plugins.Add(plugin);

            var result = Fetch(game, "IGDB");

            Assert.That(result["skipped_fields"]?["background"] != null, Is.EqualTo(skipped));
            Assert.That(result["games"][0]["metadata"]["background"] == null, Is.EqualTo(skipped));
            provider.Received(skipped ? 0 : 1).GetBackgroundImage(Arg.Any<GetMetadataFieldArgs>());
            Assert.That((string)result["games"][0]["metadata"]["name"], Is.EqualTo("N"));
        }

        [Test]
        public void IgdbBackgrounds_AreSkippedWhenItsSettingCannotBeRead()
        {
            var plugin = Substitute.For<MetadataPlugin>(playnite.Api);
            plugin.Id.Returns(FetchMetadataTool.IgdbId);
            Assert.That(FetchMetadataTool.BackgroundOpensDialog(plugin), Is.True);

            plugin.Id.Returns(Guid.NewGuid());
            Assert.That(FetchMetadataTool.BackgroundOpensDialog(plugin), Is.False);
        }

        [Test]
        public void AnUnknownSource_ListsTheKnownOnes()
        {
            var game = playnite.Game("G");
            AddPlugin("IGDB", Provider());

            Assert.That(() => Fetch(game, "MobyGames"), Throws.TypeOf<McpToolException>()
                .With.Message.EqualTo("Unknown source 'MobyGames'. Metadata sources: IGDB, or 'library' for each game's library add-on."));
            Assert.That(() => tool.Run("{\"source\":\"IGDB\"}"), Throws.TypeOf<McpToolException>().With.Message.Contains("'ids' is required"));
            Assert.That(() => tool.Run("{\"ids\":[" + string.Join(",", Enumerable.Repeat("\"x\"", 11)) + "],\"source\":\"IGDB\"}"),
                Throws.TypeOf<McpToolException>().With.Message.Contains("At most 10"));
        }

        [Test]
        public void WithoutMetadataAddOns_OnlyTheLibrarySourceIsOffered()
        {
            var game = playnite.Game("G");
            var steam = Substitute.For<LibraryPlugin>(playnite.Api);
            steam.Name.Returns("Steam");
            plugins.Add(steam);

            var list = tool.Run("{}");
            Assert.That(list["sources"].Select(s => (string)s["name"]), Is.EqualTo(new[] { "library" }));
            Assert.That(list["sources"][0]["libraries"].Strings(), Is.EqualTo(new[] { "Steam" }));
            Assert.That((string)list["note"], Does.Contain("No metadata add-ons"));

            Assert.That(() => Fetch(game, "IGDB"), Throws.TypeOf<McpToolException>().With.Message.Contains("No metadata add-ons (such as IGDB) are installed"));
        }

        [Test]
        public void WithoutASource_ListsSourcesAndTheirFieldsWithoutDownloading()
        {
            var provider = Provider(MetadataField.Name);
            var plugin = AddPlugin("IGDB", provider, MetadataField.Name, MetadataField.CoverImage, MetadataField.InstallSize);
            var steamId = Guid.NewGuid();
            var steam = Substitute.For<LibraryPlugin>(playnite.Api);
            steam.Name.Returns("Steam");
            steam.Id.Returns(steamId);
            plugins.Add(steam);
            var fromSteam = playnite.Game("Portal", g => g.PluginId = steamId);
            var manual = playnite.Game("Manual");

            var list = tool.Run("{\"ids\":[\"" + fromSteam.Id + "\",\"" + manual.Id + "\"]}");

            Assert.That(list["sources"][0].Compact(), Is.EqualTo("{\"name\":\"IGDB\",\"id\":\"" + plugin.Id + "\",\"fields\":[\"name\",\"cover\"]}"));
            Assert.That((string)list["games"][0]["library"], Is.EqualTo("Steam"));
            Assert.That(list["games"][1]["library"], Is.Null);
            Assert.That((string)list["next"], Does.Contain("Nothing was downloaded"));
            plugin.DidNotReceive().GetMetadataProvider(Arg.Any<MetadataRequestOptions>());
        }

        [Test]
        public void TheLibrarySource_UsesEachGamesOwnLibraryAddOn()
        {
            var steamId = Guid.NewGuid();
            var downloader = Substitute.For<LibraryMetadataProvider>();
            downloader.GetMetadata(Arg.Any<Game>()).Returns(new GameMetadata
            {
                Name = "Portal",
                Developers = new HashSet<MetadataProperty> { new MetadataNameProperty("Valve") },
                CoverImage = new MetadataFile("https://steamcdn.example/library_600x900.jpg"),
                Description = "<p>Think with portals.</p>"
            });
            var steam = Substitute.For<LibraryPlugin>(playnite.Api);
            steam.Name.Returns("Steam");
            steam.Id.Returns(steamId);
            steam.GetMetadataDownloader().Returns(downloader);
            plugins.Add(steam);
            var portal = playnite.Game("Portal", g => g.PluginId = steamId);
            var manual = playnite.Game("Manual");
            var other = playnite.Game("Other", g => g.PluginId = Guid.NewGuid());

            var result = tool.Run("{\"ids\":[\"" + portal.Id + "\",\"" + manual.Id + "\",\"" + other.Id + "\"],\"source\":\"library\",\"fields\":[\"developers\",\"cover\",\"name\",\"genres\"]}");

            var row = result["games"][0];
            Assert.That(row["metadata"]["developers"].Strings(), Is.EqualTo(new[] { "Valve" }));
            Assert.That((string)row["metadata"]["cover"], Is.EqualTo("https://steamcdn.example/library_600x900.jpg"));
            Assert.That(row["unchanged"].Strings(), Is.EqualTo(new[] { "name" }));
            Assert.That(row["no_data"].Strings(), Is.EqualTo(new[] { "genres" }));
            Assert.That((string)result["games"][1]["error"], Does.Contain("added manually"));
            Assert.That((string)result["games"][2]["error"], Does.Contain("not installed"));
            downloader.Received(1).Dispose();
            downloader.Received(1).GetMetadata(Arg.Is<Game>(g => g.Id == portal.Id && !ReferenceEquals(g, portal)));

            // Naming the library add-on works too, for its own games only.
            var byName = tool.Run("{\"ids\":[\"" + portal.Id + "\"],\"source\":\"steam\"}");
            Assert.That((bool)byName["source"]["library"], Is.True);
            Assert.That((string)byName["games"][0]["metadata"]["description"], Is.EqualTo("Think with portals."));
        }

        [Test]
        public void ItIsAReadToolAndChangesNothing()
        {
            Assert.That(tool, Is.Not.InstanceOf<IMcpWriteTool>());
            var game = playnite.Game("G");
            var provider = Provider(MetadataField.Name, MetadataField.Genres);
            provider.GetName(Arg.Any<GetMetadataFieldArgs>()).Returns("Changed");
            provider.GetGenres(Arg.Any<GetMetadataFieldArgs>()).Returns(new MetadataProperty[] { new MetadataNameProperty("Brand new genre") });
            AddPlugin("P", provider);

            Fetch(game, "P");

            Assert.That(game.Name, Is.EqualTo("G"));
            Assert.That(playnite.Genres.Count, Is.EqualTo(0));
            Assert.That(playnite.Games.Updates, Is.Empty);
        }
    }
}
