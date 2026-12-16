using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playnite.SDK.Models;
using PlayniteMcp.Mcp;
using PlayniteMcp.Tools;

namespace PlayniteMcp.Tests
{
    public class LibraryValueToolTests
    {
        private FakePlaynite playnite;
        private TempDir dir;
        private WriteGate gate;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            dir = new TempDir();
            gate = new WriteGate(new ChangeBudget(100), Path.Combine(dir.Path, "changes.jsonl"));
        }

        [TearDown]
        public void TearDown()
        {
            playnite.Dispose();
            dir.Dispose();
        }

        private List<JObject> Journal()
        {
            var path = Path.Combine(dir.Path, "changes.jsonl");
            return File.Exists(path) ? File.ReadAllLines(path).Select(Json.Parse).ToList() : new List<JObject>();
        }

        private static string Message(IMcpTool tool, JObject args) => Assert.Throws<McpToolException>(() => tool.Execute(args)).Message;

        private JObject Rename(JObject args) => new RenameValueTool(playnite.Api, gate).Run(args.ToString());
        private JObject Merge(JObject args) => new MergeValuesTool(playnite.Api, gate).Run(args.ToString());
        private JObject Delete(JObject args) => new DeleteValuesTool(playnite.Api, gate).Run(args.ToString());

        // ---- rename_value ----

        [Test]
        public void Rename_ChangesTheName_AndJournalsTheOldOne()
        {
            var rpg = FakePlaynite.Id(playnite.Genres, "RPG");
            playnite.Game("A", g => g.GenreIds = new List<Guid> { rpg });

            var result = Rename(new JObject { ["field"] = "genres", ["name"] = "rpg", ["new_name"] = "Role-playing" });

            Assert.That(playnite.Genres.Get(rpg).Name, Is.EqualTo("Role-playing"));
            Assert.That(result["renamed"].Compact(), Is.EqualTo($"{{\"id\":\"{rpg}\",\"before\":\"RPG\",\"after\":\"Role-playing\"}}"));
            Assert.That((int)result["games_using"], Is.EqualTo(1));
            Assert.That(gate.Budget.Remaining, Is.EqualTo(99));
            var entry = Journal().Single();
            Assert.That((string)entry["tool"], Is.EqualTo("rename_value"));
            Assert.That((string)entry["renamed_genre"]["before"], Is.EqualTo("RPG"));
        }

        [Test]
        public void Rename_RefusesAClash_AndAllowsACaseChange()
        {
            FakePlaynite.Ids(playnite.Tags, "Backlog", "Done");

            Assert.That(Message(new RenameValueTool(playnite.Api, gate), new JObject { ["field"] = "tags", ["name"] = "Backlog", ["new_name"] = "done" }),
                Does.Contain("merge_values").And.EndWith(ValueTool.Nothing));
            Assert.That(Message(new RenameValueTool(playnite.Api, gate), new JObject { ["field"] = "tags", ["name"] = "Missing", ["new_name"] = "X" }),
                Does.StartWith("There is no tag named 'Missing'"));
            Assert.That(Message(new RenameValueTool(playnite.Api, gate), new JObject { ["field"] = "platforms", ["name"] = "PC", ["new_name"] = "X" }),
                Does.Contain("Platforms and completion statuses"));

            Rename(new JObject { ["field"] = "tags", ["name"] = "Backlog", ["new_name"] = "BACKLOG" });
            Assert.That(playnite.Tags.Select(t => t.Name), Is.EquivalentTo(new[] { "BACKLOG", "Done" }));
            Assert.That((bool)Rename(new JObject { ["field"] = "tags", ["name"] = "BACKLOG", ["new_name"] = "BACKLOG" })["unchanged"], Is.True);
            Assert.That(Journal().Count, Is.EqualTo(1));
        }

        [Test]
        public void Rename_RespectsTheGateAndTheBudget()
        {
            FakePlaynite.Ids(playnite.Tags, "A");
            var closed = new WriteGate(new ChangeBudget(10), null);
            closed.Close();
            Assert.That(Message(new RenameValueTool(playnite.Api, closed), new JObject { ["field"] = "tags", ["name"] = "A", ["new_name"] = "B" }),
                Is.EqualTo(WriteTool.GateClosedMessage));

            var spent = new WriteGate(new ChangeBudget(1), null);
            spent.Budget.Record(1);
            Assert.That(Message(new RenameValueTool(playnite.Api, spent), new JObject { ["field"] = "tags", ["name"] = "A", ["new_name"] = "B" }),
                Does.StartWith("This call would make 1 changes"));
            Assert.That(playnite.Tags.Single().Name, Is.EqualTo("A"));
        }

        // ---- merge_values ----

        [Test]
        public void Merge_ReplacesInEveryGame_DeletesTheMerged_AndListsPresets()
        {
            var ids = FakePlaynite.Ids(playnite.Tags, "Backlog", "backlog ", "To play", "Other");
            var a = playnite.Game("A", g => g.TagIds = new List<Guid> { ids[0], ids[3] });
            var b = playnite.Game("B", g => g.TagIds = new List<Guid> { ids[1], ids[2] });
            var c = playnite.Game("C", g => g.TagIds = new List<Guid> { ids[3] });
            playnite.Preset("Backlog view", s => s.Tag = new IdItemFilterItemProperties { Ids = new List<Guid> { ids[2] } });
            playnite.Preset("Other view", s => s.Tag = new IdItemFilterItemProperties { Ids = new List<Guid> { ids[3] } });

            var result = Merge(new JObject { ["field"] = "tags", ["names"] = new JArray("backlog ", "To play"), ["into"] = "Backlog" });

            Assert.That(playnite.Tags.Select(t => t.Name), Is.EquivalentTo(new[] { "Backlog", "Other" }));
            Assert.That(a.TagIds, Is.EqualTo(new[] { ids[0], ids[3] }), "untouched");
            Assert.That(b.TagIds, Is.EqualTo(new[] { ids[0] }), "both replaced by one");
            Assert.That(c.TagIds, Is.EqualTo(new[] { ids[3] }));
            Assert.That((bool)result["into"]["created"], Is.False);
            Assert.That(result["deleted"].Strings(), Is.EquivalentTo(new[] { "backlog ", "To play" }));
            Assert.That(result["filter_presets_to_check"].Strings(), Is.EqualTo(new[] { "Backlog view" }));
            Assert.That((int)result["games_updated"], Is.EqualTo(1));
            Assert.That(gate.Budget.Remaining, Is.EqualTo(97), "one game, two deletions");
            Assert.That(playnite.Games.Updates.All(u => u.Buffered), Is.True);

            var game = Journal().Single(e => e["id"] != null);
            Assert.That(game["before"].Compact(), Is.EqualTo("{\"tags\":[\"backlog \",\"To play\"]}"));
            Assert.That(game["after"].Compact(), Is.EqualTo("{\"tags\":[\"Backlog\"]}"));
            Assert.That(Journal().Count(e => e["deleted_tag"] != null), Is.EqualTo(2));
        }

        [Test]
        public void Merge_Companies_CoversDevelopersAndPublishers_AndCreatesInto()
        {
            var ids = FakePlaynite.Ids(playnite.Companies, "Bethesda Softworks", "Bethesda Game Studios");
            var game = playnite.Game("Skyrim", g =>
            {
                g.DeveloperIds = new List<Guid> { ids[1] };
                g.PublisherIds = new List<Guid> { ids[0] };
            });

            var result = Merge(new JObject { ["field"] = "companies", ["names"] = new JArray("Bethesda Softworks", "Bethesda Game Studios"), ["into"] = "Bethesda" });

            var into = playnite.Companies.Single();
            Assert.That(into.Name, Is.EqualTo("Bethesda"));
            Assert.That((bool)result["into"]["created"], Is.True);
            Assert.That(game.DeveloperIds, Is.EqualTo(new[] { into.Id }));
            Assert.That(game.PublisherIds, Is.EqualTo(new[] { into.Id }));
            Assert.That(gate.Budget.Remaining, Is.EqualTo(96), "create, one game, two deletions");
            Assert.That(Journal().Single(e => e["id"] != null)["after"].Compact(), Is.EqualTo("{\"developers\":[\"Bethesda\"],\"publishers\":[\"Bethesda\"]}"));
            Assert.That(Journal().Count(e => e["created_company"] != null), Is.EqualTo(1));
        }

        [Test]
        public void Merge_Sources_SetsTheSourceId()
        {
            var ids = FakePlaynite.Ids(playnite.Sources, "Xbox", "Microsoft Store");
            var game = playnite.Game("Halo", g => g.SourceId = ids[1]);

            Merge(new JObject { ["field"] = "sources", ["names"] = new JArray("Microsoft Store"), ["into"] = "Xbox" });

            Assert.That(game.SourceId, Is.EqualTo(ids[0]));
            Assert.That(playnite.Sources.Select(s => s.Name), Is.EqualTo(new[] { "Xbox" }));
            Assert.That(Journal().Single(e => e["id"] != null)["before"].Compact(), Is.EqualTo("{\"source\":\"Microsoft Store\"}"));
        }

        [Test]
        public void Merge_KeepsValuesAGameFailedToDrop()
        {
            var ids = FakePlaynite.Ids(playnite.Genres, "RPG", "Rpg2", "Rpg3");
            var bad = playnite.Game("Bad", g => g.GenreIds = new List<Guid> { ids[1] });
            var good = playnite.Game("Good", g => g.GenreIds = new List<Guid> { ids[2] });
            playnite.Games.FailUpdate = g => g.Id == bad.Id;

            var result = Merge(new JObject { ["field"] = "genres", ["names"] = new JArray("Rpg2", "Rpg3"), ["into"] = "RPG" });

            Assert.That(bad.GenreIds, Is.EqualTo(new[] { ids[1] }), "reverted");
            Assert.That(good.GenreIds, Is.EqualTo(new[] { ids[0] }));
            Assert.That(result["kept"].Strings(), Is.EqualTo(new[] { "Rpg2" }));
            Assert.That(result["deleted"].Strings(), Is.EqualTo(new[] { "Rpg3" }));
            Assert.That(result["failed"].Single()["name"].ToString(), Is.EqualTo("Bad"));
            Assert.That(gate.Budget.Remaining, Is.EqualTo(98));
        }

        [Test]
        public void Merge_RefusesBadInput_AndTheBudget()
        {
            FakePlaynite.Ids(playnite.Tags, "A", "B");
            var tool = new MergeValuesTool(playnite.Api, gate);
            Assert.That(Message(tool, new JObject { ["field"] = "tags", ["names"] = new JArray("A"), ["into"] = "a" }), Does.StartWith("Every name given is 'A' itself"));
            Assert.That(Message(tool, new JObject { ["field"] = "tags", ["names"] = new JArray("Nope"), ["into"] = "A" }), Does.StartWith("There is no tag named 'Nope'"));
            Assert.That(Message(tool, new JObject { ["field"] = "tags", ["names"] = new JArray(), ["into"] = "A" }), Does.StartWith("'names' is required"));
            var many = new JArray(Enumerable.Range(0, 21).Select(i => "A"));
            Assert.That(Message(tool, new JObject { ["field"] = "tags", ["names"] = many, ["into"] = "B" }), Does.StartWith("Give 1 to 20 names"));

            var small = new WriteGate(new ChangeBudget(1), null);
            Assert.That(Message(new MergeValuesTool(playnite.Api, small), new JObject { ["field"] = "tags", ["names"] = new JArray("B"), ["into"] = "New" }),
                Does.StartWith("This call would make 2 changes"));
            Assert.That(playnite.Tags.Select(t => t.Name), Is.EquivalentTo(new[] { "A", "B" }));
        }

        // ---- delete_values ----

        [Test]
        public void Delete_Unused_DeletesOnlyThoseNoGameUses()
        {
            var ids = FakePlaynite.Ids(playnite.Companies, "Dev", "Pub", "Nobody");
            playnite.Game("A", g =>
            {
                g.DeveloperIds = new List<Guid> { ids[0] };
                g.PublisherIds = new List<Guid> { ids[1] };
            });

            var result = Delete(new JObject { ["field"] = "companies", ["unused"] = true });

            Assert.That(result["deleted"].Strings(), Is.EqualTo(new[] { "Nobody" }));
            Assert.That(playnite.Companies.Select(c => c.Name), Is.EquivalentTo(new[] { "Dev", "Pub" }));
            Assert.That((string)Journal().Single()["deleted_company"]["name"], Is.EqualTo("Nobody"));

            result = Delete(new JObject { ["field"] = "companies", ["unused"] = true });
            Assert.That(result["deleted"], Is.Empty);
            Assert.That((string)result["note"], Is.EqualTo("Every company is used by at least one game."));
        }

        [Test]
        public void Delete_RefusesUsedValues_UnlessRemoveFromGames()
        {
            var ids = FakePlaynite.Ids(playnite.Tags, "Old", "Keep");
            var game = playnite.Game("A", g => g.TagIds = new List<Guid> { ids[0], ids[1] });
            var tool = new DeleteValuesTool(playnite.Api, gate);

            Assert.That(Message(tool, new JObject { ["field"] = "tags", ["names"] = new JArray("Old") }),
                Does.StartWith("Games still use 'Old' (1 games)").And.EndWith(ValueTool.Nothing));
            Assert.That(Message(tool, new JObject { ["field"] = "tags" }), Does.StartWith("Give either 'names' or unused: true"));
            Assert.That(Message(tool, new JObject { ["field"] = "tags", ["names"] = new JArray("Old"), ["unused"] = true }), Does.StartWith("Give either"));
            Assert.That(playnite.Tags.Count, Is.EqualTo(2));

            var result = Delete(new JObject { ["field"] = "tags", ["names"] = new JArray("old"), ["remove_from_games"] = true });

            Assert.That(game.TagIds, Is.EqualTo(new[] { ids[1] }));
            Assert.That(playnite.Tags.Select(t => t.Name), Is.EqualTo(new[] { "Keep" }));
            Assert.That(result["deleted"].Strings(), Is.EqualTo(new[] { "Old" }));
            Assert.That(gate.Budget.Remaining, Is.EqualTo(98));
            Assert.That(Journal().First()["before"].Compact(), Is.EqualTo("{\"tags\":[\"Old\",\"Keep\"]}"));
        }

        [Test]
        public void Delete_LastValueOfAGame_LeavesNull()
        {
            var id = FakePlaynite.Id(playnite.Series, "Halo");
            var game = playnite.Game("Halo", g => g.SeriesIds = new List<Guid> { id });

            Delete(new JObject { ["field"] = "series", ["names"] = new JArray("Halo"), ["remove_from_games"] = true });

            Assert.That(game.SeriesIds, Is.Null);
            Assert.That(playnite.Series.Count, Is.EqualTo(0));
        }

        [Test]
        public void AmbiguousNames_AreRefused_AndIdsNameThemExactly()
        {
            var ids = FakePlaynite.Ids(playnite.Genres, "RPG", "Rpg", "Action", "Action ");
            var tool = new DeleteValuesTool(playnite.Api, gate);

            Assert.That(Message(tool, new JObject { ["field"] = "genres", ["names"] = new JArray("rpg") }),
                Does.StartWith("Several genres match 'rpg'").And.Contains(ids[0].ToString()).And.Contains(ids[1].ToString()));
            Assert.That(Message(tool, new JObject { ["field"] = "genres", ["names"] = new JArray("action") }),
                Does.StartWith("Several genres match 'action'"));
            Assert.That(playnite.Genres.Count, Is.EqualTo(4));

            // Arguments are trimmed, so "Action " is named by its id; "Action" itself is an exact match.
            Merge(new JObject { ["field"] = "genres", ["names"] = new JArray(ids[3].ToString()), ["into"] = "Action" });
            Assert.That(playnite.Genres.Select(g => g.Name), Is.EquivalentTo(new[] { "RPG", "Rpg", "Action" }));
            Delete(new JObject { ["field"] = "genres", ["names"] = new JArray("Rpg") });
            Assert.That(playnite.Genres.Select(g => g.Name), Is.EquivalentTo(new[] { "RPG", "Action" }));
        }

        [Test]
        public void AFailedRename_LeavesTheOldName()
        {
            FakePlaynite.Ids(playnite.Tags, "Old");
            playnite.Tags.FailUpdate = _ => true;
            Assert.Throws<System.IO.IOException>(() => Rename(new JObject { ["field"] = "tags", ["name"] = "Old", ["new_name"] = "New" }));
            Assert.That(playnite.Tags.Single().Name, Is.EqualTo("Old"));
            Assert.That(Journal(), Is.Empty);
        }

        [Test]
        public void AValueThatFailsToDelete_IsKept_AndTheRestGoOn()
        {
            var ids = FakePlaynite.Ids(playnite.Tags, "A", "B", "C");
            playnite.Tags.FailRemove = t => t.Name == "A";

            var result = Delete(new JObject { ["field"] = "tags", ["unused"] = true });

            Assert.That(result["deleted"].Strings(), Is.EquivalentTo(new[] { "B", "C" }));
            Assert.That(result["kept"].Strings(), Is.EqualTo(new[] { "A" }));
            Assert.That((string)result["failed"].Single()["value"], Is.EqualTo("A"));
            Assert.That(gate.Budget.Remaining, Is.EqualTo(98));
            Assert.That(Journal().Count, Is.EqualTo(2));
        }

        [Test]
        public void ValueTools_AreWriteTools_WithTheFieldEnum()
        {
            foreach (var tool in new IMcpTool[] { new RenameValueTool(playnite.Api), new MergeValuesTool(playnite.Api), new DeleteValuesTool(playnite.Api) })
            {
                Assert.That(tool, Is.InstanceOf<IMcpWriteTool>().And.Not.InstanceOf<IMcpGameControlTool>());
                Assert.That(tool.InputSchema["properties"]["field"]["enum"].Strings(), Is.EqualTo(ValueKind.Keys));
                Assert.That(ValueKind.Keys, Does.Not.Contain("platforms").And.Not.Contain("completion_statuses"));
            }
        }
    }
}
