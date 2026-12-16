using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playnite.SDK.Models;
using PlayniteMcp.Mcp;
using PlayniteMcp.Tools;

namespace PlayniteMcp.Tests
{
    public class UpdateGameMetadataToolTests
    {
        private FakePlaynite playnite;
        private Game one;
        private Game two;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            one = playnite.Game("One");
            two = playnite.Game("Two");
        }

        [TearDown]
        public void TearDown() => playnite.Dispose();

        private string For(Game game, string rest) => "{'ids':['" + game.Id + "']," + rest + "}";
        private string Both(string rest) => "{'ids':['" + one.Id + "','" + two.Id + "']," + rest + "}";

        private static string Error(IMcpTool tool, string args) => Assert.Throws<McpToolException>(() => tool.Run(args)).Message;

        [Test]
        public void Schema_RequiresOnlyIdsAndListsEveryField()
        {
            var schema = new UpdateGameMetadataTool(playnite.Api).InputSchema;
            Assert.That(schema["required"].Strings(), Is.Empty);
            Assert.That(((JObject)schema["properties"]).Properties().Select(p => p.Name), Is.EquivalentTo(new[]
            {
                "ids", "filter", "selection", "updates", "name", "sort_name", "description", "release_date", "community_score", "critic_score", "links",
                "developers", "publishers", "genres", "categories", "features", "series", "platforms", "age_ratings", "regions",
                "playtime_seconds", "play_count", "last_played", "added", "enable_system_hdr", "include_library_plugin_action",
                "override_install_state", "installed"
            }));
        }

        [Test]
        public void PlayHistory_IsSetExactly_AndJournaledForUndo()
        {
            var game = playnite.Game("Crimson", g => { g.Playtime = 100; g.PlayCount = 2; g.LastActivity = new DateTime(2026, 3, 1, 20, 15, 0); });
            var tool = new UpdateGameMetadataTool(playnite.Api);
            var result = tool.Run($"{{'ids':['{game.Id}'],'playtime_seconds':217805,'play_count':31,'last_played':'2026-12-01T21:30','added':'2025-01-02'}}");
            Assert.That(result["updated"].Count(), Is.EqualTo(1));
            Assert.That(game.Playtime, Is.EqualTo(217805UL));
            Assert.That(game.PlayCount, Is.EqualTo(31UL));
            Assert.That(game.LastActivity, Is.EqualTo(new DateTime(2026, 12, 1, 21, 30, 0)));
            Assert.That(game.LastActivity.Value.Kind, Is.EqualTo(DateTimeKind.Local));
            Assert.That(game.Added, Is.EqualTo(new DateTime(2025, 1, 2)));

            // The same values again change nothing; clearing works with null.
            Assert.That(tool.Run($"{{'ids':['{game.Id}'],'playtime_seconds':217805}}")["unchanged"].Count(), Is.EqualTo(1));
            tool.Run($"{{'ids':['{game.Id}'],'last_played':null}}");
            Assert.That(game.LastActivity, Is.Null);
        }

        [Test]
        public void LastPlayed_WithFractionsOfASecond_RoundTrips()
        {
            var when = new DateTime(2026, 12, 1, 21, 14, 7, DateTimeKind.Local).AddTicks(6382114);
            var game = playnite.Game("G", g => g.LastActivity = when);
            var shown = UpdateGameMetadataTool.FormatDateTime(when);
            Assert.That(shown, Is.EqualTo("2026-12-01T21:14:07.6382114"));

            var tool = new UpdateGameMetadataTool(playnite.Api);
            Assert.That(tool.Run($"{{'ids':['{game.Id}'],'last_played':'{shown}'}}")["unchanged"].Count(), Is.EqualTo(1), "writing back what get_game shows changes nothing");
            tool.Run($"{{'ids':['{game.Id}'],'last_played':'2026-12-01T21:14:07'}}");
            Assert.That(UpdateGameMetadataTool.FormatDateTime(game.LastActivity), Is.EqualTo("2026-12-01T21:14:07"));
        }

        [TestCase("'playtime_seconds':-1","'playtime_seconds' must be a whole number of at least 0.")]
        [TestCase("'playtime_seconds':1.5", "'playtime_seconds' must be a whole number of at least 0.")]
        [TestCase("'play_count':'3'", "'play_count' must be a whole number of at least 0.")]
        [TestCase("'last_played':'yesterday'", "'last_played' must be a past date as YYYY-MM-DD or YYYY-MM-DDTHH:MM[:SS], or null.")]
        [TestCase("'added':'2999-01-01'", "'added' must be a past date as YYYY-MM-DD or YYYY-MM-DDTHH:MM[:SS], or null.")]
        [TestCase("'enable_system_hdr':'yes'", "'enable_system_hdr' must be true or false.")]
        public void PlayHistoryAndSettings_RefuseBadValues(string field, string message)
        {
            var game = playnite.Game("G");
            Assert.That(() => new UpdateGameMetadataTool(playnite.Api).Run($"{{'ids':['{game.Id}'],{field}}}"),
                Throws.TypeOf<PlayniteMcp.Mcp.McpToolException>().With.Message.EqualTo(message));
        }

        [Test]
        public void Settings_AreSet_AndValueOfMatchesTheArguments()
        {
            var game = playnite.Game("G", g => { g.IncludeLibraryPluginAction = true; g.IsInstalled = true; });
            var dir = new TempDir();
            try
            {
                var gate = new WriteGate(new ChangeBudget(0), System.IO.Path.Combine(dir.Path, "changes.jsonl"));
                new UpdateGameMetadataTool(playnite.Api, gate).Run(
                    $"{{'ids':['{game.Id}'],'enable_system_hdr':true,'include_library_plugin_action':false,'override_install_state':true,'installed':false}}");
                Assert.That((game.EnableSystemHdr, game.IncludeLibraryPluginAction, game.OverrideInstallState, game.IsInstalled), Is.EqualTo((true, false, true, false)));
                var entry = JObject.Parse(System.IO.File.ReadAllLines(System.IO.Path.Combine(dir.Path, "changes.jsonl")).Single());
                Assert.That(entry["before"].Compact(), Is.EqualTo(Json.Parse(
                    "{'enable_system_hdr':false,'include_library_plugin_action':true,'override_install_state':false,'installed':true}").Compact()));

                // Passing 'before' back undoes the change.
                var undo = (JObject)entry["before"];
                undo["ids"] = new JArray(game.Id.ToString());
                new UpdateGameMetadataTool(playnite.Api, gate).Execute(undo);
                Assert.That((game.EnableSystemHdr, game.IncludeLibraryPluginAction, game.OverrideInstallState, game.IsInstalled), Is.EqualTo((false, true, false, true)));
            }
            finally
            {
                dir.Dispose();
            }
        }

        [Test]
        public void NoFields_IsAnError()
        {
            Assert.That(Error(new UpdateGameMetadataTool(playnite.Api), "{'ids':['" + one.Id + "']}"),

                Does.StartWith("Give at least one field to change: name, sort_name,"));
        }

        [Test]
        public void SetsScalarFields()
        {
            var result = new UpdateGameMetadataTool(playnite.Api).Run(For(one,
                "'name':' Renamed ','sort_name':'Renamed, The','description':'<p>Hi</p>','release_date':'2020-02-29','community_score':81,'critic_score':null"));
            Assert.That(result["updated"].Count(), Is.EqualTo(1));
            Assert.That(one.Name, Is.EqualTo("Renamed"));
            Assert.That(one.SortingName, Is.EqualTo("Renamed, The"));
            Assert.That(one.Description, Is.EqualTo("<p>Hi</p>"));
            Assert.That(one.ReleaseDate, Is.EqualTo(new ReleaseDate(2020, 2, 29)));
            Assert.That(one.CommunityScore, Is.EqualTo(81));
            Assert.That(one.CriticScore, Is.Null);
        }

        [Test]
        public void SameValues_AreUnchanged()
        {
            one.CommunityScore = 50;
            var result = new UpdateGameMetadataTool(playnite.Api).Run(For(one, "'name':'One','community_score':50"));
            Assert.That(result["unchanged"].Count(), Is.EqualTo(1));
            Assert.That(playnite.Games.Updates, Is.Empty);
        }

        [TestCase("'name':'X'")]
        [TestCase("'description':null")]
        [TestCase("'links':[]")]
        public void SingleGameFields_AreRefusedForSeveralGames(string field)
        {
            Assert.That(Error(new UpdateGameMetadataTool(playnite.Api), Both(field)), Does.Contain("can only be set for one game per call"));
        }

        [Test]
        public void ListFields_ReplaceAndCreateMissingValuesOnce()
        {
            FakePlaynite.Id(playnite.Genres, "RPG");
            one.GenreIds = FakePlaynite.Ids(playnite.Genres, "Action");
            using (var dir = new TempDir())
            {
                var budget = new ChangeBudget(100);
                var gate = new WriteGate(budget, Path.Combine(dir.Path, "changes.jsonl"));
                new UpdateGameMetadataTool(playnite.Api, gate).Run(Both("'genres':['rpg','Roguelike'],'developers':['Studio'],'publishers':['Studio','Pub']"));

                foreach (var game in new[] { one, two })
                {
                    Assert.That(game.GenreIds.Select(id => playnite.Genres.Get(id).Name), Is.EqualTo(new[] { "RPG", "Roguelike" }));
                    Assert.That(game.DeveloperIds.Select(id => playnite.Companies.Get(id).Name), Is.EqualTo(new[] { "Studio" }));
                    Assert.That(game.PublisherIds.Select(id => playnite.Companies.Get(id).Name), Is.EqualTo(new[] { "Studio", "Pub" }));
                }

                Assert.That(playnite.Companies.Count, Is.EqualTo(2));
                // 2 games + Roguelike + Studio + Pub.
                Assert.That(budget.Remaining, Is.EqualTo(95));
                var created = File.ReadAllLines(Path.Combine(dir.Path, "changes.jsonl")).Select(Json.Parse).Where(e => e.Properties().Any(p => p.Name.StartsWith("created_"))).ToList();
                Assert.That(created.Select(e => e.Properties().First(p => p.Name.StartsWith("created_")).Name), Is.EquivalentTo(new[] { "created_genre", "created_company", "created_company" }));
            }
        }

        [Test]
        public void EmptyList_ClearsTheField()
        {
            one.GenreIds = FakePlaynite.Ids(playnite.Genres, "Action");
            new UpdateGameMetadataTool(playnite.Api).Run(For(one, "'genres':[]"));
            Assert.That(one.GenreIds, Is.Null);
        }

        [Test]
        public void CreatedValues_CountAgainstTheLimitBeforeAnythingChanges()
        {
            var gate = new WriteGate(new ChangeBudget(3), null);
            Assert.That(Error(new UpdateGameMetadataTool(playnite.Api, gate), Both("'genres':['A','B']")),
                Does.StartWith("This call could make up to 4 changes, but only 3 more"));
            Assert.That(playnite.Genres.Count, Is.EqualTo(0));
        }

        [TestCase("2020", 2020, null, null)]
        [TestCase("2020-02", 2020, 2, null)]
        [TestCase("2020-02-29", 2020, 2, 29)]
        public void ReleaseDate_AcceptsPartialDates(string text, int year, int? month, int? day)
        {
            var date = UpdateGameMetadataTool.ParseReleaseDate(text).Value;
            Assert.That(new object[] { date.Year, date.Month, date.Day }, Is.EqualTo(new object[] { year, month, day }));
        }

        [TestCase("2021-02-29")]
        [TestCase("2020-13")]
        [TestCase("2020-00")]
        [TestCase("0000")]
        [TestCase("20")]
        [TestCase("2020-1-1")]
        [TestCase("2020/01/01")]
        public void ReleaseDate_RejectsInvalidDates(string text)
        {
            Assert.That(Error(new UpdateGameMetadataTool(playnite.Api), For(one, "'release_date':'" + text + "'")),
                Is.EqualTo("'release_date' must be a date as YYYY, YYYY-MM or YYYY-MM-DD."));
        }

        [Test]
        public void Links_AreValidatedAndReplaced()
        {
            var tool = new UpdateGameMetadataTool(playnite.Api);
            Assert.That(Error(tool, For(one, "'links':[{'name':'x','url':'not a url'}]")), Does.StartWith("Each link needs a name"));
            Assert.That(Error(tool, For(one, "'links':{'name':'x'}")), Does.StartWith("'links' must be an array"));
            var refused = tool.Run(For(one, "'links':[{'name':'x','url':'file:///C:/Windows/System32/calc.exe'}]"));
            Assert.That((string)refused["failed"][0]["error"], Is.EqualTo("New links must be web or store links (http, https, steam, ...): 'file:///C:/Windows/System32/calc.exe'."));
            Assert.That(one.Links, Is.Null.Or.Empty);
            tool.Run(For(one, "'links':[{'name':'Store','url':'https://example.com/game'}]"));
            Assert.That(one.Links.Select(l => l.Name + "=" + l.Url), Is.EqualTo(new[] { "Store=https://example.com/game" }));
        }

        [TestCase("'name':''", "'name' cannot be empty.")]
        [TestCase("'name':null", "'name' must be a string.")]
        [TestCase("'community_score':101", "'community_score' must be a whole number between 0 and 100.")]
        [TestCase("'genres':[1]", "'genres' must be an array of strings.")]
        public void InvalidValues_AreRejected(string field, string message)
        {
            Assert.That(Error(new UpdateGameMetadataTool(playnite.Api), For(one, field)), Is.EqualTo(message));
        }

        [Test]
        public void CreatedValues_AreRemovedWhenNoGameCouldBeSaved()
        {
            playnite.Games.FailUpdate = _ => true;
            var result = new UpdateGameMetadataTool(playnite.Api).Run(Both("'genres':['Brand New'],'series':['Saga']"));
            Assert.That(result["failed"].Count(), Is.EqualTo(2));
            Assert.That(playnite.Genres.Count + playnite.Series.Count, Is.EqualTo(0));
        }

        [Test]
        public void UnusualExistingValues_SurviveAnUndo()
        {
            // Values the tool would not accept as new ones must still round-trip through the journal.
            one.Description = "\n<p>Kept as is</p>\n";
            one.Links = new System.Collections.ObjectModel.ObservableCollection<Link> { new Link("", "steam://store/1"), new Link("Web", "https://x.example") };
            one.FeatureIds = FakePlaynite.Ids(playnite.Features, Enumerable.Range(0, 25).Select(i => "F" + i).ToArray());
            var lower = FakePlaynite.Id(playnite.Genres, "rpg");
            var upper = FakePlaynite.Id(playnite.Genres, "RPG");
            one.GenreIds = new System.Collections.Generic.List<Guid> { upper };
            using (var dir = new TempDir())
            {
                var journal = Path.Combine(dir.Path, "changes.jsonl");
                var tool = new UpdateGameMetadataTool(playnite.Api, new WriteGate(new ChangeBudget(0), journal));
                tool.Run(For(one, "'description':'new','links':[],'features':[],'genres':['Action']"));

                var before = (JObject)Json.Parse(File.ReadAllLines(journal).Last(l => l.Contains("\"before\"")))["before"];
                before["ids"] = new JArray(one.Id.ToString());
                var undo = tool.Run(before.ToString());
                Assert.That(undo["updated"].Count(), Is.EqualTo(1), undo.ToString());

                Assert.That(one.Description, Is.EqualTo("\n<p>Kept as is</p>\n"));
                Assert.That(one.Links.Select(l => l.Name + "=" + l.Url), Is.EqualTo(new[] { "=steam://store/1", "Web=https://x.example" }));
                Assert.That(one.FeatureIds.Count, Is.EqualTo(25));
                Assert.That(one.GenreIds, Is.EqualTo(new[] { upper }));
                Assert.That(lower, Is.Not.EqualTo(upper));
            }
        }

        [Test]
        public void JournalledBeforeValues_UndoTheChange()
        {
            one.SortingName = "Sort";
            one.ReleaseDate = new ReleaseDate(1999);
            one.DeveloperIds = FakePlaynite.Ids(playnite.Companies, "Old Studio");
            using (var dir = new TempDir())
            {
                var journal = Path.Combine(dir.Path, "changes.jsonl");
                var tool = new UpdateGameMetadataTool(playnite.Api, new WriteGate(new ChangeBudget(100), journal));
                tool.Run(For(one, "'sort_name':null,'release_date':'2001-05','developers':['New Studio'],'critic_score':90"));
                Assert.That(one.SortingName, Is.Null);

                var before = (JObject)Json.Parse(File.ReadAllLines(journal).Last(l => l.Contains("\"before\"")))["before"];
                before["ids"] = new JArray(one.Id.ToString());
                tool.Run(before.ToString());

                Assert.That(one.SortingName, Is.EqualTo("Sort"));
                Assert.That(LibraryIndex.FormatReleaseDate(one.ReleaseDate), Is.EqualTo("1999"));
                Assert.That(one.DeveloperIds.Select(id => playnite.Companies.Get(id).Name), Is.EqualTo(new[] { "Old Studio" }));
                Assert.That(one.CriticScore, Is.Null);
            }
        }
    }

    public class SetGameImageToolTests
    {
        private static readonly byte[] Png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4 };
        private static readonly byte[] Jpeg = { 0xFF, 0xD8, 0xFF, 0xE0, 9, 9, 9 };

        private FakePlaynite playnite;
        private Game game;
        private TempDir dir;
        private WriteGate gate;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            game = playnite.Game("G");
            dir = new TempDir();
            gate = new WriteGate(new ChangeBudget(100), Path.Combine(dir.Path, "data", "changes.jsonl"));
        }

        [TearDown]
        public void TearDown()
        {
            playnite.Dispose();
            dir.Dispose();
        }

        private string File(string name, byte[] content)
        {
            var path = Path.Combine(dir.Path, name);
            System.IO.File.WriteAllBytes(path, content);
            return path;
        }

        private string Args(string image, string source) =>
            new JObject { ["ids"] = new JArray(game.Id.ToString()), ["image"] = image, ["source"] = source }.ToString();

        private SetGameImageTool Tool(ImageDownloader downloader = null) => new SetGameImageTool(playnite.Api, gate, downloader);

        private JObject LastJournal() => Json.Parse(System.IO.File.ReadAllLines(Path.Combine(dir.Path, "data", "changes.jsonl")).Last());

        [Test]
        public void LocalFile_ReplacesTheCover_BacksUpAndDeletesTheOldOne()
        {
            var old = game.CoverImage = playnite.StoreFile(game.Id, Jpeg, ".jpg");
            var result = Tool().Run(Args("cover", File("new.png", Png)));

            Assert.That(result["updated"].Count(), Is.EqualTo(1));
            Assert.That(game.CoverImage, Is.Not.EqualTo(old).And.EndWith(".png"));
            Assert.That(System.IO.File.ReadAllBytes(Path.Combine(playnite.FilesDir, game.CoverImage)), Is.EqualTo(Png));
            Assert.That(playnite.RemovedFiles, Is.EqualTo(new[] { old }));

            var entry = LastJournal();
            Assert.That((string)entry["image"], Is.EqualTo("cover"));
            Assert.That((string)entry["before"], Is.EqualTo(old));
            Assert.That(System.IO.File.ReadAllBytes((string)entry["backup"]), Is.EqualTo(Jpeg));

            // The backup is a valid source, which undoes the change.
            Tool().Run(Args("cover", (string)entry["backup"]));
            Assert.That(System.IO.File.ReadAllBytes(Path.Combine(playnite.FilesDir, game.CoverImage)), Is.EqualTo(Jpeg));
        }

        [Test]
        public void NullSource_RemovesTheImageAfterBackingItUp()
        {
            game.Icon = playnite.StoreFile(game.Id, Png);
            Tool().Run(Args("icon", null));
            Assert.That(game.Icon, Is.Null);
            Assert.That(System.IO.File.Exists((string)LastJournal()["backup"]), Is.True);

            Assert.That(Tool().Run(Args("icon", null))["unchanged"].Count(), Is.EqualTo(1));
        }

        [Test]
        public void FailedClear_KeepsTheImageFile()
        {
            var old = game.CoverImage = playnite.StoreFile(game.Id, Jpeg, ".jpg");
            playnite.Games.FailUpdate = _ => true;
            var result = Tool().Run(Args("cover", null));
            Assert.That(result["failed"].Count(), Is.EqualTo(1));
            Assert.That(game.CoverImage, Is.EqualTo(old));
            Assert.That(playnite.RemovedFiles, Is.Empty);
            Assert.That(System.IO.File.Exists(Path.Combine(playnite.FilesDir, old)), Is.True);
        }

        [Test]
        public void SourceInsidePlayniteFiles_IsCopiedSoImagesNeverShareAFile()
        {
            var background = game.BackgroundImage = playnite.StoreFile(game.Id, Png);
            Tool().Run(Args("cover", Path.Combine(playnite.FilesDir, background)));
            Assert.That(game.CoverImage, Is.Not.EqualTo(background));
            Assert.That(System.IO.File.ReadAllBytes(Path.Combine(playnite.FilesDir, game.CoverImage)), Is.EqualTo(Png));
        }

        [Test]
        public void OldImageOutsidePlayniteFiles_IsNotDeleted()
        {
            var external = game.Icon = File("external.png", Png);
            Tool().Run(Args("icon", File("new.png", Png)));
            Assert.That(playnite.RemovedFiles, Is.Empty);
            Assert.That(System.IO.File.Exists(external), Is.True);
        }

        [Test]
        public void FailedSave_RemovesTheAddedFileAndKeepsTheOldImage()
        {
            var old = game.BackgroundImage = playnite.StoreFile(game.Id, Jpeg, ".jpg");
            playnite.Games.FailUpdate = _ => true;
            var result = Tool().Run(Args("background", File("new.png", Png)));
            Assert.That(result["failed"].Count(), Is.EqualTo(1));
            Assert.That(game.BackgroundImage, Is.EqualTo(old));
            Assert.That(playnite.RemovedFiles.Single(), Is.Not.EqualTo(old));
            Assert.That(System.IO.File.Exists(Path.Combine(playnite.FilesDir, old)), Is.True);
        }

        [Test]
        public void InvalidSources_AreRefusedBeforeAnythingChanges()
        {
            Assert.That(Assert.Throws<McpToolException>(() => Tool().Run(Args("cover", File("fake.png", new byte[] { 1, 2, 3 })))).Message,
                Is.EqualTo("The file is not a PNG, JPEG, GIF, BMP, WebP or ICO image."));
            foreach (var source in new[] { @"\\server\share\a.png", "//server/share/a.png", @"\\?\C:\a.png", "relative.png", "C:a.png", @"C:\a<b.png", @"C:\a\b:c.png", @"C:\nope\missing.png", "ftp://x/a.png" })
            {
                Assert.Throws<McpToolException>(() => Tool().Run(Args("cover", source)), source);
            }

            Assert.That(Assert.Throws<McpToolException>(() => Tool().Run(Args("poster", File("a.png", Png)))).Message,
                Is.EqualTo("'image' must be one of: cover, background, icon."));
            Assert.That(playnite.Games.Updates, Is.Empty);
        }

        [Test]
        public void OneGamePerCall()
        {
            var args = Json.Parse(Args("cover", File("a.png", Png)));
            args["ids"] = new JArray(game.Id.ToString(), playnite.Game("H").Id.ToString());
            Assert.That(Assert.Throws<McpToolException>(() => Tool().Run(args.ToString())).Message, Is.EqualTo("This tool changes one game per call."));
        }

        [TestCase("127.0.0.1", true)]
        [TestCase("127.8.8.8", true)]
        [TestCase("::1", true)]
        [TestCase("::ffff:127.0.0.1", true)]
        [TestCase("169.254.169.254", true)]
        [TestCase("fe80::1", true)]
        [TestCase("0.0.0.0", true)]
        [TestCase("224.0.0.1", true)]
        [TestCase("fd7a:115c:a1e0::1", true)]
        [TestCase("fc00::1", true)]
        [TestCase("2001:4860:4860::8888", false)]
        [TestCase("8.8.8.8", false)]
        [TestCase("192.168.1.10", false)]
        [TestCase("100.64.0.1", false)]
        public void LocalAddresses_AreRecognised(string address, bool local)
        {
            Assert.That(ImageDownloader.IsLocal(IPAddress.Parse(address)), Is.EqualTo(local));
        }

        [Test]
        public void AddressesOfThisPc_AreRecognised()
        {
            var own = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(u => u.Address).First();
            Assert.That(ImageDownloader.IsThisPc(own), Is.True);
            Assert.That(ImageDownloader.IsThisPc(IPAddress.Parse("203.0.113.7")), Is.False);
        }

        private static ImageDownloader AllowAll() => new ImageDownloader { Refuse = (host, address) => false };

        private sealed class ImageServer : IDisposable
        {
            private readonly HttpListener listener = new HttpListener();
            public string Url { get; }

            public ImageServer(Action<HttpListenerContext> handle)
            {
                var port = Http.FreePort();
                Url = $"http://127.0.0.1:{port}/";
                listener.Prefixes.Add(Url);
                listener.Start();
                Task.Run(() =>
                {
                    while (listener.IsListening)
                    {
                        HttpListenerContext context;
                        try
                        {
                            context = listener.GetContext();
                        }
                        catch (Exception)
                        {
                            return;
                        }

                        handle(context);
                        context.Response.Close();
                    }
                });
            }

            public void Dispose() => listener.Close();
        }

        private static void Serve(HttpListenerContext context)
        {
            switch (context.Request.Url.AbsolutePath)
            {
                case "/cover":
                    context.Response.OutputStream.Write(Png, 0, Png.Length);
                    break;
                case "/moved":
                    context.Response.StatusCode = 302;
                    context.Response.RedirectLocation = "/cover";
                    break;
                case "/to-localhost":
                    context.Response.StatusCode = 302;
                    context.Response.RedirectLocation = context.Request.Url.AbsoluteUri.Replace("127.0.0.1", "localhost").Replace("to-localhost", "cover");
                    break;
                case "/big":
                    context.Response.ContentLength64 = 100;
                    context.Response.OutputStream.Write(new byte[100], 0, 100);
                    break;
                case "/big-chunked":
                    context.Response.SendChunked = true;
                    context.Response.OutputStream.Write(Png, 0, Png.Length);
                    context.Response.OutputStream.Write(new byte[100], 0, 100);
                    break;
                case "/page":
                    var html = System.Text.Encoding.UTF8.GetBytes("<html>not an image</html>");
                    context.Response.OutputStream.Write(html, 0, html.Length);
                    break;
                default:
                    context.Response.StatusCode = 404;
                    break;
            }
        }

        [Test]
        public void Url_IsDownloadedFollowingRedirects_AndTheTemporaryFileIsDeleted()
        {
            using (var server = new ImageServer(Serve))
            {
                var before = TempFiles();
                Tool(AllowAll()).Run(Args("cover", server.Url + "moved"));
                Assert.That(System.IO.File.ReadAllBytes(Path.Combine(playnite.FilesDir, game.CoverImage)), Is.EqualTo(Png));
                Assert.That(TempFiles(), Is.EqualTo(before));
            }
        }

        private static int TempFiles() => Directory.Exists(ImageFiles.TempFolder) ? Directory.GetFiles(ImageFiles.TempFolder).Length : 0;

        [TestCase("page", "The URL did not return a PNG, JPEG, GIF, BMP, WebP or ICO image.")]
        [TestCase("missing", "Could not download the image: the server answered 404.")]
        [TestCase("big", "The image is larger than 0 MB.")]
        [TestCase("big-chunked", "The image is larger than 0 MB.")]
        public void Url_ThatIsNotAnImage_IsRefused(string path, string message)
        {
            using (var server = new ImageServer(Serve))
            {
                var before = TempFiles();
                var downloader = AllowAll();
                downloader.MaxBytes = 50;
                var error = Assert.Throws<McpToolException>(() => Tool(downloader).Run(Args("cover", server.Url + path)));
                Assert.That(error.Message, Is.EqualTo(message));
                Assert.That(game.CoverImage, Is.Null);
                Assert.That(TempFiles(), Is.EqualTo(before));
            }
        }

        [Test]
        public void RedirectToARefusedHost_IsRefused()
        {
            using (var server = new ImageServer(Serve))
            {
                var downloader = new ImageDownloader { Refuse = (host, address) => host == "localhost" };
                Assert.That(Assert.Throws<McpToolException>(() => Tool(downloader).Run(Args("cover", server.Url + "to-localhost"))).Message,
                    Does.StartWith("Images cannot be downloaded from this PC's own addresses"));
            }
        }

        [Test]
        public void NothingIsDownloaded_WhenNoChangeCouldBeMade()
        {
            var requests = 0;
            using (var server = new ImageServer(c => { Interlocked.Increment(ref requests); Serve(c); }))
            {
                var spent = new ChangeBudget(1);
                spent.Record(1);
                Assert.That(Assert.Throws<McpToolException>(() => new SetGameImageTool(playnite.Api, new WriteGate(spent, null), AllowAll())
                    .Run(Args("cover", server.Url + "cover"))).Message, Does.StartWith("No more changes are allowed in the next hour"));

                var closed = new WriteGate(new ChangeBudget(10), null);
                closed.Close();
                Assert.That(Assert.Throws<McpToolException>(() => new SetGameImageTool(playnite.Api, closed, AllowAll())
                    .Run(Args("cover", server.Url + "cover"))).Message, Is.EqualTo(WriteTool.GateClosedMessage));
                Assert.That(requests, Is.EqualTo(0));
            }
        }

        [Test]
        public void Url_OnThisPc_IsRefusedByDefault()
        {
            var requests = 0;
            using (var server = new ImageServer(c => { Interlocked.Increment(ref requests); Serve(c); }))
            {
                Assert.That(Assert.Throws<McpToolException>(() => Tool().Run(Args("cover", server.Url + "cover"))).Message,
                    Does.StartWith("Images cannot be downloaded from this PC's own addresses"));
                Assert.That(Assert.Throws<McpToolException>(() => Tool().Run(Args("cover", server.Url.Replace("127.0.0.1", "localhost") + "cover"))).Message,
                    Does.StartWith("Images cannot be downloaded from this PC's own addresses"));
                Assert.That(requests, Is.EqualTo(0));
            }
        }
    }

    public class RemoveGamesToolTests
    {
        private FakePlaynite playnite;
        private TempDir dir;
        private ChangeBudget budget;
        private WriteGate gate;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            dir = new TempDir();
            budget = new ChangeBudget(100);
            gate = new WriteGate(budget, Path.Combine(dir.Path, "changes.jsonl"));
        }

        [TearDown]
        public void TearDown()
        {
            playnite.Dispose();
            dir.Dispose();
        }

        private static string Args(bool exclude, params Game[] games) =>
            new JObject { ["ids"] = new JArray(games.Select(g => g.Id.ToString())), ["exclude_from_import"] = exclude }.ToString();

        [Test]
        public void RemovesGames_AfterBackingUpTheirDataAndImages()
        {
            var game = playnite.Game("Old Demo", g => { g.GenreIds = FakePlaynite.Ids(playnite.Genres, "RPG"); g.Notes = "mine"; });
            game.CoverImage = playnite.StoreFile(game.Id, new byte[] { 0xFF, 0xD8, 0xFF });
            var keep = playnite.Game("Keep");

            var result = new RemoveGamesTool(playnite.Api, gate).Run(Args(false, game));

            Assert.That(playnite.Games.Select(g => g.Name), Is.EqualTo(new[] { "Keep" }));
            var backup = result["removed"][0]["backup"];
            var record = Json.Parse(File.ReadAllText((string)backup["record"]));
            Assert.That((string)record["Name"], Is.EqualTo("Old Demo"));
            Assert.That((string)record["Notes"], Is.EqualTo("mine"));
            Assert.That(record["GenreIds"].Count(), Is.EqualTo(1));
            Assert.That(record["Genres"], Is.Null, "computed fields are not stored");
            Assert.That(File.ReadAllBytes((string)backup["cover"]), Is.EqualTo(new byte[] { 0xFF, 0xD8, 0xFF }));

            var entry = Json.Parse(File.ReadAllLines(Path.Combine(dir.Path, "changes.jsonl")).Single());
            Assert.That((bool)entry["removed"], Is.True);
            Assert.That((string)entry["backup"]["record"], Is.EqualTo((string)backup["record"]));
            Assert.That(budget.Remaining, Is.EqualTo(99));
        }

        [Test]
        public void InstalledOrRunningGames_StopTheWholeCall()
        {
            var a = playnite.Game("A");
            var b = playnite.Game("B", g => g.IsInstalled = true);
            var c = playnite.Game("C", g => g.IsRunning = true);
            var error = Assert.Throws<McpToolException>(() => new RemoveGamesTool(playnite.Api, gate).Run(Args(false, a, b, c)));
            Assert.That(error.Message, Is.EqualTo("Installed or running games cannot be removed: 'B', 'C'. Nothing was removed."));
            Assert.That(playnite.Games.Count, Is.EqualTo(3));
            Assert.That(Directory.Exists(Path.Combine(dir.Path, "backups")), Is.False);
        }

        [Test]
        public void ExcludeFromImport_AddsLibraryGamesOnce()
        {
            var steam = Guid.NewGuid();
            var a = playnite.Game("A", g => { g.PluginId = steam; g.GameId = "100"; });
            var custom = playnite.Game("Custom");
            playnite.ImportExclusions.Add(new Playnite.ImportExclusionItem("200", "B", steam, "Steam"));
            var b = playnite.Game("B", g => { g.PluginId = steam; g.GameId = "200"; });

            var result = new RemoveGamesTool(playnite.Api, gate).Run(Args(true, a, custom, b));

            Assert.That(result["removed"].Select(r => (bool?)r["excluded_from_import"]), Is.EqualTo(new bool?[] { true, null, false }));
            Assert.That(playnite.ImportExclusions.Select(e => e.GameId), Is.EquivalentTo(new[] { "100", "200" }));
            Assert.That(budget.Remaining, Is.EqualTo(100 - 3 - 1));

            // The journaled exclusion id undoes the exclusion with remove_import_exclusions.
            var exclusionId = (string)result["removed"][0]["exclusion_id"];
            Assert.That(exclusionId, Is.EqualTo(playnite.ImportExclusions.Single(e => e.GameId == "100").Id.ToString()));
            Assert.That(result["removed"][2]["exclusion_id"], Is.Null);
            new RemoveImportExclusionsTool(playnite.Api).Run("{'ids':['" + exclusionId + "']}");
            Assert.That(playnite.ImportExclusions.Select(e => e.GameId), Is.EqualTo(new[] { "200" }));
        }

        [Test]
        public void Limits_AreCheckedBeforeAnythingIsRemoved()
        {
            var games = Enumerable.Range(0, 11).Select(i => playnite.Game("G" + i)).ToArray();
            Assert.That(Assert.Throws<McpToolException>(() => new RemoveGamesTool(playnite.Api, gate).Run(Args(false, games))).Message,
                Is.EqualTo("At most 10 games per call."));

            var small = new WriteGate(new ChangeBudget(2), null);
            Assert.That(Assert.Throws<McpToolException>(() => new RemoveGamesTool(playnite.Api, small).Run(Args(false, games.Take(3).ToArray()))).Message,
                Does.StartWith("This call could make up to 3 changes, but only 2 more"));

            var closed = new WriteGate(new ChangeBudget(10), null);
            closed.Close();
            Assert.That(Assert.Throws<McpToolException>(() => new RemoveGamesTool(playnite.Api, closed).Run(Args(false, games[0]))).Message,
                Is.EqualTo(WriteTool.GateClosedMessage));

            Assert.That(Assert.Throws<McpToolException>(() => new RemoveGamesTool(playnite.Api, gate).Run("{'ids':['" + games[0].Id + "']}")).Message,
                Is.EqualTo("'exclude_from_import' is required."));
            Assert.That(playnite.Games.Count, Is.EqualTo(11));
        }

        [Test]
        public void RemoveFailingForOneGame_RemovesTheOthersAndJournalsOnlyThem()
        {
            var a = playnite.Game("A");
            var b = playnite.Game("B");
            playnite.Games.FailRemove = g => g == a;
            var result = new RemoveGamesTool(playnite.Api, gate).Run(Args(false, a, b));
            Assert.That((string)result["failed"][0]["name"], Is.EqualTo("A"));
            Assert.That((string)result["failed"][0]["error"], Is.EqualTo("Database locked"));
            Assert.That(result["removed"].Select(r => (string)r["name"]), Is.EqualTo(new[] { "B" }));
            Assert.That(playnite.Games.Select(g => g.Name), Is.EqualTo(new[] { "A" }));
            Assert.That(File.ReadAllLines(Path.Combine(dir.Path, "changes.jsonl")).Length, Is.EqualTo(1));
            Assert.That(budget.Remaining, Is.EqualTo(99));
        }

        [Test]
        public void ChangesOfARemoval_AreRestoredAfterARestart()
        {
            var steam = Guid.NewGuid();
            var a = playnite.Game("A", g => { g.PluginId = steam; g.GameId = "1"; });
            var b = playnite.Game("B");
            new RemoveGamesTool(playnite.Api, gate).Run(Args(true, a, b));
            Assert.That(budget.Remaining, Is.EqualTo(97));

            var restarted = new ChangeBudget(100);
            restarted.RestoreFrom(Path.Combine(dir.Path, "changes.jsonl"));
            Assert.That(restarted.Remaining, Is.EqualTo(97));
        }

        [Test]
        public void UnknownIds_AreReported()
        {
            var result = new RemoveGamesTool(playnite.Api, gate).Run("{'ids':['nope'],'exclude_from_import':false}");
            Assert.That(result["not_found"].Strings(), Is.EqualTo(new[] { "nope" }));
            Assert.That(result["removed"], Is.Empty);
        }
    }
}
