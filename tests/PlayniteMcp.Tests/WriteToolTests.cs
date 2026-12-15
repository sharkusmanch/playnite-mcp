using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playnite.SDK.Models;
using PlayniteMcp.Mcp;
using PlayniteMcp.Tools;

namespace PlayniteMcp.Tests
{
    public class WriteToolTests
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

        private string Both(string rest) => "{'ids':['" + one.Id + "','" + two.Id + "']," + rest + "}";
        private static string Names(JToken list) => string.Join(",", (list ?? new JArray()).Select(g => (string)g["name"]));
        private string Updated => string.Join(",", playnite.Games.Updates.Select(u => u.Item.Name));

        private void Fails(WriteTool tool, string args, string message)
        {
            Assert.That(Assert.Throws<McpToolException>(() => tool.Run(args)).Message, Is.EqualTo(message));
            Assert.That(playnite.Games.Updates, Is.Empty);
            Assert.That(playnite.BufferDepth, Is.EqualTo(0));
        }

        private IEnumerable<WriteTool> AllTools() => new WriteTool[]
        {
            new SetCompletionStatusTool(playnite.Api), new AddTagsTool(playnite.Api), new RemoveTagsTool(playnite.Api),
            new SetFavoriteTool(playnite.Api), new SetHiddenTool(playnite.Api), new SetUserScoreTool(playnite.Api), new AppendNoteTool(playnite.Api)
        };

        [Test]
        public void Schemas_RequireIdsAndTheToolsOwnArgument()
        {
            Assert.That(AllTools().Select(t => t.Name + ":" + string.Join(",", t.InputSchema["required"].Strings())), Is.EqualTo(new[]
            {
                "set_completion_status:ids,status", "add_tags:ids,tags", "remove_tags:ids,tags",
                "set_favorite:ids,favorite", "set_hidden:ids,hidden", "set_user_score:ids,score", "append_note:ids,text"
            }));
        }

        [Test]
        public void MissingIds_AreRejectedByEveryTool()
        {
            foreach (var tool in AllTools())
            {
                Fails(tool, "{}", "'ids' is required.");
            }
        }

        [Test]
        public void MoreThan200Ids_AreRejected()
        {
            string Ids(int n) => "{'ids':[" + string.Join(",", Enumerable.Range(0, n).Select(_ => "'" + Guid.NewGuid() + "'")) + "],'favorite':true}";
            Assert.That(new SetFavoriteTool(playnite.Api).Run(Ids(200))["not_found"].Count(), Is.EqualTo(200));
            Fails(new SetFavoriteTool(playnite.Api), Ids(201), "At most 200 ids per call.");
        }

        [Test]
        public void Result_SeparatesUpdatedUnchangedAndNotFound()
        {
            two.Favorite = true;
            var missing = Guid.NewGuid();
            var result = new SetFavoriteTool(playnite.Api).Run("{'ids':['" + one.Id + "','" + two.Id + "','" + missing + "','junk'],'favorite':true}");

            Assert.That(result.Compact(), Is.EqualTo(Json.Parse(
                "{'updated':[{'id':'" + one.Id + "','name':'One'}],'unchanged':[{'id':'" + two.Id + "','name':'Two'}],'not_found':['" + missing + "','junk']}").Compact()));
            Assert.That(Updated, Is.EqualTo("One"));
        }

        [Test]
        public void Changes_RunOnTheUiThreadInOneBufferedUpdate()
        {
            new SetFavoriteTool(playnite.Api).Run(Both("'favorite':true"));
            Assert.That(playnite.Games.Updates.Select(u => u.Thread), Is.All.SameAs(UiThread.Dispatcher.Thread));
            Assert.That(playnite.Games.Updates.Select(u => u.Buffered), Is.EqualTo(new[] { true, true }));
            Assert.That(playnite.BuffersOpened, Is.EqualTo(1));
            Assert.That(playnite.BufferDepth, Is.EqualTo(0));
        }

        [Test]
        public void RepeatedId_IsChangedOnce()
        {
            new AppendNoteTool(playnite.Api).Run("{'ids':['" + one.Id + "','" + one.Id + "'],'text':'x'}");
            Assert.That(one.Notes, Is.EqualTo("x"));
        }

        [Test]
        [KnownBug("WriteTool.cs:109 removes duplicate ids by spelling, so the same id in upper case is changed twice")]
        public void RepeatedIdInAnotherCase_IsChangedOnce()
        {
            new AppendNoteTool(playnite.Api).Run("{'ids':['" + one.Id + "','{" + one.Id.ToString().ToUpperInvariant() + "}'],'text':'x'}");
            Assert.That(one.Notes, Is.EqualTo("x"));
        }

        [Test]
        public void SetCompletionStatus_ResolvesTheNameIgnoringCase()
        {
            var beaten = FakePlaynite.Id(playnite.Statuses, "Beaten");
            two.CompletionStatusId = beaten;
            var result = new SetCompletionStatusTool(playnite.Api).Run(Both("'status':'beaten'"));
            Assert.That(one.CompletionStatusId, Is.EqualTo(beaten));
            Assert.That(Names(result["updated"]), Is.EqualTo("One"));
            Assert.That(Names(result["unchanged"]), Is.EqualTo("Two"));
        }

        [Test]
        public void SetCompletionStatus_RejectsUnknownOrMissingStatus()
        {
            FakePlaynite.Id(playnite.Statuses, "Beaten");
            Fails(new SetCompletionStatusTool(playnite.Api), Both("'status':'Beat'"), "Unknown completion status 'Beat'. Did you mean: 'Beaten'?");
            Fails(new SetCompletionStatusTool(playnite.Api), Both("'status':null"), "'status' is required.");
            Assert.That(playnite.Statuses.Count, Is.EqualTo(1));
        }

        [Test]
        public void AddTags_KeepsExistingTagsReusesNamesAndCreatesMissingOnes()
        {
            var rpg = FakePlaynite.Id(playnite.Tags, "RPG");
            var old = FakePlaynite.Id(playnite.Tags, "Old");
            one.TagIds = new List<Guid> { old };
            two.TagIds = null;

            var result = new AddTagsTool(playnite.Api).Run(Both("'tags':['rpg','New','new']"));

            Assert.That(playnite.Tags.Select(t => t.Name), Is.EqualTo(new[] { "RPG", "Old", "New" }));
            var created = playnite.Tags.Last().Id;
            Assert.That(one.TagIds, Is.EqualTo(new[] { old, rpg, created }));
            Assert.That(two.TagIds, Is.EqualTo(new[] { rpg, created }));
            Assert.That(Names(result["updated"]), Is.EqualTo("One,Two"));
        }

        [Test]
        public void AddTags_GameThatHasThemAll_IsUnchanged()
        {
            one.TagIds = FakePlaynite.Ids(playnite.Tags, "a", "b");
            two.TagIds = FakePlaynite.Ids(playnite.Tags, "a");
            var result = new AddTagsTool(playnite.Api).Run(Both("'tags':['a','b']"));
            Assert.That(Names(result["unchanged"]), Is.EqualTo("One"));
            Assert.That(two.TagIds, Is.EqualTo(FakePlaynite.Ids(playnite.Tags, "a", "b")));
            Assert.That(Updated, Is.EqualTo("Two"));
        }

        [Test]
        public void AddTags_RequiresTags() => Fails(new AddTagsTool(playnite.Api), Both("'tags':[]"), "'tags' is required.");

        [Test]
        [KnownBug("WriteTools.cs:62 creates tags before any game is looked up, so a call that changes no game still adds tags to the library")]
        public void AddTags_WhenNoGameIsFound_CreatesNoTags()
        {
            new AddTagsTool(playnite.Api).Run("{'ids':['" + Guid.NewGuid() + "'],'tags':['Orphan']}");
            Assert.That(playnite.Tags.Select(t => t.Name), Is.Empty);
        }

        [Test]
        public void RemoveTags_RemovesOnlyTheNamedOnesAndKeepsTheTagItself()
        {
            one.TagIds = FakePlaynite.Ids(playnite.Tags, "a", "b", "c");
            var result = new RemoveTagsTool(playnite.Api).Run(Both("'tags':['A','c']"));
            Assert.That(one.TagIds, Is.EqualTo(FakePlaynite.Ids(playnite.Tags, "b")));
            Assert.That(Names(result["updated"]), Is.EqualTo("One"));
            Assert.That(Names(result["unchanged"]), Is.EqualTo("Two"));
            Assert.That(playnite.Tags.Count, Is.EqualTo(3));
        }

        [Test]
        public void RemoveTags_RejectsUnknownTags()
        {
            Fails(new RemoveTagsTool(playnite.Api), Both("'tags':['zzz']"), "Unknown tag 'zzz'. Use list_values with field 'tags' to see valid values.");
            Fails(new RemoveTagsTool(playnite.Api), Both("'tags':null"), "'tags' is required.");
        }

        [TestCase(true, "One", "Two")]
        [TestCase(false, "Two", "One")]
        public void SetFavorite(bool value, string updated, string unchanged)
        {
            two.Favorite = true;
            var result = new SetFavoriteTool(playnite.Api).Run(Both("'favorite':" + (value ? "true" : "false")));
            Assert.That(new[] { one.Favorite, two.Favorite }, Is.All.EqualTo(value));
            Assert.That(Names(result["updated"]) + "|" + Names(result["unchanged"]), Is.EqualTo(updated + "|" + unchanged));
        }

        [TestCase(true, "One", "Two")]
        [TestCase(false, "Two", "One")]
        public void SetHidden(bool value, string updated, string unchanged)
        {
            two.Hidden = true;
            var result = new SetHiddenTool(playnite.Api).Run(Both("'hidden':" + (value ? "true" : "false")));
            Assert.That(new[] { one.Hidden, two.Hidden }, Is.All.EqualTo(value));
            Assert.That(Names(result["updated"]) + "|" + Names(result["unchanged"]), Is.EqualTo(updated + "|" + unchanged));
        }

        [Test]
        public void BooleanTools_RequireTheirValue()
        {
            Fails(new SetFavoriteTool(playnite.Api), Both("'favorite':null"), "'favorite' is required.");
            Fails(new SetHiddenTool(playnite.Api), Both("'hidden':null"), "'hidden' is required.");
            Fails(new SetHiddenTool(playnite.Api), Both("'hidden':'yes'"), "'hidden' must be true or false.");
        }

        [TestCase("0", 0)]
        [TestCase("100", 100)]
        [TestCase("null", null)]
        public void SetUserScore(string value, int? expected)
        {
            one.UserScore = 42;
            two.UserScore = expected;
            var result = new SetUserScoreTool(playnite.Api).Run(Both("'score':" + value));
            Assert.That(one.UserScore, Is.EqualTo(expected));
            Assert.That(two.UserScore, Is.EqualTo(expected));
            Assert.That(Names(result["updated"]) + "|" + Names(result["unchanged"]), Is.EqualTo("One|Two"));
        }

        [Test]
        public void SetUserScore_RejectsMissingAndOutOfRangeScores()
        {
            var tool = new SetUserScoreTool(playnite.Api);
            Fails(tool, "{'ids':['" + one.Id + "']}", "'score' is required (use null to clear).");
            Fails(tool, Both("'score':101"), "'score' must be a whole number between 0 and 100.");
            Fails(tool, Both("'score':-1"), "'score' must be a whole number between 0 and 100.");
        }

        [TestCase(null, "new")]
        [TestCase("  ", "new")]
        [TestCase("old", "old\n\nnew")]
        [TestCase("old\r\n\r\n", "old\n\nnew")]
        public void AppendNote_KeepsExistingNotes(string existing, string expected)
        {
            one.Notes = existing;
            var result = new AppendNoteTool(playnite.Api).Run("{'ids':['" + one.Id + "'],'text':' new '}");
            Assert.That(one.Notes, Is.EqualTo(expected));
            Assert.That(Names(result["updated"]), Is.EqualTo("One"));
        }

        [Test]
        public void AppendNote_RequiresTextUpTo5000Characters()
        {
            var tool = new AppendNoteTool(playnite.Api);
            Fails(tool, Both("'text':' '"), "'text' is required.");
            Fails(tool, Both("'text':'" + new string('x', 5001) + "'"), "'text' is longer than 5000 characters.");
            tool.Run(Both("'text':'" + new string('x', 5000) + "'"));
            Assert.That(one.Notes.Length, Is.EqualTo(5000));
        }
    }
}
