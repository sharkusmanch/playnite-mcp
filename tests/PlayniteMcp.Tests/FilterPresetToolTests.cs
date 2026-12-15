using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NUnit.Framework;
using Playnite.SDK.Models;
using PlayniteMcp.Mcp;
using PlayniteMcp.Tools;

namespace PlayniteMcp.Tests
{
    public class FilterPresetToolTests
    {
        private FakePlaynite playnite;
        private Guid rpg;
        private Guid backlog;
        private Game witcher;
        private Game hades;
        private Game secret;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            rpg = FakePlaynite.Id(playnite.Genres, "RPG");
            FakePlaynite.Id(playnite.Genres, "Roguelike");
            backlog = FakePlaynite.Id(playnite.Tags, "Backlog");
            FakePlaynite.Id(playnite.Tags, "Done");
            witcher = playnite.Game("The Witcher 3", g => { g.GenreIds = new List<Guid> { rpg }; g.TagIds = new List<Guid> { backlog }; g.IsInstalled = true; });
            hades = playnite.Game("Hades", g => g.Favorite = true);
            secret = playnite.Game("Secret", g => { g.Hidden = true; g.TagIds = new List<Guid> { backlog }; });
        }

        [TearDown]
        public void TearDown() => playnite.Dispose();

        private static string Message(IMcpTool tool, string args) => Assert.Throws<McpToolException>(() => tool.Run(args)).Message;

        private JObject List(string args = "{}") => new ListFilterPresetsTool(playnite.Api).Run(args);

        // ---- list_filter_presets ----

        [Test]
        public void List_ShowsPresetsReadably_InPlayniteOrder_WithCountsFromPlaynite()
        {
            var deleted = Guid.NewGuid();
            var b = playnite.Preset("Backlog", s =>
            {
                s.Tag = new IdItemFilterItemProperties(new List<Guid> { backlog, Guid.Empty, deleted });
                s.IsUnInstalled = true;
                s.UseAndFilteringStyle = true;
                s.PlayTime = new EnumFilterItemProperties(new List<int> { 0, 2 });
                s.UserScore = new EnumFilterItemProperties(new List<int> { 9, 10 });
                s.ReleaseYear = new StringFilterItemProperties(new List<string> { "2015", "{}" });
            });
            b.SortingOrder = SortOrder.LastActivity;
            b.SortingOrderDirection = SortOrderDirection.Descending;
            b.GroupingOrder = GroupableField.CompletionStatus;
            var a = playnite.Preset("A RPGs", s => s.Genre = new IdItemFilterItemProperties("rp"));
            playnite.ActivePreset = a.Id;

            var result = List();
            var presets = (JArray)result["presets"];
            Assert.That(presets.Select(p => (string)p["name"]), Is.EqualTo(new[] { "A RPGs", "Backlog" }));
            Assert.That((bool)presets[0]["active"], Is.True);
            Assert.That(presets[1]["active"], Is.Null);
            Assert.That((int)presets[0]["games"], Is.EqualTo(1));
            Assert.That(presets[0]["filter"].ToString(Newtonsoft.Json.Formatting.None), Is.EqualTo("{\"genres\":{\"text\":\"rp\"}}"));

            var filter = (JObject)presets[1]["filter"];
            Assert.That(filter["tags"].Strings(), Is.EqualTo(new[] { "Backlog", "(none)", $"(unknown {deleted})" }));
            Assert.That((bool)filter["installed"], Is.False);
            Assert.That((bool)filter["match_all"], Is.True);
            Assert.That(filter["playtime"].Strings(), Is.EqualTo(new[] { "not_played", "1-10h" }));
            Assert.That(filter["user_score"].Strings(), Is.EqualTo(new[] { "90-100", "none" }));
            Assert.That(filter["release_years"].Strings(), Is.EqualTo(new[] { "2015", "(none)" }));
            Assert.That(presets[1]["sort"].ToString(Newtonsoft.Json.Formatting.None), Is.EqualTo("{\"by\":\"last_activity\",\"direction\":\"descending\"}"));
            Assert.That((string)presets[1]["group"], Is.EqualTo("completion_status"));
        }

        [Test]
        public void List_OnePreset_AndWithoutCounts()
        {
            playnite.Preset("One");
            var two = playnite.Preset("Two");
            var result = List("{'preset':'two','count_games':false}");
            Assert.That(result["presets"].Single()["id"].ToString(), Is.EqualTo(two.Id.ToString()));
            Assert.That(result["presets"][0]["games"], Is.Null);
            Assert.That(Message(new ListFilterPresetsTool(playnite.Api), "{'preset':'Three'}"), Is.EqualTo("No filter preset is named 'Three'. Presets: 'One', 'Two'."));
        }

        // ---- save_filter_preset ----

        [Test]
        public void Save_CreatesAPreset_AndJournalsIt()
        {
            using (var dir = new TempDir())
            {
                var journal = Path.Combine(dir.Path, "changes.jsonl");
                var gate = new WriteGate(new ChangeBudget(10), journal);
                var result = new SaveFilterPresetTool(playnite.Api, gate).Run(
                    "{'name':'Unplayed RPGs','filter':{'genres':['rpg'],'playtime':['not_played'],'installed':true},'sort':{'by':'release_date','direction':'descending'},'group':'platform'}");

                var preset = playnite.FilterPresets.Single();
                Assert.That(preset.Name, Is.EqualTo("Unplayed RPGs"));
                Assert.That(preset.Settings.Genre.Ids, Is.EqualTo(new[] { rpg }));
                Assert.That(preset.Settings.PlayTime.Values, Is.EqualTo(new[] { 0 }));
                Assert.That(preset.Settings.IsInstalled && !preset.Settings.IsUnInstalled, Is.True);
                Assert.That(preset.SortingOrder, Is.EqualTo(SortOrder.ReleaseDate));
                Assert.That(preset.SortingOrderDirection, Is.EqualTo(SortOrderDirection.Descending));
                Assert.That(preset.GroupingOrder, Is.EqualTo(GroupableField.Platform));
                Assert.That((string)result["created"]["id"], Is.EqualTo(preset.Id.ToString()));
                Assert.That((int)result["games"], Is.EqualTo(1));
                Assert.That(result["created"]["filter"]["genres"].Strings(), Is.EqualTo(new[] { "RPG" }));
                Assert.That((string)result["created"]["group"], Is.EqualTo("platform"));

                var entry = Json.Parse(File.ReadAllLines(journal).Single());
                Assert.That((bool)entry["created"], Is.True);
                Assert.That((string)entry["after"]["name"], Is.EqualTo("Unplayed RPGs"));
                Assert.That(gate.Budget.Remaining, Is.EqualTo(9));
            }
        }

        [Test]
        public void Save_ChangesOnlyTheGivenConditions()
        {
            var preset = playnite.Preset("Mine", s =>
            {
                s.Tag = new IdItemFilterItemProperties(new List<Guid> { backlog });
                s.Favorite = true;
                s.Name = "witch";
            });

            using (var dir = new TempDir())
            {
                var journal = Path.Combine(dir.Path, "changes.jsonl");
                new SaveFilterPresetTool(playnite.Api, new WriteGate(new ChangeBudget(0), journal)).Run(
                    "{'preset':'mine','name':'Renamed','filter':{'tags':['Done','(none)'],'favorite':null,'hidden':true}}");

                Assert.That(playnite.FilterPresets.Single(), Is.SameAs(preset), "Playnite copies the saved copy onto its own preset object");
                Assert.That(preset.Name, Is.EqualTo("Renamed"));
                Assert.That(preset.Settings.Tag.Ids, Is.EqualTo(new[] { FakePlaynite.Id(playnite.Tags, "Done"), Guid.Empty }));
                Assert.That(preset.Settings.Favorite, Is.False);
                Assert.That(preset.Settings.Hidden, Is.True);
                Assert.That(preset.Settings.Name, Is.EqualTo("witch"));
                Assert.That(playnite.FilterPresets.Updates.Select(u => u.Item), Is.EqualTo(new[] { preset }));

                var entry = Json.Parse(File.ReadAllLines(journal).Single());
                Assert.That((string)entry["before"]["name"], Is.EqualTo("Mine"));
                Assert.That((bool)entry["before"]["filter"]["favorite"], Is.True);
                Assert.That((string)entry["after"]["name"], Is.EqualTo("Renamed"));
                Assert.That(playnite.FilterPresets.Updates.Single().Thread, Is.SameAs(UiThread.Dispatcher.Thread));
            }
        }

        [Test]
        public void Save_ReplaceFilter_RemovesEverythingElse_AndNullSortClearsIt()
        {
            var preset = playnite.Preset("Mine", s => { s.Favorite = true; s.Name = "x"; });
            preset.SortingOrder = SortOrder.Name;
            preset.GroupingOrder = GroupableField.Genre;
            new SaveFilterPresetTool(playnite.Api).Run("{'preset':'Mine','filter':{'genres':{'text':'rogue'}},'replace_filter':true,'sort':null,'group':null}");
            Assert.That(preset.Settings.Favorite, Is.False);
            Assert.That(preset.Settings.Name, Is.Null);
            Assert.That(preset.Settings.Genre.Text, Is.EqualTo("rogue"));
            Assert.That(preset.SortingOrder, Is.Null);
            Assert.That(preset.GroupingOrder, Is.Null);
        }

        [Test]
        public void Save_ListedFilterPassedBack_KeepsTheSettings()
        {
            var deleted = Guid.NewGuid();
            var preset = playnite.Preset("Mine", s =>
            {
                s.Tag = new IdItemFilterItemProperties(new List<Guid> { backlog, deleted, Guid.Empty });
                s.Library = new IdItemFilterItemProperties(new List<Guid> { Guid.Empty });
                s.Added = new EnumFilterItemProperties(new List<int> { 2, 6 });
                s.ReleaseYear = new StringFilterItemProperties(new List<string> { "{}" });
                s.IsInstalled = true;
                s.UseAndFilteringStyle = true;
            });
            var before = JObject.FromObject(preset.Settings);
            var listed = (JObject)List()["presets"][0]["filter"];

            new SaveFilterPresetTool(playnite.Api).Run(new JObject { ["preset"] = "Mine", ["filter"] = listed, ["replace_filter"] = true }.ToString());
            Assert.That(JToken.DeepEquals(JObject.FromObject(preset.Settings), before), Is.True, JObject.FromObject(preset.Settings).ToString());
        }

        [TestCase("{'name':'X','filter':{'tags':['Nope']}}", "Unknown tag 'Nope'.")]
        [TestCase("{'name':'X','filter':{'tag':['Backlog']}}", "Unknown preset filter key(s): tag.")]
        [TestCase("{'name':'X','filter':{'playtime':['lots']}}", "'playtime' takes not_played, under_1h,")]
        [TestCase("{'name':'X','filter':{'release_years':['soon']}}", "'release_years' takes years like")]
        [TestCase("{'name':'X','filter':{'libraries':['Nowhere']}}", "Unknown library 'Nowhere'. Installed libraries: Playnite.")]
        [TestCase("{'name':'X','filter':{'genres':{'text':'a','ids':[]}}}", "'genres' as an object takes only 'text'.")]
        [TestCase("{'name':'X','filter':['Backlog']}", "'filter' must be an object.")]
        [TestCase("{'name':'X','sort':{'by':'fun'}}", "'sort.by' takes name, platforms,")]
        [TestCase("{'name':'X','group':'mood'}", "'group' takes none, platform,")]
        [TestCase("{'name':'  '}", "'name' must have 1 to 100 characters.")]
        [TestCase("{'filter':{'favorite':true}}", "'name' is required to create a preset")]
        [TestCase("{'name':'x','replace_filter':true}", "'replace_filter' needs 'filter'.")]
        [TestCase("{'preset':'Existing'}", "Nothing to change")]
        [TestCase("{'name':'existing'}", "Another filter preset is already named 'existing'.")]
        [TestCase("{'preset':'Missing','name':'x'}", "No filter preset is named 'Missing'.")]
        public void Save_BadInput_ChangesNothing(string args, string message)
        {
            var existing = playnite.Preset("Existing", s => s.Favorite = true);
            Assert.That(Message(new SaveFilterPresetTool(playnite.Api), args), Does.StartWith(message));
            Assert.That(playnite.FilterPresets.Single(), Is.SameAs(existing));
            Assert.That(existing.Settings.Favorite, Is.True);
            Assert.That(playnite.FilterPresets.Updates, Is.Empty);
        }

        [Test]
        public void Save_BadValueInAnUpdate_LeavesThePresetAsItWas()
        {
            var preset = playnite.Preset("Mine", s => s.Favorite = true);
            Message(new SaveFilterPresetTool(playnite.Api), "{'preset':'Mine','filter':{'favorite':false,'tags':['Nope']}}");
            Assert.That(preset.Settings.Favorite, Is.True);
        }

        [Test]
        public void Save_AndDelete_RespectTheGateAndTheLimit()
        {
            playnite.Preset("Mine");
            var closed = new WriteGate(new ChangeBudget(0), null);
            closed.Close();
            Assert.That(Message(new SaveFilterPresetTool(playnite.Api, closed), "{'name':'X'}"), Is.EqualTo(WriteTool.GateClosedMessage));
            Assert.That(Message(new DeleteFilterPresetsTool(playnite.Api, closed), "{'presets':['Mine']}"), Is.EqualTo(WriteTool.GateClosedMessage));

            var spent = new WriteGate(new ChangeBudget(1), null);
            spent.Budget.Record(1);
            Assert.That(Message(new SaveFilterPresetTool(playnite.Api, spent), "{'name':'X'}"), Does.StartWith("No more changes are allowed in the next hour"));
            Assert.That(Message(new DeleteFilterPresetsTool(playnite.Api, spent), "{'presets':['Mine']}"), Does.StartWith("This call would make 1 changes, but only 0"));
            Assert.That(playnite.FilterPresets.Count, Is.EqualTo(1));
        }

        [Test]
        public void PresetTools_AreWriteToolsExceptTheList()
        {
            Assert.That(new SaveFilterPresetTool(playnite.Api), Is.InstanceOf<IMcpWriteTool>());
            Assert.That(new DeleteFilterPresetsTool(playnite.Api), Is.InstanceOf<IMcpWriteTool>());
            Assert.That(new ListFilterPresetsTool(playnite.Api), Is.Not.InstanceOf<IMcpWriteTool>());
        }

        // ---- delete_filter_presets ----

        [Test]
        public void Delete_RemovesThePresets_AndKeepsThemInTheJournal()
        {
            var one = playnite.Preset("One", s => s.Favorite = true);
            var two = playnite.Preset("Two");
            var three = playnite.Preset("Three");
            playnite.ActivePreset = two.Id;
            using (var dir = new TempDir())
            {
                var journal = Path.Combine(dir.Path, "changes.jsonl");
                var result = new DeleteFilterPresetsTool(playnite.Api, new WriteGate(new ChangeBudget(0), journal)).Run(
                    "{'presets':['one','" + two.Id + "','One']}");

                Assert.That(playnite.FilterPresets.Single(), Is.SameAs(three));
                Assert.That(result["deleted"].Select(d => (string)d["name"]), Is.EqualTo(new[] { "One", "Two" }));
                Assert.That((bool)result["deleted"][0]["filter"]["favorite"], Is.True);
                Assert.That((bool)result["deleted"][1]["was_active"], Is.True);

                var entries = File.ReadAllLines(journal).Select(Json.Parse).ToList();
                Assert.That(entries.Select(e => (string)e["before"]["id"]), Is.EqualTo(new[] { one.Id.ToString(), two.Id.ToString() }));
                Assert.That(entries.Select(e => (string)e["call"]).Distinct().Count(), Is.EqualTo(1));
            }
        }

        [Test]
        public void Delete_AnUnknownName_DeletesNothing()
        {
            playnite.Preset("One");
            Assert.That(Message(new DeleteFilterPresetsTool(playnite.Api), "{'presets':['One','Nope']}"), Does.StartWith("No filter preset is named 'Nope'."));
            Assert.That(playnite.FilterPresets.Count, Is.EqualTo(1));
        }

        [Test]
        public void Delete_SameNameTwice_AsksForTheId()
        {
            playnite.Preset("Twin");
            playnite.Preset("twin");
            Assert.That(Message(new DeleteFilterPresetsTool(playnite.Api), "{'presets':['Twin']}"), Does.StartWith("Several filter presets are named 'Twin'"));
            Assert.That(playnite.FilterPresets.Count, Is.EqualTo(2));
        }

        [Test]
        public void Delete_TooMany_IsRefused()
        {
            var names = string.Join(",", Enumerable.Range(0, DeleteFilterPresetsTool.MaxPresets + 1).Select(i => $"'P{i}'"));
            Assert.That(Message(new DeleteFilterPresetsTool(playnite.Api), "{'presets':[" + names + "]}"), Is.EqualTo($"At most {DeleteFilterPresetsTool.MaxPresets} presets per call."));
        }

        // ---- 'preset' as a game filter ----

        [Test]
        public void Search_ByPreset_ReturnsWhatPlayniteMatches()
        {
            playnite.Preset("Backlog", s => s.Tag = new IdItemFilterItemProperties(new List<Guid> { backlog }));
            playnite.Preset("Hidden backlog", s => { s.Tag = new IdItemFilterItemProperties(new List<Guid> { backlog }); s.Hidden = true; });
            var search = new SearchGamesTool(playnite.Api);

            Assert.That(search.Run("{'preset':'backlog'}")["games"].Select(g => (string)g["name"]), Is.EqualTo(new[] { "The Witcher 3" }));
            Assert.That(search.Run("{'preset':'Hidden backlog'}")["games"].Select(g => (string)g["name"]), Is.EqualTo(new[] { "Secret" }),
                "a preset's own hidden setting applies");
            Assert.That((int)search.Run("{'preset':'Hidden backlog','hidden':false}")["total"], Is.EqualTo(0));
            Assert.That(Message(search, "{'preset':'Nope'}"), Does.StartWith("No filter preset is named 'Nope'."));
        }

        [Test]
        public void Write_ByPreset_UsesTheSelection()
        {
            playnite.Preset("Backlog", s => s.Tag = new IdItemFilterItemProperties(new List<Guid> { backlog }));
            var selection = (string)new SearchGamesTool(playnite.Api).Run("{'preset':'Backlog'}")["selection"];
            new SetFavoriteTool(playnite.Api).Run("{'filter':{'preset':'Backlog'},'selection':'" + selection + "','favorite':true}");
            Assert.That(witcher.Favorite, Is.True);
            Assert.That(secret.Favorite, Is.False);
        }
        // ---- review findings ----

        private Game WithTags(string name, params string[] tags) =>
            playnite.Game(name, g => g.TagIds = tags.Select(t => FakePlaynite.Id(playnite.Tags, t)).ToList());

        [Test]
        public void Preset_MatchAll_RequiresEveryValue_ThoughPlayniteDropsIt()
        {
            var both = WithTags("Both", "Backlog", "Done");
            WithTags("Only done", "Done");
            playnite.Preset("All", s => { s.Tag = new IdItemFilterItemProperties(FakePlaynite.Ids(playnite.Tags, "Backlog", "Done")); s.UseAndFilteringStyle = true; });
            playnite.Preset("Any", s => s.Tag = new IdItemFilterItemProperties(FakePlaynite.Ids(playnite.Tags, "Backlog", "Done")));
            playnite.Preset("All text", s => { s.Tag = new IdItemFilterItemProperties("back, don"); s.UseAndFilteringStyle = true; });

            var search = new SearchGamesTool(playnite.Api);
            Assert.That(search.Run("{'preset':'All'}")["games"].Select(g => (string)g["name"]), Is.EqualTo(new[] { "Both" }));
            Assert.That((int)search.Run("{'preset':'Any'}")["total"], Is.EqualTo(3));
            Assert.That(search.Run("{'preset':'All text'}")["games"].Select(g => (string)g["name"]), Is.EqualTo(new[] { "Both" }));
            var counts = List()["presets"].ToDictionary(p => (string)p["name"], p => (int)p["games"]);
            Assert.That(counts["All"], Is.EqualTo(1));
            Assert.That(counts["Any"], Is.EqualTo(3));
        }

        [Test]
        public void Preset_SingleValueFieldsUseAnyEvenWithMatchAll()
        {
            var steam = FakePlaynite.Id(playnite.Sources, "Steam");
            var gog = FakePlaynite.Id(playnite.Sources, "GOG");
            witcher.SourceId = steam;
            hades.SourceId = gog;
            playnite.Preset("Stores", s => { s.Source = new IdItemFilterItemProperties(new List<Guid> { steam, gog }); s.UseAndFilteringStyle = true; });
            Assert.That((int)new SearchGamesTool(playnite.Api).Run("{'preset':'Stores'}")["total"], Is.EqualTo(2));
        }

        [Test]
        public void Write_ByAPresetOfAllHiddenGames_IsRefused()
        {
            playnite.Preset("All hidden", s => s.Hidden = true);
            var selection = (string)new SearchGamesTool(playnite.Api).Run("{'preset':'All hidden'}")["selection"];
            Assert.That(Message(new SetFavoriteTool(playnite.Api), "{'filter':{'preset':'All hidden'},'selection':'" + selection + "','favorite':true}"),
                Does.StartWith("The filter matches every hidden game in the library."));
            Assert.That(secret.Favorite, Is.False);
        }

        [Test]
        public void Save_FailingSave_LeavesThePresetAndTheJournalAlone()
        {
            var preset = playnite.Preset("Mine", s => s.Favorite = true);
            playnite.FilterPresets.FailUpdate = _ => true;
            using (var dir = new TempDir())
            {
                var journal = Path.Combine(dir.Path, "changes.jsonl");
                var gate = new WriteGate(new ChangeBudget(5), journal);
                Assert.Throws<System.IO.IOException>(() => new SaveFilterPresetTool(playnite.Api, gate).Run("{'preset':'Mine','name':'New','filter':{'favorite':false}}"));
                Assert.That(preset.Name, Is.EqualTo("Mine"));
                Assert.That(preset.Settings.Favorite, Is.True);
                Assert.That(File.Exists(journal), Is.False);
                Assert.That(gate.Budget.Remaining, Is.EqualTo(5));
            }
        }

        [Test]
        public void Save_ErrorAfterTheSave_IsReportedAsSaved_AndJournaled()
        {
            var preset = playnite.Preset("Mine");
            playnite.FilterPresets.ThrowAfterChange = () => throw new InvalidOperationException("handler failed");
            using (var dir = new TempDir())
            {
                var journal = Path.Combine(dir.Path, "changes.jsonl");
                var result = new SaveFilterPresetTool(playnite.Api, new WriteGate(new ChangeBudget(0), journal)).Run("{'preset':'Mine','name':'New'}");
                Assert.That(preset.Name, Is.EqualTo("New"));
                Assert.That((string)result["warning"], Does.Contain("Do not repeat this call"));
                Assert.That(File.ReadAllLines(journal), Has.Length.EqualTo(1));
            }
        }

        [Test]
        public void Delete_Failing_KeepsThePreset_ButADeleteThatWentThroughIsJournaled()
        {
            var kept = playnite.Preset("Kept");
            playnite.Preset("Gone");
            playnite.FilterPresets.FailRemove = p => p == kept;
            using (var dir = new TempDir())
            {
                var journal = Path.Combine(dir.Path, "changes.jsonl");
                var result = new DeleteFilterPresetsTool(playnite.Api, new WriteGate(new ChangeBudget(0), journal)).Run("{'presets':['Kept','Gone']}");
                Assert.That(result["failed"].Select(f => (string)f["name"]), Is.EqualTo(new[] { "Kept" }));
                Assert.That(result["deleted"].Select(f => (string)f["name"]), Is.EqualTo(new[] { "Gone" }));
                Assert.That(File.ReadAllLines(journal), Has.Length.EqualTo(1));

                playnite.FilterPresets.FailRemove = _ => false;
                playnite.FilterPresets.ThrowAfterChange = () => throw new InvalidOperationException("handler failed");
                result = new DeleteFilterPresetsTool(playnite.Api, new WriteGate(new ChangeBudget(0), journal)).Run("{'presets':['Kept']}");
                Assert.That((string)result["deleted"][0]["warning"], Does.Contain("handler failed"));
                Assert.That(playnite.FilterPresets.Count, Is.EqualTo(0));
                Assert.That(File.ReadAllLines(journal), Has.Length.EqualTo(2));
            }
        }

        [Test]
        public void Delete_ThenRecreateFromTheDeletedRow_GivesTheSamePreset()
        {
            var preset = playnite.Preset("Mine", s => { s.Tag = new IdItemFilterItemProperties(new List<Guid> { backlog }); s.UseAndFilteringStyle = true; });
            preset.SortingOrder = SortOrder.Playtime;
            preset.SortingOrderDirection = SortOrderDirection.Descending;
            preset.GroupingOrder = GroupableField.Library;
            preset.ShowInFullscreeQuickSelection = true;
            var before = PresetFormat.Raw(preset);

            var row = (JObject)new DeleteFilterPresetsTool(playnite.Api).Run("{'presets':['Mine']}")["deleted"][0];
            new SaveFilterPresetTool(playnite.Api).Run(row.ToString());

            Assert.That(JToken.DeepEquals(PresetFormat.Raw(playnite.FilterPresets.Single()), before), Is.True, PresetFormat.Raw(playnite.FilterPresets.Single()).ToString());
            Assert.That(Message(new SaveFilterPresetTool(playnite.Api), row.ToString()), Does.StartWith("A filter preset with the id"));
        }

        [Test]
        public void SameNamedValues_AreListedWithTheirId_AndKeptExactly()
        {
            var lower = FakePlaynite.Id(playnite.Tags, "BACKLOG");
            playnite.Tags.Add(new Tag("backlog"));
            var other = playnite.Tags.Single(t => t.Name == "backlog").Id;
            var preset = playnite.Preset("Mine", s =>
            {
                s.Tag = new IdItemFilterItemProperties(new List<Guid> { other });
                s.UserScore = new EnumFilterItemProperties(new List<int> { 42 });
                s.Genre = new IdItemFilterItemProperties(new List<Guid> { rpg }) { Text = "ignored" };
            });

            var listed = (JObject)List()["presets"][0]["filter"];
            Assert.That(listed["tags"].Strings(), Is.EqualTo(new[] { $"backlog (id {other})" }));
            Assert.That(listed["user_score"].Strings(), Is.EqualTo(new[] { "(value 42)" }));
            Assert.That(listed["genres"].Strings(), Is.EqualTo(new[] { "RPG" }), "Playnite uses the ids when both are set");

            new SaveFilterPresetTool(playnite.Api).Run(new JObject { ["preset"] = "Mine", ["filter"] = listed }.ToString());
            Assert.That(preset.Settings.Tag.Ids, Is.EqualTo(new[] { other }));
            Assert.That(preset.Settings.UserScore.Values, Is.EqualTo(new[] { 42 }));
            Assert.That(lower, Is.Not.EqualTo(other));
        }

        [Test]
        public void ReleaseYears_AreStoredTheWayPlayniteComparesThem()
        {
            new SaveFilterPresetTool(playnite.Api).Run("{'name':'Y','filter':{'release_years':['02020','2020','(none)']}}");
            Assert.That(playnite.FilterPresets.Single().Settings.ReleaseYear.Values, Is.EqualTo(new[] { "2020", "{}" }));
        }

        [Test]
        public void LibraryTextFilter_IsRefused()
        {
            Assert.That(Message(new SaveFilterPresetTool(playnite.Api), "{'name':'X','filter':{'libraries':{'text':'steam'}}}"),
                Is.EqualTo("'libraries' takes add-on names, not {\"text\": ...}."));
            Assert.That(playnite.FilterPresets.Count, Is.EqualTo(0));
        }

        [Test]
        public void Libraries_RoundTripByName()
        {
            playnite.Game("Manual", g => g.PluginId = Guid.Empty);
            new SaveFilterPresetTool(playnite.Api).Run("{'name':'Mine','filter':{'libraries':['playnite']}}");
            Assert.That(playnite.FilterPresets.Single().Settings.Library.Ids, Is.EqualTo(new[] { Guid.Empty }));
            Assert.That(List()["presets"][0]["filter"]["libraries"].Strings(), Is.EqualTo(new[] { "Playnite" }));
        }
    }
}