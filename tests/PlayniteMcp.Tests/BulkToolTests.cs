using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playnite.SDK.Models;
using PlayniteMcp.Mcp;
using PlayniteMcp.Tools;

namespace PlayniteMcp.Tests
{
    public class SearchFieldsTests
    {
        private FakePlaynite playnite;
        private SearchGamesTool tool;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            tool = new SearchGamesTool(playnite.Api);
            playnite.Game("Alpha", g =>
            {
                g.Playtime = 7200;
                g.GenreIds = FakePlaynite.Ids(playnite.Genres, "RPG");
                g.TagIds = FakePlaynite.Ids(playnite.Tags, "Backlog");
                g.SourceId = FakePlaynite.Id(playnite.Sources, "Steam");
            });
        }

        [TearDown]
        public void TearDown() => playnite.Dispose();

        [Test]
        public void Fields_KeepOnlyIdAndTheNamedFields()
        {
            var row = (JObject)tool.Run("{'fields':['name']}")["games"][0];
            Assert.That(row.Properties().Select(p => p.Name), Is.EqualTo(new[] { "id", "name" }));
        }

        [Test]
        public void Fields_CanNameExtraFields()
        {
            var row = (JObject)tool.Run("{'fields':['tags','playtime_h']}")["games"][0];
            Assert.That(row.Properties().Select(p => p.Name), Is.EquivalentTo(new[] { "id", "playtime_h", "tags" }));
            Assert.That(row["tags"].Strings(), Is.EqualTo(new[] { "Backlog" }));
        }

        [Test]
        public void Fields_IdAlone_ReturnsOnlyIds()
        {
            var row = (JObject)tool.Run("{'fields':['id']}")["games"][0];
            Assert.That(row.Properties().Select(p => p.Name), Is.EqualTo(new[] { "id" }));
        }

        [Test]
        public void Fields_DropIncludedFieldsTheyDontName()
        {
            var row = (JObject)tool.Run("{'fields':['name'],'include':['tags']}")["games"][0];
            Assert.That(row.Properties().Select(p => p.Name), Is.EqualTo(new[] { "id", "name" }));
        }

        [Test]
        public void Fields_CanSelectHidden()
        {
            playnite.Game("Secret", g => g.Hidden = true);
            var row = (JObject)tool.Run("{'hidden':true,'fields':['hidden']}")["games"][0];
            Assert.That((bool)row["hidden"], Is.True);
        }

        [Test]
        public void Fields_RejectsUnknownNames()
        {
            Assert.That(Assert.Throws<McpToolException>(() => tool.Run("{'fields':['name','secret']}")).Message, Does.StartWith("Unknown field(s): secret."));
        }

        [Test]
        public void Fields_MakeRowsMuchSmaller()
        {
            int Size(string args) => tool.Run(args)["games"].ToString(Newtonsoft.Json.Formatting.None).Length;
            Assert.That(Size("{'fields':['name']}"), Is.LessThan(Size("{}")));
        }
    }

    public class FilterTargetTests
    {
        private FakePlaynite playnite;
        private Guid steam;
        private Game a;
        private Game b;
        private Game hidden;
        private Game other;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            steam = FakePlaynite.Id(playnite.Sources, "Steam");
            var gog = FakePlaynite.Id(playnite.Sources, "GOG");
            a = playnite.Game("A", g => g.SourceId = steam);
            b = playnite.Game("B", g => g.SourceId = steam);
            hidden = playnite.Game("Hidden", g => { g.SourceId = steam; g.Hidden = true; });
            playnite.Game("Hidden GOG", g => { g.SourceId = gog; g.Hidden = true; });
            other = playnite.Game("Other", g => g.SourceId = gog);
        }

        [TearDown]
        public void TearDown() => playnite.Dispose();

        private static string Message(IMcpTool tool, string args) => Assert.Throws<McpToolException>(() => tool.Run(args)).Message;

        /// <summary>What an agent does first: search with the filter and keep the selection.</summary>
        private string Selection(string filter) => (string)new SearchGamesTool(playnite.Api).Run(filter)["selection"];

        private string Call(string filter, string rest) => "{'filter':" + filter + ",'selection':'" + Selection(filter) + "'," + rest + "}";

        [Test]
        public void Filter_ChangesExactlyWhatSearchReturned()
        {
            var result = new SetFavoriteTool(playnite.Api).Run(Call("{'sources':['steam']}", "'favorite':true"));
            Assert.That(result["updated"].Select(g => (string)g["name"]), Is.EquivalentTo(new[] { "A", "B" }));
            Assert.That(new[] { a, b, hidden, other }.Select(g => g.Favorite), Is.EqualTo(new[] { true, true, false, false }));
        }

        [Test]
        public void Filter_CanTargetHiddenGamesExplicitly()
        {
            new SetHiddenTool(playnite.Api).Run(Call("{'sources':['Steam'],'hidden':true}", "'hidden':false"));
            Assert.That(hidden.Hidden, Is.False);
        }

        [Test]
        public void LibraryChangedSinceTheSearch_ChangesNothing_EvenWithTheSameCount()
        {
            var filter = "{'sources':['Steam']}";
            var selection = Selection(filter);
            playnite.Games.Remove(b.Id);
            var d = playnite.Game("D", g => g.SourceId = steam);

            var message = Message(new SetFavoriteTool(playnite.Api), "{'filter':" + filter + ",'selection':'" + selection + "','favorite':true}");
            Assert.That(message, Does.StartWith("The games matching the filter are not the ones in this selection"));
            Assert.That(message, Does.Not.Contain("2"), "the refusal must not tell the agent what would pass");
            Assert.That(d.Favorite, Is.False);
            Assert.That(playnite.Games.Updates, Is.Empty);
        }

        [Test]
        public void SelectionFromAnotherFilter_ChangesNothing()
        {
            Message(new SetFavoriteTool(playnite.Api), "{'filter':{'sources':['Steam']},'selection':'" + Selection("{'sources':['GOG']}") + "','favorite':true}");
            Assert.That(playnite.Games.Updates, Is.Empty);
        }

        [Test]
        public void WrongSelection_CreatesNoTags()
        {
            Message(new AddTagsTool(playnite.Api), "{'filter':{'sources':['Steam']},'selection':'bogus','tags':['New']}");
            Assert.That(playnite.Tags.Count, Is.EqualTo(0));
        }

        [TestCase("{'filter':{'sources':['Steam']},'favorite':true}", "'selection' is required with 'filter'")]
        [TestCase("{'filter':{},'selection':'x','favorite':true}", "'filter' needs at least one condition.")]
        [TestCase("{'filter':{'hidden':null},'selection':'x','favorite':true}", "Filter value(s) without content: hidden.")]
        [TestCase("{'filter':{'tags':[]},'selection':'x','favorite':true}", "Filter value(s) without content: tags.")]
        [TestCase("{'filter':{'tags':['  ']},'selection':'x','favorite':true}", "Filter value(s) without content: tags.")]
        [TestCase("{'filter':{'query':'  '},'selection':'x','favorite':true}", "Filter value(s) without content: query.")]
        [TestCase("{'filter':{'last_played_after':''},'selection':'x','favorite':true}", "Filter value(s) without content: last_played_after.")]
        [TestCase("{'filter':{'source':['Steam']},'selection':'x','favorite':true}", "Unknown filter(s): source.")]
        [TestCase("{'filter':['Steam'],'selection':'x','favorite':true}", "'filter' must be an object")]
        [TestCase("{'filter':{'sources':['Nope']},'selection':'x','favorite':true}", "Unknown source 'Nope'.")]
        [TestCase("{'filter':{'min_playtime_hours':0},'selection':'x','favorite':true}", "The filter matches every visible game in the library.")]
        [TestCase("{'filter':{'hidden':false},'selection':'x','favorite':true}", "The filter matches every visible game in the library.")]
        [TestCase("{'filter':{'hidden':true},'selection':'x','favorite':true}", "The filter matches every hidden game in the library.")]
        public void InvalidOrDegenerateFilters_AreRefused(string args, string message)
        {
            Assert.That(Message(new SetFavoriteTool(playnite.Api), args), Does.StartWith(message));
            Assert.That(playnite.Games.Updates, Is.Empty);
        }

        [Test]
        public void TargetingArgumentsThatDontFit_AreRefused()
        {
            var tool = new SetFavoriteTool(playnite.Api);
            Assert.That(Message(tool, "{'ids':['" + a.Id + "'],'filter':{'sources':['Steam']},'selection':'x','favorite':true}"),
                Is.EqualTo("Give either 'ids' or 'filter', not both."));
            Assert.That(Message(tool, "{'ids':['" + a.Id + "'],'selection':'x','favorite':true}"), Is.EqualTo("'selection' only goes with 'filter'."));
        }

        [Test]
        public void TooManyMatches_AreRefusedBeforeAnythingElse()
        {
            var many = FakePlaynite.Id(playnite.Sources, "Many");
            for (var i = 0; i <= WriteTool.MaxFilterMatches; i++)
            {
                playnite.Game("M" + i, g => g.SourceId = many);
            }

            Assert.That(new SearchGamesTool(playnite.Api).Run("{'sources':['Many'],'limit':1}")["selection"], Is.Null);
            Assert.That(Message(new SetFavoriteTool(playnite.Api), "{'filter':{'sources':['Many']},'selection':'x','favorite':true}"),
                Is.EqualTo($"The filter matches more than {WriteTool.MaxFilterMatches} games. Narrow it down; nothing was changed."));
        }

        [Test]
        public void Filter_IsCheckedAgainstTheHourlyLimit()
        {
            var gate = new WriteGate(new ChangeBudget(1), null);
            Assert.That(Message(new SetFavoriteTool(playnite.Api, gate), Call("{'sources':['Steam']}", "'favorite':true")),
                Does.StartWith("This call could make up to 2 changes, but only 1 more"));
        }

        [Test]
        public void SingleGameTools_AndAppendNote_DoNotOfferFilter()
        {
            var image = new SetGameImageTool(playnite.Api);
            Assert.That(image.InputSchema["properties"]["filter"], Is.Null);
            Assert.That(image.InputSchema["required"].Strings(), Does.Contain("ids"));
            Assert.That(Message(image, "{'filter':{'sources':['Steam']},'selection':'x','image':'cover','source':null}"),
                Is.EqualTo("This tool does not take 'filter'; give 'ids'."));

            var note = new AppendNoteTool(playnite.Api);
            Assert.That(note.InputSchema["properties"]["filter"], Is.Null);
            Assert.That(Message(note, Call("{'sources':['Steam']}", "'text':'x'")), Is.EqualTo("This tool does not take 'filter'; give 'ids'."));
        }

        [Test]
        public void Metadata_SingleGameFieldsAreRefusedWithAFilter()
        {
            Assert.That(Message(new UpdateGameMetadataTool(playnite.Api), Call("{'query':'A'}", "'name':'X'")),
                Does.StartWith("'name' can only be set for one game per call"));
        }

        [Test]
        public void Search_ReturnsASelectionOnlyForPlainSearches()
        {
            Assert.That((string)new SearchGamesTool(playnite.Api).Run("{'sources':['Steam'],'limit':1}")["selection"], Has.Length.EqualTo(24));
            Assert.That(new SearchGamesTool(playnite.Api).Run("{'query':'nothing like this'}")["selection"], Is.Null);
            Assert.That(new GetRecentlyPlayedTool(new SearchGamesTool(playnite.Api)).Run("{}")["selection"], Is.Null);
        }

        [Test]
        public void ManyChangedGames_AreSummarised_AndShareOneCallId()
        {
            using (var dir = new TempDir())
            {
                var journal = Path.Combine(dir.Path, "changes.jsonl");
                var tool = new SetFavoriteTool(playnite.Api, new WriteGate(new ChangeBudget(0), journal));
                var ids = Enumerable.Range(0, 60).Select(i => playnite.Game("Bulk " + i).Id.ToString()).ToList();
                var result = tool.Run("{'ids':[" + string.Join(",", ids.Select(i => "'" + i + "'")) + "],'favorite':true}");
                Assert.That(result["updated"].Count(), Is.EqualTo(WriteTool.ListedWhenCut));
                Assert.That((int)result["updated_count"], Is.EqualTo(60));
                Assert.That((string)result["note"], Does.Contain("change journal"));

                var calls = File.ReadAllLines(journal).Select(l => (string)Json.Parse(l)["call"]).Distinct().ToList();
                Assert.That(calls, Has.Count.EqualTo(1));
                Assert.That(calls[0], Has.Length.EqualTo(12));

                var again = tool.Run("{'ids':[" + string.Join(",", ids.Take(WriteTool.MaxListedGames).Select(i => "'" + i + "'")) + "],'favorite':true}");
                Assert.That(again["unchanged"].Count(), Is.EqualTo(WriteTool.MaxListedGames));
                Assert.That(again["unchanged_count"], Is.Null);
                Assert.That(again["note"], Is.Null);
            }
        }

        [Test]
        public void ManyFailures_AreSummarisedToo()
        {
            playnite.Games.FailUpdate = _ => true;
            var ids = Enumerable.Range(0, 60).Select(i => playnite.Game("F " + i).Id.ToString()).ToList();
            var result = new SetFavoriteTool(playnite.Api).Run("{'ids':[" + string.Join(",", ids.Select(i => "'" + i + "'")) + "],'favorite':true}");
            Assert.That(result["failed"].Count(), Is.EqualTo(WriteTool.ListedWhenCut));
            Assert.That((int)result["failed_count"], Is.EqualTo(60));
        }

        [Test]
        public void UpdatedAndUnchanged_AreBothSummarisedWhenBothAreLong()
        {
            var ids = Enumerable.Range(0, 60).Select(i => playnite.Game("Both " + i, g => g.Favorite = i % 2 == 0).Id.ToString()).ToList();
            var result = new SetFavoriteTool(playnite.Api).Run("{'ids':[" + string.Join(",", ids.Select(i => "'" + i + "'")) + "],'favorite':true}");
            Assert.That((int)result["updated_count"], Is.EqualTo(30));
            Assert.That((int)result["unchanged_count"], Is.EqualTo(30));
            Assert.That(result["unchanged"].Count(), Is.EqualTo(WriteTool.ListedWhenCut));
        }

        [Test]
        public void Filter_CountsCreatedValuesAgainstTheLimit()
        {
            var gate = new WriteGate(new ChangeBudget(2), null);
            Assert.That(Message(new AddTagsTool(playnite.Api, gate), Call("{'sources':['Steam']}", "'tags':['Brand New']")),
                Does.StartWith("This call could make up to 3 changes, but only 2 more"));
            Assert.That(playnite.Tags.Count, Is.EqualTo(0));
        }

        [Test]
        public void NullFilter_IsTheSameAsNoFilter()
        {
            new SetFavoriteTool(playnite.Api).Run("{'ids':['" + a.Id + "'],'filter':null,'selection':null,'favorite':true}");
            Assert.That(a.Favorite, Is.True);
        }
    }
    public class PerGameUpdateTests
    {
        private FakePlaynite playnite;
        private Game one;
        private Game two;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            one = playnite.Game("One", g => g.ReleaseDate = new ReleaseDate(1990));
            two = playnite.Game("Two");
        }

        [TearDown]
        public void TearDown() => playnite.Dispose();

        private string Updates(params string[] entries) => "{'updates':[" + string.Join(",", entries) + "]}";
        private static string Entry(Game game, string fields) => "{'id':'" + game.Id + "'," + fields + "}";
        private static string Message(string args, IMcpTool tool) => Assert.Throws<McpToolException>(() => tool.Run(args)).Message;

        [Test]
        public void DifferentValuesPerGame_InOneCall()
        {
            var result = new UpdateGameMetadataTool(playnite.Api).Run(Updates(
                Entry(one, "'release_date':'1998','sort_name':'One, The'"),
                Entry(two, "'name':'Two Renamed','genres':['Puzzle'],'links':[{'name':'Web','url':'https://two.example'}]")));

            Assert.That(result["updated"].Count(), Is.EqualTo(2));
            Assert.That(LibraryIndex.FormatReleaseDate(one.ReleaseDate), Is.EqualTo("1998"));
            Assert.That(one.SortingName, Is.EqualTo("One, The"));
            Assert.That(one.Name, Is.EqualTo("One"));
            Assert.That(two.Name, Is.EqualTo("Two Renamed"));
            Assert.That(two.ReleaseDate, Is.Null);
            Assert.That(two.GenreIds.Select(id => playnite.Genres.Get(id).Name), Is.EqualTo(new[] { "Puzzle" }));
            Assert.That(two.Links.Single().Url, Is.EqualTo("https://two.example"));
        }

        [Test]
        public void JournalRecordsEachGamesOwnFields_SoTheBatchCanBeUndone()
        {
            using (var dir = new TempDir())
            {
                var journal = Path.Combine(dir.Path, "changes.jsonl");
                var tool = new UpdateGameMetadataTool(playnite.Api, new WriteGate(new ChangeBudget(0), journal));
                tool.Run(Updates(Entry(one, "'release_date':'1998'"), Entry(two, "'critic_score':70,'name':'Renamed'")));

                var entries = File.ReadAllLines(journal).Select(Json.Parse).Where(e => e["before"] != null).ToList();
                var beforeOne = (JObject)entries.Single(e => (string)e["id"] == one.Id.ToString())["before"];
                var beforeTwo = (JObject)entries.Single(e => (string)e["id"] == two.Id.ToString())["before"];
                Assert.That(beforeOne.Properties().Select(p => p.Name), Is.EqualTo(new[] { "release_date" }));
                Assert.That(beforeTwo.Properties().Select(p => p.Name), Is.EquivalentTo(new[] { "name", "critic_score" }));

                var undo = new JArray(entries.Select(e => { var u = (JObject)e["before"].DeepClone(); u["id"] = e["id"]; return u; }));
                tool.Run(new JObject { ["updates"] = undo }.ToString());
                Assert.That(LibraryIndex.FormatReleaseDate(one.ReleaseDate), Is.EqualTo("1990"));
                Assert.That(two.Name, Is.EqualTo("Two"));
                Assert.That(two.CriticScore, Is.Null);
            }
        }

        [Test]
        public void UnknownIds_AreReportedAndTheRestApplied()
        {
            var result = new UpdateGameMetadataTool(playnite.Api).Run(Updates(Entry(one, "'critic_score':5"), "{'id':'nope','critic_score':1}"));
            Assert.That(result["not_found"].Strings(), Is.EqualTo(new[] { "nope" }));
            Assert.That(one.CriticScore, Is.EqualTo(5));
        }

        [Test]
        public void ValuesCreatedAcrossEntries_CountOnceAgainstTheLimit()
        {
            var gate = new WriteGate(new ChangeBudget(4), null);
            // 2 games + 'Shared' once + 'Only Two' = 4.
            new UpdateGameMetadataTool(playnite.Api, gate).Run(Updates(Entry(one, "'genres':['Shared']"), Entry(two, "'genres':['shared','Only Two']")));
            Assert.That(gate.Budget.Remaining, Is.EqualTo(0));
            Assert.That(playnite.Genres.Count, Is.EqualTo(2));
        }

        [Test]
        public void ValueCreatedOnlyForAGameThatFailedToSave_IsRemoved()
        {
            playnite.Games.FailUpdate = g => g == one;
            using (var dir = new TempDir())
            {
                var journal = Path.Combine(dir.Path, "changes.jsonl");
                var gate = new WriteGate(new ChangeBudget(100), journal);
                new UpdateGameMetadataTool(playnite.Api, gate).Run(Updates(Entry(one, "'genres':['Only One']"), Entry(two, "'genres':['Only Two']")));

                Assert.That(playnite.Genres.Select(g => g.Name), Is.EqualTo(new[] { "Only Two" }));
                Assert.That(File.ReadAllLines(journal).Count(l => l.Contains("created_genre")), Is.EqualTo(1));
                Assert.That(gate.Budget.Remaining, Is.EqualTo(98));
            }
        }

        [Test]
        public void ValuesCreatedPerEntry_AreRefusedWhenOverTheLimit()
        {
            var gate = new WriteGate(new ChangeBudget(3), null);
            // 2 games + 'Shared' + 'Only Two' = 4 > 3.
            Assert.That(Message(Updates(Entry(one, "'genres':['Shared']"), Entry(two, "'genres':['shared','Only Two']")), new UpdateGameMetadataTool(playnite.Api, gate)),
                Does.StartWith("This call could make up to 4 changes, but only 3 more"));
            Assert.That(playnite.Genres.Count, Is.EqualTo(0));
        }

        [Test]
        public void NullUpdates_IsTheSameAsNoUpdates()
        {
            new UpdateGameMetadataTool(playnite.Api).Run("{'updates':null,'ids':['" + one.Id + "'],'critic_score':4}");
            Assert.That(one.CriticScore, Is.EqualTo(4));
        }

        [Test]
        public void PerGameState_DoesNotLeakIntoTheNextCall()
        {
            using (var dir = new TempDir())
            {
                var journal = Path.Combine(dir.Path, "changes.jsonl");
                var tool = new UpdateGameMetadataTool(playnite.Api, new WriteGate(new ChangeBudget(0), journal));
                tool.Run(Updates(Entry(one, "'critic_score':1,'name':'Renamed'")));
                tool.Run("{'ids':['" + one.Id + "'],'release_date':'2001'}");
                var last = Json.Parse(File.ReadAllLines(journal).Last());
                Assert.That(((JObject)last["before"]).Properties().Select(p => p.Name), Is.EqualTo(new[] { "release_date" }));
            }
        }

        [Test]
        public void TooManyUpdates_NameUpdatesInTheError()
        {
            var entries = Enumerable.Range(0, WriteTool.MaxIds + 1).Select(_ => "{'id':'" + Guid.NewGuid() + "','critic_score':1}").ToArray();
            Assert.That(Message(Updates(entries), new UpdateGameMetadataTool(playnite.Api)), Is.EqualTo($"At most {WriteTool.MaxIds} entries in 'updates'."));
        }

        [Test]
        public void NullIdsBesideUpdates_AreAllowed()
        {
            new UpdateGameMetadataTool(playnite.Api).Run("{'ids':null,'filter':null,'updates':[" + Entry(one, "'critic_score':9") + "]}");
            Assert.That(one.CriticScore, Is.EqualTo(9));
        }

        [TestCase("{'updates':[],'name':'x'}", "'updates' must be a non-empty array")]
        [TestCase("{'updates':[{'critic_score':1}]}", "'updates' must be a non-empty array")]
        [TestCase("{'updates':'x'}", "'updates' must be a non-empty array")]
        public void MalformedUpdates_AreRefused(string args, string message)
        {
            Assert.That(Message(args, new UpdateGameMetadataTool(playnite.Api)), Does.StartWith(message));
        }

        [Test]
        public void UpdatesMixedWithOtherTargets_AreRefused()
        {
            var tool = new UpdateGameMetadataTool(playnite.Api);
            Assert.That(Message("{'ids':['" + one.Id + "'],'updates':[" + Entry(one, "'critic_score':1") + "]}", tool), Does.StartWith("Give 'updates' on its own"));
            Assert.That(Message("{'critic_score':3,'updates':[" + Entry(one, "'critic_score':1") + "]}", tool),
                Is.EqualTo("With 'updates', put 'critic_score' inside each entry."));
        }

        [Test]
        public void InvalidEntries_NameTheirGame()
        {
            var tool = new UpdateGameMetadataTool(playnite.Api);
            Assert.That(Message(Updates(Entry(one, "'release_date':'soon'")), tool),
                Is.EqualTo($"In the update for {one.Id}: 'release_date' must be a date as YYYY, YYYY-MM or YYYY-MM-DD."));
            Assert.That(Message(Updates(Entry(one, "'colour':'red'")), tool), Is.EqualTo($"Unknown field(s) in the update for {one.Id}: colour."));
            Assert.That(Message(Updates("{'id':'" + one.Id + "'}"), tool), Is.EqualTo($"The update for {one.Id} has no fields to change."));
            Assert.That(Message(Updates(Entry(one, "'critic_score':1"), Entry(one, "'critic_score':2")), tool),
                Is.EqualTo($"The game {one.Id} appears more than once in 'updates'."));
            Assert.That(playnite.Games.Updates, Is.Empty);
        }
    }
}
