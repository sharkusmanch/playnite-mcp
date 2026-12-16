using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using NSubstitute;
using NUnit.Framework;
using Playnite.SDK;
using Playnite.SDK.Models;
using PlayniteMcp.Mcp;
using PlayniteMcp.Tools;

namespace PlayniteMcp.Tests
{
    public class ViewToolTests
    {
        private FakePlaynite playnite;
        private IMainViewAPI view;
        private Game shownA;
        private Game shownB;
        private Game filteredOut;
        private List<Thread> threads;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            view = playnite.Api.MainView;
            shownA = playnite.Game("Alpha");
            shownB = playnite.Game("Beta");
            filteredOut = playnite.Game("Gamma");
            view.FilteredGames.Returns(_ => new List<Game> { shownA, shownB });

            threads = new List<Thread>();
            view.When(v => v.ApplyFilterPreset(Arg.Any<FilterPreset>())).Do(_ => threads.Add(Thread.CurrentThread));
            view.When(v => v.SelectGames(Arg.Any<IEnumerable<Guid>>())).Do(_ => threads.Add(Thread.CurrentThread));
            view.When(v => v.SelectGame(Arg.Any<Guid>())).Do(_ => threads.Add(Thread.CurrentThread));
            view.When(v => v.SwitchToLibraryView()).Do(_ => threads.Add(Thread.CurrentThread));
        }

        [TearDown]
        public void TearDown() => playnite.Dispose();

        private static string Message(IMcpTool tool, string args) => Assert.Throws<McpToolException>(() => tool.Run(args)).Message;

        private void Fullscreen() => playnite.Api.ApplicationInfo.Mode.Returns(ApplicationMode.Fullscreen);

        private static WriteGate Closed()
        {
            var gate = new WriteGate(new ChangeBudget(10), null);
            gate.Close();
            return gate;
        }

        [Test]
        public void ViewTools_AreWriteTools()
        {
            Assert.That(new ApplyFilterPresetTool(playnite.Api), Is.InstanceOf<IMcpWriteTool>());
            Assert.That(new SelectGamesTool(playnite.Api), Is.InstanceOf<IMcpWriteTool>());
        }

        // ---- apply_filter_preset ----

        [Test]
        public void Apply_ShowsThePreset_AndReportsThePreviousOne()
        {
            var old = playnite.Preset("Old");
            var wanted = playnite.Preset("Backlog");
            playnite.ActivePreset = old.Id;

            var result = new ApplyFilterPresetTool(playnite.Api).Run("{'preset':'backlog'}");

            Assert.That(result.Compact(), Is.EqualTo(
                $"{{\"applied\":{{\"id\":\"{wanted.Id}\",\"name\":\"Backlog\"}},\"previous\":{{\"id\":\"{old.Id}\",\"name\":\"Old\"}},\"games_shown\":2}}"));
            Assert.That(playnite.ActivePreset, Is.EqualTo(wanted.Id));
            view.Received(1).ApplyFilterPreset(wanted);
            view.DidNotReceive().ApplyFilterPreset((FilterPreset)null);
            view.Received(1).SwitchToLibraryView();
            Assert.That(threads, Has.Count.EqualTo(2).And.All.SameAs(UiThread.Dispatcher.Thread));
        }

        [Test]
        public void Apply_TheActivePreset_UnselectsItFirst_SoPlayniteAppliesItAgain()
        {
            // Playnite returns early when the preset object is already the active one, which would leave an edit unseen.
            var preset = playnite.Preset("Mine", s => s.Favorite = true);
            playnite.ActivePreset = preset.Id;
            var saved = new SaveFilterPresetTool(playnite.Api).Run("{'preset':'Mine','filter':{'favorite':false}}");
            Assert.That((string)saved["note"], Does.Contain("apply_filter_preset"));

            var result = new ApplyFilterPresetTool(playnite.Api).Run("{'preset':'" + preset.Id + "'}");

            Assert.That((bool)result["reapplied"], Is.True);
            Assert.That((string)result["previous"]["name"], Is.EqualTo("Mine"));
            Received.InOrder(() =>
            {
                view.ApplyFilterPreset((FilterPreset)null);
                view.ApplyFilterPreset(preset);
            });
            Assert.That(playnite.ActivePreset, Is.EqualTo(preset.Id));
            Assert.That(threads, Has.All.SameAs(UiThread.Dispatcher.Thread));
        }

        [Test]
        public void Apply_NoPreviousPreset_OrADeletedOne()
        {
            var preset = playnite.Preset("Mine");
            Assert.That(new ApplyFilterPresetTool(playnite.Api).Run("{'preset':'Mine'}")["previous"], Is.Null);

            var gone = Guid.NewGuid();
            playnite.ActivePreset = gone;
            Assert.That(new ApplyFilterPresetTool(playnite.Api).Run("{'preset':'Mine'}")["previous"].Compact(), Is.EqualTo($"{{\"id\":\"{gone}\"}}"));
            view.Received(2).ApplyFilterPreset(preset);
        }

        [Test]
        public void Apply_UnknownPreset_OrClosedGate_ChangesNothing()
        {
            playnite.Preset("Mine");
            Assert.That(Message(new ApplyFilterPresetTool(playnite.Api), "{'preset':'Nope'}"), Is.EqualTo("No filter preset is named 'Nope'. Presets: 'Mine'."));
            Assert.That(Message(new ApplyFilterPresetTool(playnite.Api), "{'preset':'" + Guid.Empty + "'}"), Does.StartWith("No filter preset has the id"));
            Assert.That(Message(new ApplyFilterPresetTool(playnite.Api), "{}"), Is.EqualTo("'preset' is required."));
            Assert.That(Message(new ApplyFilterPresetTool(playnite.Api, Closed()), "{'preset':'Mine'}"), Is.EqualTo(WriteTool.GateClosedMessage));
            view.DidNotReceive().ApplyFilterPreset(Arg.Any<FilterPreset>());
            view.DidNotReceive().ApplyFilterPreset(Arg.Any<Guid>());
            view.DidNotReceive().SwitchToLibraryView();
        }

        [Test]
        public void Apply_InFullscreen_DoesNotSwitchViews()
        {
            // Playnite's fullscreen API throws NotSupportedInFullscreenException from SwitchToLibraryView.
            Fullscreen();
            view.When(v => v.SwitchToLibraryView()).Do(_ => throw new InvalidOperationException("not in fullscreen"));
            var preset = playnite.Preset("Mine");
            var result = new ApplyFilterPresetTool(playnite.Api).Run("{'preset':'Mine'}");
            Assert.That(result["warning"], Is.Null);
            view.Received(1).ApplyFilterPreset(preset);
            view.DidNotReceive().SwitchToLibraryView();
        }

        [Test]
        public void Apply_SwitchFailing_IsAWarning()
        {
            view.When(v => v.SwitchToLibraryView()).Do(_ => throw new InvalidOperationException("busy"));
            playnite.Preset("Mine");
            var result = new ApplyFilterPresetTool(playnite.Api).Run("{'preset':'Mine'}");
            Assert.That((string)result["warning"], Is.EqualTo("Could not switch to the library view: busy"));
        }

        // ---- select_games ----

        private static string Ids(params object[] ids) => "{'ids':[" + string.Join(",", ids.Select(i => $"'{(i is Game g ? g.Id.ToString() : i)}'")) + "]}";

        private static IEnumerable<Guid> Exactly(params Game[] games) =>
            Arg.Is<IEnumerable<Guid>>(ids => ids.SequenceEqual(games.Select(g => g.Id)));

        [Test]
        public void Select_SelectsTheShownGames_AndReportsTheOthers()
        {
            var result = new SelectGamesTool(playnite.Api).Run(Ids(shownA, filteredOut, "nope", shownB, shownA));

            Assert.That(result.Compact(), Is.EqualTo(
                $"{{\"selected\":2,\"not_shown\":[{{\"id\":\"{filteredOut.Id}\",\"name\":\"Gamma\",\"reason\":\"filtered\"}}],\"not_found\":[\"nope\"]}}"));
            Received.InOrder(() =>
            {
                view.SwitchToLibraryView();
                view.SelectGames(Exactly(shownA, shownB));
            });
            Assert.That(threads, Has.Count.EqualTo(2).And.All.SameAs(UiThread.Dispatcher.Thread));
        }

        [Test]
        public void Select_OnlyFilteredOutGames_KeepsTheSelection()
        {
            var result = new SelectGamesTool(playnite.Api).Run(Ids(filteredOut));
            Assert.That((int)result["selected"], Is.EqualTo(0));
            Assert.That(result["not_shown"][0]["name"].ToString(), Is.EqualTo("Gamma"));
            view.DidNotReceive().SelectGames(Arg.Any<IEnumerable<Guid>>());
        }

        [Test]
        public void Select_WhenPlayniteDoesNotListTheFilteredGames_SelectsAll()
        {
            view.FilteredGames.Returns((List<Game>)null);
            var result = new SelectGamesTool(playnite.Api).Run(Ids(shownA, filteredOut));
            Assert.That(result.Compact(), Is.EqualTo("{\"selected\":2}"));
            view.Received(1).SelectGames(Exactly(shownA, filteredOut));
        }

        [Test]
        public void Select_InFullscreen_SelectsTheFirstShownGame()
        {
            // Playnite's fullscreen API throws from SelectGames and SwitchToLibraryView; SelectGame works.
            Fullscreen();
            var result = new SelectGamesTool(playnite.Api).Run(Ids(filteredOut, shownB, shownA));
            Assert.That(result.Compact(), Is.EqualTo(
                $"{{\"selected\":1,\"mode\":\"fullscreen\",\"note\":\"Fullscreen mode selects one game; selected 'Beta'.\",\"not_shown\":[{{\"id\":\"{filteredOut.Id}\",\"name\":\"Gamma\",\"reason\":\"filtered\"}}]}}"));
            view.Received(1).SelectGame(shownB.Id);
            view.DidNotReceive().SelectGames(Arg.Any<IEnumerable<Guid>>());
            view.DidNotReceive().SwitchToLibraryView();
            Assert.That(threads, Has.Count.EqualTo(1).And.All.SameAs(UiThread.Dispatcher.Thread));
        }

        [Test]
        public void Select_UnknownIds_ClosedGate_OrTooMany_SelectNothing()
        {
            Assert.That(Message(new SelectGamesTool(playnite.Api), Ids("nope", Guid.Empty)), Is.EqualTo($"No game has the id(s) nope, {Guid.Empty}. Nothing was selected."));
            Assert.That(Message(new SelectGamesTool(playnite.Api, Closed()), Ids(shownA)), Is.EqualTo(WriteTool.GateClosedMessage));
            Assert.That(Message(new SelectGamesTool(playnite.Api), Ids(Enumerable.Range(0, 51).Select(_ => (object)shownA).ToArray())), Is.EqualTo("At most 50 games per call."));
            Assert.That(Message(new SelectGamesTool(playnite.Api), "{}"), Is.EqualTo("'ids' is required."));
            view.DidNotReceive().SelectGames(Arg.Any<IEnumerable<Guid>>());
            view.DidNotReceive().SelectGame(Arg.Any<Guid>());
            view.DidNotReceive().SwitchToLibraryView();
        }
        // ---- review fixes ----

        [Test]
        public void Select_HiddenGames_AreReportedAsHidden()
        {
            var secret = playnite.Game("Secret", g => g.Hidden = true);
            var result = new SelectGamesTool(playnite.Api).Run(Ids(shownA, secret));
            Assert.That((string)result["not_shown"][0]["reason"], Is.EqualTo("hidden"));
        }

        [Test]
        public void Select_WithoutPlaynitesList_KeepsToTheHiddenStateOfTheView()
        {
            var secret = playnite.Game("Secret", g => g.Hidden = true);
            view.FilteredGames.Returns((List<Game>)null);
            view.GetCurrentFilterSettings().Returns(new FilterPresetSettings { Hidden = false });
            Fullscreen();
            var result = new SelectGamesTool(playnite.Api).Run(Ids(secret, shownA));
            view.Received(1).SelectGame(shownA.Id);
            Assert.That((string)result["not_shown"][0]["reason"], Is.EqualTo("hidden"));
        }

        [Test]
        public void Apply_ReturnsAndJournalsTheUsersOwnFilter_AndCountsOneChange()
        {
            var backlog = FakePlaynite.Id(playnite.Tags, "Backlog");
            playnite.Preset("Target");
            view.GetCurrentFilterSettings().Returns(new FilterPresetSettings { Tag = new IdItemFilterItemProperties(new List<Guid> { backlog }), Favorite = true });
            using (var dir = new TempDir())
            {
                var journal = System.IO.Path.Combine(dir.Path, "changes.jsonl");
                var gate = new WriteGate(new ChangeBudget(5), journal);
                var result = new ApplyFilterPresetTool(playnite.Api, gate).Run("{'preset':'Target'}");
                Assert.That(result["previous_filter"].ToString(Newtonsoft.Json.Formatting.None), Is.EqualTo("{\"favorite\":true,\"tags\":[\"Backlog\"]}"));
                var entry = Json.Parse(System.IO.File.ReadAllLines(journal).Single());
                Assert.That((bool)entry["previous_filter"]["favorite"], Is.True);
                Assert.That(gate.Budget.Remaining, Is.EqualTo(4));

                var spent = new WriteGate(new ChangeBudget(1), null);
                spent.Budget.Record(1);
                Assert.That(Message(new ApplyFilterPresetTool(playnite.Api, spent), "{'preset':'Target'}"), Does.StartWith("No more changes are allowed"));
            }
        }

        [Test]
        public void Apply_PlayniteThrowing_IsAWarningThatTheViewMayHaveChanged()
        {
            var target = playnite.Preset("Target");
            view.When(v => v.ApplyFilterPreset(target)).Do(_ => throw new InvalidOperationException("handler failed"));
            var result = new ApplyFilterPresetTool(playnite.Api).Run("{'preset':'Target'}");
            Assert.That((string)result["warning"], Does.Contain("may be partly changed").And.Contain("handler failed"));
        }
    }

    public class SettingsWindowGuardTests
    {
        private FakePlaynite playnite;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            PlayniteWindows.SettingsOpenOverride = () => true;
        }

        [TearDown]
        public void TearDown()
        {
            PlayniteWindows.SettingsOpenOverride = null;
            playnite.Dispose();
        }

        [Test]
        public void ExclusionChanges_WaitForTheSettingsWindowToClose()
        {
            var steam = Guid.NewGuid();
            var existing = new Playnite.ImportExclusionItem("1", "One", steam, "Steam");
            playnite.ImportExclusions.Add(existing);
            var game = playnite.Game("Two", g => { g.PluginId = steam; g.GameId = "2"; });

            string Message(IMcpTool tool, string args) => Assert.Throws<McpToolException>(() => tool.Run(args)).Message;
            Assert.That(Message(new RemoveImportExclusionsTool(playnite.Api), "{'ids':['" + existing.Id + "']}"), Is.EqualTo(PlayniteWindows.SettingsOpenMessage));
            Assert.That(Message(new AddImportExclusionsTool(playnite.Api), "{'items':[{'game_id':'3','library':'Steam (id " + steam + ")'}]}"), Is.EqualTo(PlayniteWindows.SettingsOpenMessage));
            Assert.That(Message(new RemoveGamesTool(playnite.Api), "{'ids':['" + game.Id + "'],'exclude_from_import':true}"), Is.EqualTo(PlayniteWindows.SettingsOpenMessage));
            Assert.That(playnite.ImportExclusions.Count, Is.EqualTo(1));
            Assert.That(playnite.Games.Count, Is.EqualTo(1));

            // Removing games without touching exclusions is not affected.
            new RemoveGamesTool(playnite.Api).Run("{'ids':['" + game.Id + "'],'exclude_from_import':false}");
            Assert.That(playnite.Games.Count, Is.EqualTo(0));
        }
    }

    public class GetSelectedGamesToolTests
    {
        private FakePlaynite playnite;

        [SetUp]
        public void SetUp() => playnite = new FakePlaynite();

        [TearDown]
        public void TearDown() => playnite.Dispose();

        [Test]
        public void ListsTheSelectedGames_WithSearchFields()
        {
            var a = playnite.Game("Alpha", g => { g.IsInstalled = true; g.Playtime = 7200; });
            var b = playnite.Game("Beta");
            playnite.Api.MainView.SelectedGames.Returns(new List<Game> { a, b });

            var result = new GetSelectedGamesTool(playnite.Api).Run();
            Assert.That((string)result["mode"], Is.EqualTo("desktop"));
            Assert.That((int)result["count"], Is.EqualTo(2));
            Assert.That(result["games"][0].Compact(), Is.EqualTo(Json.Parse("{'id':'" + a.Id + "','name':'Alpha','installed':true,'playtime_h':2.0}").Compact()));
            Assert.That(result["note"], Is.Null);
        }

        [Test]
        public void NothingSelected_SaysSo()
        {
            playnite.Api.MainView.SelectedGames.Returns((IEnumerable<Game>)null);
            var result = new GetSelectedGamesTool(playnite.Api).Run();
            Assert.That((int)result["count"], Is.EqualTo(0));
            Assert.That((string)result["note"], Is.EqualTo("No game is selected in Playnite."));
        }

        [Test]
        public void LongSelections_AreCut()
        {
            var games = Enumerable.Range(0, GetSelectedGamesTool.MaxListed + 3).Select(i => playnite.Game("G" + i)).ToList();
            playnite.Api.MainView.SelectedGames.Returns(games);
            var result = new GetSelectedGamesTool(playnite.Api).Run();
            Assert.That(result["games"].Count(), Is.EqualTo(GetSelectedGamesTool.MaxListed));
            Assert.That((int)result["count"], Is.EqualTo(GetSelectedGamesTool.MaxListed + 3));
            Assert.That((string)result["note"], Does.StartWith("Only the first 50"));
        }
    }
}