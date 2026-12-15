using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NUnit.Framework;
using Playnite;
using Playnite.SDK;
using Playnite.SDK.Plugins;
using PlayniteMcp.Mcp;
using PlayniteMcp.Tools;

namespace PlayniteMcp.Tests
{
    /// <summary>An installed library add-on.</summary>
    public class FakeLibrary : LibraryPlugin
    {
        private readonly Guid id;
        private readonly string name;

        public FakeLibrary(IPlayniteAPI api, Guid id, string name) : base(api)
        {
            this.id = id;
            this.name = name;
        }

        public override Guid Id => id;
        public override string Name => name;
    }

    public class ImportExclusionToolTests
    {
        private static readonly Guid steam = Guid.Parse("cb91dfc9-b977-43bf-8e70-55f46e410fab");
        private static readonly Guid gog = Guid.Parse("aebe8b7c-6dc3-4a66-af31-e7375c6b5e9e");
        private static readonly Guid uninstalled = Guid.Parse("11111111-2222-3333-4444-555555555555");

        private FakePlaynite playnite;
        private TempDir dir;
        private WriteGate gate;
        private ImportExclusionItem portal;
        private ImportExclusionItem witcher;
        private ImportExclusionItem old;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            playnite.Api.Addons.Plugins.Returns(new List<Plugin> { new FakeLibrary(playnite.Api, steam, "Steam"), new FakeLibrary(playnite.Api, gog, "GOG") });
            portal = Exclude("400", "Portal", steam, "Steam");
            witcher = Exclude("1207664643", "The Witcher 3", gog, "GOG");
            old = Exclude("x-1", "Old Game", uninstalled, "Gone Store");
            Exclude("620", "Portal 2", steam, "Steam");
            playnite.ImportExclusions.ChangeThreads.Clear();
            dir = new TempDir();
            gate = new WriteGate(new ChangeBudget(100), Path.Combine(dir.Path, "changes.jsonl"));
        }

        [TearDown]
        public void TearDown()
        {
            playnite.Dispose();
            dir.Dispose();
        }

        private ImportExclusionItem Exclude(string gameId, string name, Guid library, string libraryName)
        {
            var item = new ImportExclusionItem(gameId, name, library, libraryName);
            playnite.ImportExclusions.Add(item);
            return item;
        }

        private static string Message(IMcpTool tool, string args) => Assert.Throws<McpToolException>(() => tool.Run(args)).Message;

        private List<JObject> Journal() => File.ReadAllLines(Path.Combine(dir.Path, "changes.jsonl")).Select(Json.Parse).ToList();

        private JObject Remove(params ImportExclusionItem[] items) =>
            new RemoveImportExclusionsTool(playnite.Api, gate).Run(new JObject { ["ids"] = new JArray(items.Select(i => i.Id.ToString())) }.ToString());

        // ---- list_import_exclusions ----

        [Test]
        public void List_SortsByLibraryAndName_AndPages()
        {
            var tool = new ListImportExclusionsTool(playnite.Api);
            var all = tool.Run();
            Assert.That((int)all["total"], Is.EqualTo(4));
            Assert.That(all["exclusions"].Select(e => (string)e["name"]), Is.EqualTo(new[] { "The Witcher 3", "Old Game", "Portal", "Portal 2" }), "GOG, Gone Store, Steam");
            Assert.That(all["exclusions"][2].Compact(), Is.EqualTo($"{{\"id\":\"{portal.Id}\",\"name\":\"Portal\",\"game_id\":\"400\",\"library\":\"Steam\"}}"));
            Assert.That(all["next_offset"], Is.Null);

            var page = tool.Run("{'limit':3}");
            Assert.That(page["exclusions"].Count(), Is.EqualTo(3));
            Assert.That((int)page["next_offset"], Is.EqualTo(3));
            Assert.That(tool.Run("{'offset':3}")["exclusions"].Select(e => (string)e["name"]), Is.EqualTo(new[] { "Portal 2" }));
        }

        [Test]
        public void List_FiltersByLibraryAndText()
        {
            var tool = new ListImportExclusionsTool(playnite.Api);
            var steamOnly = tool.Run("{'library':'steam','query':'portal'}");
            Assert.That(steamOnly["exclusions"].Select(e => (string)e["name"]), Is.EqualTo(new[] { "Portal", "Portal 2" }));
            Assert.That(tool.Run("{'query':'1207'}")["exclusions"].Select(e => (string)e["name"]), Is.EqualTo(new[] { "The Witcher 3" }), "store ids match too");
            Assert.That((int)tool.Run("{'library':'Gone Store'}")["total"], Is.EqualTo(1), "an add-on that is not installed keeps its stored name");
            Assert.That((int)tool.Run("{'library':'Epic'}")["total"], Is.EqualTo(0));
            Assert.That(new ListImportExclusionsTool(playnite.Api), Is.Not.InstanceOf<IMcpWriteTool>());
        }

        // ---- remove_import_exclusions ----

        [Test]
        public void Remove_RemovesOnTheUiThread_AndJournalsEachWhole()
        {
            var result = Remove(portal, witcher, portal);

            Assert.That(playnite.ImportExclusions.Select(e => e.Name), Is.EquivalentTo(new[] { "Old Game", "Portal 2" }));
            Assert.That(result["removed"].Select(r => (string)r["name"]), Is.EqualTo(new[] { "Portal", "The Witcher 3" }));
            Assert.That(result["failed"], Is.Null);
            Assert.That(playnite.ImportExclusions.ChangeThreads, Is.Not.Empty.And.All.SameAs(UiThread.Dispatcher.Thread));
            Assert.That(gate.Budget.Remaining, Is.EqualTo(98));

            var entries = Journal();
            Assert.That(entries.Select(e => (string)e["id"]), Is.EqualTo(new[] { portal.Id.ToString(), witcher.Id.ToString() }));
            Assert.That(entries.Select(e => (string)e["call"]).Distinct().Count(), Is.EqualTo(1));
            Assert.That(entries[0]["time"], Is.Not.Null);
            Assert.That((string)entries[0]["tool"], Is.EqualTo("remove_import_exclusions"));
            Assert.That((bool)entries[0]["removed"], Is.True);
            Assert.That(entries[0]["before"].Compact(), Is.EqualTo($"{{\"game_id\":\"400\",\"library\":\"Steam (id {steam})\",\"name\":\"Portal\"}}"));
        }

        [Test]
        public void Remove_ThenReAddFromTheJournal_GivesTheSameExclusions()
        {
            Remove(portal, old);
            var before = new JArray(Journal().Select(e => e["before"]));

            var result = new AddImportExclusionsTool(playnite.Api, gate).Run(new JObject { ["items"] = before }.ToString());

            Assert.That(result["added"].Select(r => (string)r["id"]), Is.EqualTo(new[] { portal.Id.ToString(), old.Id.ToString() }));
            foreach (var original in new[] { portal, old })
            {
                var back = playnite.ImportExclusions.Get(original.Id);
                Assert.That((back.GameId, back.Name, back.LibraryId, back.LibraryName),
                    Is.EqualTo((original.GameId, original.Name, original.LibraryId, original.LibraryName)));
                // What Playnite's library import checks.
                Assert.That(back.Id, Is.EqualTo(ImportExclusionItem.GetId(original.GameId, original.LibraryId)));
            }

            var added = Journal().Skip(2).ToList();
            Assert.That(added.Select(e => (bool)e["added"]), Is.EqualTo(new[] { true, true }));
            Assert.That(added[1]["after"].Compact(), Is.EqualTo(before[1].Compact()));
            Assert.That(gate.Budget.Remaining, Is.EqualTo(96));
        }

        [Test]
        public void Remove_UnknownIds_RemoveNothing()
        {
            var message = Message(new RemoveImportExclusionsTool(playnite.Api, gate), "{'ids':['" + portal.Id + "','nope','" + Guid.Empty + "']}");
            Assert.That(message, Is.EqualTo($"No import exclusion has the id(s) nope, {Guid.Empty} (see list_import_exclusions). Nothing was removed."));
            Assert.That(playnite.ImportExclusions.Count, Is.EqualTo(4));
            Assert.That(File.Exists(Path.Combine(dir.Path, "changes.jsonl")), Is.False);
        }

        [Test]
        public void Remove_RespectsTheGateTheLimitAndTheMaximum()
        {
            var closed = new WriteGate(new ChangeBudget(10), null);
            closed.Close();
            Assert.That(Message(new RemoveImportExclusionsTool(playnite.Api, closed), "{'ids':['" + portal.Id + "']}"), Is.EqualTo(WriteTool.GateClosedMessage));

            var spent = new WriteGate(new ChangeBudget(2), null);
            spent.Budget.Record(1);
            Assert.That(Message(new RemoveImportExclusionsTool(playnite.Api, spent), "{'ids':['" + portal.Id + "','" + witcher.Id + "']}"),
                Does.StartWith("This call would make 2 changes, but only 1 more changes are allowed in the next hour").And.EndWith("Nothing was removed."));

            var many = new JArray(Enumerable.Range(0, ExclusionFormat.MaxItems + 1).Select(_ => portal.Id.ToString()));
            Assert.That(Message(new RemoveImportExclusionsTool(playnite.Api, gate), new JObject { ["ids"] = many }.ToString()), Is.EqualTo("At most 50 exclusions per call."));
            Assert.That(playnite.ImportExclusions.Count, Is.EqualTo(4));
            Assert.That(playnite.ImportExclusions.ChangeThreads, Is.Empty);
        }

        [Test]
        public void Remove_Failing_KeepsIt_ButARemovalThatWentThroughIsJournaledWithAWarning()
        {
            playnite.ImportExclusions.FailRemove = e => e == portal;
            var result = Remove(portal, witcher);
            Assert.That((string)result["failed"][0]["name"], Is.EqualTo("Portal"));
            Assert.That((string)result["failed"][0]["error"], Is.EqualTo("Database locked"));
            Assert.That(result["removed"].Select(r => (string)r["name"]), Is.EqualTo(new[] { "The Witcher 3" }));
            Assert.That(Journal(), Has.Count.EqualTo(1));
            Assert.That(gate.Budget.Remaining, Is.EqualTo(99));

            playnite.ImportExclusions.FailRemove = _ => false;
            playnite.ImportExclusions.ThrowAfterChange = () => throw new InvalidOperationException("handler failed");
            result = Remove(portal);
            Assert.That((string)result["removed"][0]["warning"], Is.EqualTo("Removed, but Playnite reported an error afterwards: handler failed"));
            Assert.That(playnite.ImportExclusions.Get(portal.Id), Is.Null);
            Assert.That(Journal(), Has.Count.EqualTo(2));
            Assert.That(gate.Budget.Remaining, Is.EqualTo(98));
        }

        // ---- add_import_exclusions ----

        [Test]
        public void Add_ByLibraryName_TakesTheNameOfALibraryGame()
        {
            var game = playnite.Game("Half-Life", g => { g.PluginId = steam; g.GameId = "70"; });
            var result = new AddImportExclusionsTool(playnite.Api, gate).Run(
                "{'items':[{'game_id':'70','library':'steam'},{'game_id':'999','library':'GOG','name':'Mystery'},{'game_id':'400','library':'Steam'}]}");

            Assert.That(result["added"].Select(r => (string)r["name"]), Is.EqualTo(new[] { "Half-Life", "Mystery" }));
            Assert.That(result["already_excluded"].Select(r => (string)r["name"]), Is.EqualTo(new[] { "Portal" }));
            var added = playnite.ImportExclusions.Get(ImportExclusionItem.GetId("70", steam));
            Assert.That((added.Name, added.LibraryName), Is.EqualTo(("Half-Life", "Steam")));
            Assert.That(playnite.Games.Get(game.Id), Is.Not.Null, "the game itself stays");
            Assert.That(playnite.ImportExclusions.ChangeThreads, Has.Count.EqualTo(2).And.All.SameAs(UiThread.Dispatcher.Thread));
            Assert.That(gate.Budget.Remaining, Is.EqualTo(98));
            Assert.That(Journal().Select(e => (string)e["tool"]), Is.EqualTo(new[] { "add_import_exclusions", "add_import_exclusions" }));
        }

        [TestCase("{'items':[{'game_id':'1','library':'Epic'}]}", "Unknown library 'Epic'. Installed libraries: GOG, Steam.")]
        [TestCase("{'items':[{'game_id':'1','library':'Playnite'}]}", "Unknown library 'Playnite'. Installed libraries: GOG, Steam.")]
        [TestCase("{'items':[{'game_id':'1','library':'00000000-0000-0000-0000-000000000000'}]}", "Games added to Playnite by hand are never imported, so they cannot be excluded.")]
        [TestCase("{'items':[{'library':'Steam'}]}", "Each item needs 'game_id'.")]
        [TestCase("{'items':[{'game_id':'1'}]}", "Each item needs 'library'.")]
        [TestCase("{'items':[{'game_id':'1','library':'Steam','store':'x'}]}", "Unknown item key(s): store. Items take game_id, library and name.")]
        [TestCase("{'items':[]}", "'items' must be a non-empty array of {\"game_id\", \"library\", \"name\"} objects.")]
        [TestCase("{'items':['400']}", "'items' must be a non-empty array of {\"game_id\", \"library\", \"name\"} objects.")]
        public void Add_InvalidItems_AddNothing(string args, string expected)
        {
            var tool = new AddImportExclusionsTool(playnite.Api, gate);
            var good = "{'game_id':'5','library':'Steam'},";
            Assert.That(Message(tool, args.Replace("'items':[{", "'items':[" + good + "{")), Is.EqualTo(expected));
            Assert.That(playnite.ImportExclusions.Count, Is.EqualTo(4));
        }

        [Test]
        public void Add_RespectsTheGateAndTheLimit()
        {
            var closed = new WriteGate(new ChangeBudget(10), null);
            closed.Close();
            var args = "{'items':[{'game_id':'1','library':'Steam'},{'game_id':'2','library':'Steam'},{'game_id':'400','library':'Steam'}]}";
            Assert.That(Message(new AddImportExclusionsTool(playnite.Api, closed), args), Is.EqualTo(WriteTool.GateClosedMessage));

            var small = new WriteGate(new ChangeBudget(1), null);
            Assert.That(Message(new AddImportExclusionsTool(playnite.Api, small), args),
                Does.StartWith("This call would make 2 changes, but only 1 more").And.EndWith("Nothing was added."), "the one already excluded is not a change");
            Assert.That(playnite.ImportExclusions.Count, Is.EqualTo(4));
        }

        [Test]
        public void Add_Failing_IsReported_AndAnAddThatWentThroughIsJournaled()
        {
            playnite.ImportExclusions.FailAdd = e => e.GameId == "1";
            var result = new AddImportExclusionsTool(playnite.Api, gate).Run("{'items':[{'game_id':'1','library':'Steam'},{'game_id':'2','library':'Steam'}]}");
            Assert.That((string)result["failed"][0]["game_id"], Is.EqualTo("1"));
            Assert.That(result["added"].Select(r => (string)r["game_id"]), Is.EqualTo(new[] { "2" }));
            Assert.That(Journal(), Has.Count.EqualTo(1));

            playnite.ImportExclusions.FailAdd = _ => false;
            playnite.ImportExclusions.ThrowAfterChange = () => throw new InvalidOperationException("handler failed");
            result = new AddImportExclusionsTool(playnite.Api, gate).Run("{'items':[{'game_id':'1','library':'Steam'}]}");
            Assert.That((string)result["added"][0]["warning"], Does.Contain("handler failed"));
            Assert.That(Journal(), Has.Count.EqualTo(2));
            Assert.That(gate.Budget.Remaining, Is.EqualTo(98));
        }
    }
}
