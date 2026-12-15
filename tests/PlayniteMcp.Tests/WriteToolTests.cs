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
                "set_completion_status:status", "add_tags:tags", "remove_tags:tags",
                "set_favorite:favorite", "set_hidden:hidden", "set_user_score:score", "append_note:ids,text"
            }));
        }

        [Test]
        public void MissingIds_AreRejectedByEveryTool()
        {
            foreach (var tool in AllTools())
            {
                Fails(tool, "{}", tool is AppendNoteTool ? "'ids' is required." : "Give 'ids' or 'filter' to choose the games.");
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
        public void RepeatedIdInAnotherCase_IsChangedOnce()
        {
            new AppendNoteTool(playnite.Api).Run("{'ids':['" + one.Id + "','{" + one.Id.ToString().ToUpperInvariant() + "}'],'text':'x'}");
            Assert.That(one.Notes, Is.EqualTo("x"));
        }

        [Test]
        public void FailedSave_IsReportedAndTheGameIsRestored()
        {
            one.Notes = "keep";
            playnite.Games.FailUpdate = g => g == one;
            var result = new AppendNoteTool(playnite.Api).Run(Both("'text':'x'"));

            Assert.That((string)result["failed"].Single()["name"], Is.EqualTo("One"));
            Assert.That((string)result["failed"].Single()["error"], Is.EqualTo("Disk full"));
            Assert.That(one.Notes, Is.EqualTo("keep"), "the live game must not keep a change that was not saved");
            Assert.That(Names(result["updated"]), Is.EqualTo("Two"));
            Assert.That(playnite.BufferDepth, Is.EqualTo(0));

            playnite.Games.FailUpdate = _ => false;
            var retry = new AppendNoteTool(playnite.Api).Run("{'ids':['" + one.Id + "'],'text':'x'}");
            Assert.That(Names(retry["updated"]), Is.EqualTo("One"), "a retry must not be reported as unchanged");
        }

        [Test]
        public void ErrorAfterSaving_IsAWarningAndStillCountsAndJournals()
        {
            using (var dir = new TempDir())
            {
                var path = System.IO.Path.Combine(dir.Path, "changes.jsonl");
                var budget = new ChangeBudget(10);
                playnite.ThrowWhenBufferEnds = true;

                var result = new AppendNoteTool(playnite.Api, new WriteGate(budget, path)).Run(Both("'text':'x'"));

                Assert.That(Names(result["updated"]), Is.EqualTo("One,Two"));
                Assert.That((string)result["warning"], Does.Contain("ItemUpdated handler failed").And.Contain("Do not repeat this call."));
                Assert.That(budget.Remaining, Is.EqualTo(8));
                Assert.That(System.IO.File.ReadAllLines(path), Has.Length.EqualTo(2));
            }
        }

        [Test]
        public void AddTags_LimitsCountAndLength()
        {
            var tool = new AddTagsTool(playnite.Api);
            var many = string.Join(",", Enumerable.Range(0, 21).Select(i => "'t" + i + "'"));
            Fails(tool, Both("'tags':[" + many + "]"), "At most 20 tags per call.");
            Fails(tool, Both("'tags':['" + new string('x', 101) + "']"), "Tag names can be at most 100 characters.");
            Assert.That(playnite.Tags.Count, Is.EqualTo(0));
            tool.Run(Both("'tags':['" + new string('x', 100) + "']"));
            Assert.That(playnite.Tags.Count, Is.EqualTo(1));
        }

        [Test]
        public void AddTags_WhenEverySaveFails_RemovesTheTagsItCreated()
        {
            FakePlaynite.Id(playnite.Tags, "Existing");
            playnite.Games.FailUpdate = _ => true;
            var result = new AddTagsTool(playnite.Api).Run(Both("'tags':['Existing','BrandNew']"));
            Assert.That(result["failed"].Count(), Is.EqualTo(2));
            Assert.That(playnite.Tags.Select(t => t.Name), Is.EqualTo(new[] { "Existing" }));
        }

        [Test]
        public void AddTags_CreatedTagsCountAgainstTheLimitAndAreJournalled()
        {
            using (var dir = new TempDir())
            {
                var path = System.IO.Path.Combine(dir.Path, "changes.jsonl");
                var budget = new ChangeBudget(4);
                FakePlaynite.Id(playnite.Tags, "Old");
                var gate = new WriteGate(budget, path);

                // 2 games + 3 new tags = 5 > 4: refused before anything is created.
                var refused = Assert.Throws<McpToolException>(() => new AddTagsTool(playnite.Api, gate).Run(Both("'tags':['old','A','B','C']")));
                Assert.That(refused.Message, Does.StartWith("This call could make up to 5 changes, but only 4 more"));
                Assert.That(playnite.Tags.Count, Is.EqualTo(1));

                new AddTagsTool(playnite.Api, gate).Run(Both("'tags':['old','A']"));
                Assert.That(budget.Remaining, Is.EqualTo(1));
                var entries = System.IO.File.ReadAllLines(path).Select(Json.Parse).ToList();
                Assert.That(entries.Count(e => e["created_tag"] != null), Is.EqualTo(1));
                Assert.That((string)entries.Single(e => e["created_tag"] != null)["created_tag"]["name"], Is.EqualTo("A"));
            }
        }

        [Test]
        public void Budget_IsRestoredFromTheJournalOfTheLastHour()
        {
            using (var dir = new TempDir())
            {
                var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
                var path = System.IO.Path.Combine(dir.Path, "changes.jsonl");
                System.IO.File.WriteAllLines(path, new[]
                {
                    "{\"time\":\"" + now.AddMinutes(-90).ToString("o") + "\"}",
                    "{\"time\":\"" + now.AddMinutes(-30).ToString("o") + "\"}",
                    "not json",
                    "{\"time\":\"" + now.AddMinutes(-5).ToString("o") + "\"}"
                });
                var budget = new ChangeBudget(10, () => now);
                budget.RestoreFrom(path);
                Assert.That(budget.Remaining, Is.EqualTo(8));
                now = now.AddMinutes(31);
                Assert.That(budget.Remaining, Is.EqualTo(9));
            }
        }

        [Test]
        public void ClosedGate_RefusesWithoutChangingAnything()
        {
            var gate = new WriteGate(new ChangeBudget(0), null);
            gate.Close();
            Fails(new SetFavoriteTool(playnite.Api, gate), Both("'favorite':true"), WriteTool.GateClosedMessage);
            Assert.That(one.Favorite, Is.False);
        }

        [Test]
        public void Budget_RefusesACallThatCouldExceedItAndCountsOnlyRealChanges()
        {
            var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var budget = new ChangeBudget(3, () => now);
            var gate = new WriteGate(budget, null);
            two.Favorite = true;

            // Two games found, one actually changes.
            new SetFavoriteTool(playnite.Api, gate).Run(Both("'favorite':true"));
            Assert.That(budget.Remaining, Is.EqualTo(2));

            new SetHiddenTool(playnite.Api, gate).Run(Both("'hidden':true"));
            Assert.That(budget.Remaining, Is.EqualTo(0));

            var three = playnite.Game("Three");
            var refused = Assert.Throws<McpToolException>(() => new SetFavoriteTool(playnite.Api, gate).Run("{'ids':['" + three.Id + "'],'favorite':true}"));
            Assert.That(refused.Message, Is.EqualTo("No more changes are allowed in the next hour " +
                "(limit 3 per hour, set in the Playnite MCP Server settings). No changes were made."));
            Assert.That(three.Favorite, Is.False);

            now = now.AddMinutes(61);
            Assert.That(budget.Remaining, Is.EqualTo(3));
            new SetFavoriteTool(playnite.Api, gate).Run("{'ids':['" + three.Id + "'],'favorite':true}");
            Assert.That(three.Favorite, Is.True);
        }

        [Test]
        public void Journal_RecordsOldAndNewValuesOfChangedGamesOnly()
        {
            using (var dir = new TempDir())
            {
                var path = System.IO.Path.Combine(dir.Path, "changes.jsonl");
                var gate = new WriteGate(new ChangeBudget(0), path);
                one.UserScore = 40;
                two.UserScore = 70;

                new SetUserScoreTool(playnite.Api, gate).Run(Both("'score':70"));

                var lines = System.IO.File.ReadAllLines(path);
                Assert.That(lines, Has.Length.EqualTo(1));
                var entry = Json.Parse(lines[0]);
                Assert.That((string)entry["tool"], Is.EqualTo("set_user_score"));
                Assert.That((string)entry["id"], Is.EqualTo(one.Id.ToString()));
                Assert.That(((int)entry["before"], (int)entry["after"]), Is.EqualTo((40, 70)));
                Assert.That(DateTime.TryParse((string)entry["time"], out _), Is.True);
            }
        }

        [Test]
        public void Journal_ThatGrowsTooLarge_IsRotated()
        {
            using (var dir = new TempDir())
            {
                var path = System.IO.Path.Combine(dir.Path, "changes.jsonl");
                System.IO.File.WriteAllText(path, new string('x', (int)WriteGate.MaxJournalBytes + 1));
                new WriteGate(new ChangeBudget(0), path).Journal(new[] { new JObject { ["a"] = 1 } });
                Assert.That(System.IO.File.ReadAllText(path), Is.EqualTo("{\"a\":1}\n"));
                Assert.That(new System.IO.FileInfo(System.IO.Path.Combine(dir.Path, "changes.1.jsonl")).Length, Is.EqualTo(WriteGate.MaxJournalBytes + 1));
            }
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
