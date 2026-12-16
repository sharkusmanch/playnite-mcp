using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using NSubstitute;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using PlayniteMcp.Mcp;
using PlayniteMcp.Tools;

namespace PlayniteMcp.Tests
{
    /// <summary>An extension with menu items, like the ones Playnite loads.</summary>
    public class MenuPlugin : GenericPlugin
    {
        private readonly Guid id;

        public MenuPlugin(IPlayniteAPI api, Guid? id = null) : base(api)
        {
            this.id = id ?? Guid.NewGuid();
        }

        public override Guid Id => id;

        public List<MainMenuItem> Main = new List<MainMenuItem>();
        public Func<GetGameMenuItemsArgs, IEnumerable<GameMenuItem>> GameItems = _ => Enumerable.Empty<GameMenuItem>();
        public Exception MainError;
        public List<GetGameMenuItemsArgs> GameRequests = new List<GetGameMenuItemsArgs>();

        public override IEnumerable<MainMenuItem> GetMainMenuItems(GetMainMenuItemsArgs args)
        {
            if (MainError != null)
            {
                throw MainError;
            }

            return Main;
        }

        public override IEnumerable<GameMenuItem> GetGameMenuItems(GetGameMenuItemsArgs args)
        {
            GameRequests.Add(args);
            return GameItems(args);
        }

        public List<SearchItem> Search = new List<SearchItem>();
        public List<TopPanelItem> TopPanel = new List<TopPanelItem>();
        public List<SidebarItem> Sidebar = new List<SidebarItem>();

        public override IEnumerable<SearchItem> GetSearchGlobalCommands() => Search;

        public override IEnumerable<TopPanelItem> GetTopPanelItems() => TopPanel;

        public override IEnumerable<SidebarItem> GetSidebarItems() => Sidebar;
    }

    public class ListExtensionActionsToolTests
    {
        private FakePlaynite playnite;
        private List<Plugin> plugins;
        private ListExtensionActionsTool tool;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            plugins = new List<Plugin>();
            playnite.Api.Addons.Plugins.Returns(_ => plugins);
            tool = new ListExtensionActionsTool(playnite.Api);
        }

        [TearDown]
        public void TearDown() => playnite.Dispose();

        /// <summary>A grouped menu list as flat items, each with its menu (null at the top level), label and action.</summary>
        private static List<JObject> Items(JToken groups) =>
            groups == null ? null : groups.SelectMany(g => g["items"].Select(i => new JObject { ["menu"] = g["menu"], ["label"] = i["label"], ["action"] = i["action"] })).ToList();

        private MenuPlugin Plugin()
        {
            var plugin = new MenuPlugin(playnite.Api);
            plugins.Add(plugin);
            return plugin;
        }

        [Test]
        public void MainMenu_ListsItemsWhereTheMenuShowsThem()
        {
            var plugin = Plugin();
            plugin.Main.Add(new MainMenuItem { Description = "Back up all games", MenuSection = "@Ludusavi", Action = _ => { } });
            plugin.Main.Add(new MainMenuItem { Description = "-", MenuSection = "@Ludusavi", Action = _ => { } });
            plugin.Main.Add(new MainMenuItem { Description = "In the main menu", MenuSection = "|Tools| Sub ", Action = _ => { } });
            plugin.Main.Add(new MainMenuItem { Description = "No section", Action = _ => { } });
            plugin.Main.Add(new MainMenuItem { Description = "Header only", MenuSection = "@Ludusavi" });

            var result = tool.Run();
            var items = Items(result["extensions"][0]["main_menu"]);
            Assert.That(items.Select(i => (string)i["menu"] + " > " + (string)i["label"]), Is.EqualTo(new[]
            {
                "Extensions | Ludusavi > Back up all games", "Tools | Sub > In the main menu", " > No section"
            }));
            Assert.That(items[2]["menu"].Type, Is.EqualTo(JTokenType.Null), "no section: the main menu's top level");
            Assert.That(items.Select(i => (string)i["action"]).Distinct().Count(), Is.EqualTo(3));
            Assert.That(result["extensions"][0]["game_menu"], Is.Null);
            Assert.That(plugin.GameRequests, Is.Empty, "no game menu without games");
        }

        [Test]
        public void GameMenu_AsksForTheGivenGames()
        {
            var a = playnite.Game("A");
            var b = playnite.Game("B");
            var plugin = Plugin();
            plugin.Main.Add(new MainMenuItem { Description = "Main", Action = _ => { } });
            plugin.GameItems = args => args.Games.Select(g => new GameMenuItem { Description = "Restore " + g.Name, MenuSection = "Saves|Restore", Action = _ => { } });

            var result = tool.Run($"{{'ids':['{a.Id}','{b.Id}','{a.Id}']}}");
            Assert.That(result["games"].ToObject<string[]>(), Is.EqualTo(new[] { "A", "B" }));
            Assert.That(plugin.GameRequests.Single().Games.Select(g => g.Name), Is.EqualTo(new[] { "A", "B" }));
            var row = result["extensions"][0];
            Assert.That(row["main_menu"], Is.Null, "main menu is off by default with games");
            Assert.That(Items(row["game_menu"]).Select(i => (string)i["label"]), Is.EqualTo(new[] { "Restore A", "Restore B" }));
            Assert.That((string)row["game_menu"][0]["menu"], Is.EqualTo("Saves | Restore"), "one group for the shared menu");
            Assert.That(row["game_menu"].Count(), Is.EqualTo(1));

            var both = tool.Run($"{{'ids':['{a.Id}'],'main_menu':true}}");
            Assert.That(both["extensions"][0]["main_menu"], Is.Not.Null);
        }

        [Test]
        public void ActionIds_StayTheSameBetweenCalls_AndDifferPerItem()
        {
            var plugin = Plugin();
            plugin.Main.Add(new MainMenuItem { Description = "One", MenuSection = "X", Action = _ => { } });
            plugin.Main.Add(new MainMenuItem { Description = "Two", MenuSection = "X", Action = _ => { } });

            var first = Items(tool.Run()["extensions"][0]["main_menu"]).Select(i => (string)i["action"]).ToList();
            var second = Items(tool.Run()["extensions"][0]["main_menu"]).Select(i => (string)i["action"]).ToList();
            Assert.That(second, Is.EqualTo(first));
            Assert.That(first[0], Is.Not.EqualTo(first[1]));
            Assert.That(first[0], Does.Match("^[0-9a-f]{10}$"));
        }

        [Test]
        public void AFailingExtension_IsReported_AndTheOthersStillListed()
        {
            var broken = Plugin();
            broken.MainError = new InvalidOperationException("boom");
            var fine = Plugin();
            fine.Main.Add(new MainMenuItem { Description = "Works", Action = _ => { } });

            var rows = (JArray)tool.Run()["extensions"];
            Assert.That(rows.Count, Is.EqualTo(2));
            Assert.That(rows.Any(r => r["errors"]?[0]?.ToString() == "main menu: boom"));
            Assert.That(rows.Any(r => (string)r["main_menu"]?[0]?["items"]?[0]?["label"] == "Works"));
        }

        [Test]
        public void ExtensionsWithoutItems_AreLeftOut()
        {
            Plugin();
            var result = tool.Run();
            Assert.That(result["extensions"], Is.Empty);
            Assert.That((string)result["note"], Is.EqualTo("No extension offers menu items here."));
        }

        [Test]
        public void Extension_FiltersByNameOrId()
        {
            var plugin = Plugin();
            plugin.Main.Add(new MainMenuItem { Description = "Item", Action = _ => { } });
            Assert.That(tool.Run("{'extension':'nothing-like-this'}")["extensions"], Is.Empty);
            Assert.That(tool.Run($"{{'extension':'{plugin.Id.ToString().Substring(0, 8).ToUpperInvariant()}'}}")["extensions"].Count(), Is.EqualTo(1));
        }

        [Test]
        public void UnknownIds_AndTooManyGames_AreRefused()
        {
            Assert.That(() => tool.Run("{'ids':['nope']}"), Throws.TypeOf<McpToolException>().With.Message.Contains("'nope'"));
            var ids = string.Join(",", Enumerable.Range(0, ListExtensionActionsTool.MaxGames + 1).Select(_ => $"'{Guid.NewGuid()}'"));
            Assert.That(() => tool.Run($"{{'ids':[{ids}]}}"), Throws.TypeOf<McpToolException>().With.Message.Contains("At most"));
            Assert.That(() => tool.Run("{'main_menu':false}"), Throws.TypeOf<McpToolException>().With.Message.Contains("Nothing to list"));
        }

        [Test]
        public void Text_KeepsMatchingLabelsOrMenus_AndMaxItemsCapsTheList()
        {
            var plugin = Plugin();
            for (var i = 0; i < 5; i++)
            {
                plugin.Main.Add(new MainMenuItem { Description = "Restore " + i, MenuSection = "@Saves|Backup " + i, Action = _ => { } });
            }

            plugin.Main.Add(new MainMenuItem { Description = "Back up all", MenuSection = "@Saves", Action = _ => { } });

            Assert.That(Items(tool.Run("{'text':'BACK UP'}")["extensions"][0]["main_menu"]).Select(i => (string)i["label"]), Is.EqualTo(new[] { "Back up all" }));
            Assert.That(Items(tool.Run("{'text':'backup 3'}")["extensions"][0]["main_menu"]).Select(i => (string)i["label"]), Is.EqualTo(new[] { "Restore 3" }), "matches the menu too");

            var capped = tool.Run("{'max_items':2}");
            Assert.That(Items(capped["extensions"][0]["main_menu"]).Count, Is.EqualTo(2));
            Assert.That((string)capped["truncated"], Does.StartWith("4 more item(s) not listed (max_items 2)"));

            var none = tool.Run("{'text':'zzz'}");
            Assert.That(none["extensions"], Is.Empty);
            Assert.That((string)none["note"], Is.EqualTo("No menu items match text 'zzz'."));
        }

        [Test]
        public void MainMenuPath_FollowsPlaynitesSectionRules()
        {
            Assert.That(ExtensionMenus.MainMenuPath(null), Is.EqualTo(""));
            Assert.That(ExtensionMenus.MainMenuPath("@"), Is.EqualTo("Extensions"));
            Assert.That(ExtensionMenus.MainMenuPath("@A|B"), Is.EqualTo("Extensions | A | B"));
            Assert.That(ExtensionMenus.MainMenuPath("|A||B |"), Is.EqualTo("A | B"));
        }
    }

    /// <summary>Windows an item opens; touched only on the UI thread, like Playnite's.</summary>
    public class FakeWindows : IPlayniteWindows
    {
        public class Window
        {
            public string Title;
            public string[] Texts = new string[0];
            public string[] Buttons = new string[0];
            public bool Ready = true;
            public bool Progress;
            public Action OnClose;
            /// <summary>Its Closing handler cancels a close, like an "unsaved changes" prompt.</summary>
            public bool RefuseClose;
        }

        public List<Window> Windows = new List<Window>();

        public IList<object> Open() => Windows.Cast<object>().ToList();

        public bool IsReady(object window) => ((Window)window).Ready;

        public bool IsProgress(object window) => ((Window)window).Progress;

        public JObject Describe(object window)
        {
            var w = (Window)window;
            var result = new JObject { ["title"] = w.Title };
            if (w.Texts.Length > 0)
            {
                result["text"] = new JArray(w.Texts);
            }

            if (w.Buttons.Length > 0)
            {
                result["buttons"] = new JArray(w.Buttons);
            }

            return result;
        }

        public void Close(object window)
        {
            var w = (Window)window;
            if (w.RefuseClose)
            {
                return;
            }

            Windows.Remove(w);
            w.OnClose?.Invoke();
        }

        /// <summary>Shows a window and waits until it is closed, the way ShowDialog runs a nested message loop.</summary>
        public void ShowDialog(Window window)
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            window.OnClose = () => frame.Continue = false;
            Windows.Add(window);
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }
    }

    public class RunExtensionActionToolTests
    {
        private FakePlaynite playnite;
        private List<Plugin> plugins;
        private FakeWindows windows;
        private TempDir dir;
        private WriteGate gate;
        private RunExtensionActionTool tool;
        private ListExtensionActionsTool list;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            plugins = new List<Plugin>();
            playnite.Api.Addons.Plugins.Returns(_ => plugins);
            windows = new FakeWindows();
            dir = new TempDir();
            gate = new WriteGate(new ChangeBudget(0), System.IO.Path.Combine(dir.Path, "changes.jsonl"));
            tool = new RunExtensionActionTool(playnite.Api, gate, windows, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(150));
            list = new ListExtensionActionsTool(playnite.Api);
        }

        [TearDown]
        public void TearDown()
        {
            // Release any dialog a test left open, so its nested loop ends.
            UiThread.Dispatcher.Invoke(() =>
            {
                foreach (var w in windows.Windows.ToList())
                {
                    w.RefuseClose = false;
                    windows.Close(w);
                }
            });
            playnite.Dispose();
            dir.Dispose();
        }

        private MenuPlugin Plugin()
        {
            var plugin = new MenuPlugin(playnite.Api);
            plugins.Add(plugin);
            return plugin;
        }

        private string ActionOf(string label, string ids = null)
        {
            var listed = list.Run(ids == null ? "{}" : $"{{'ids':[{ids}],'main_menu':true}}");
            return listed["extensions"].SelectMany(e => ExtensionMenus.Kinds.Select(k => e[k]).Where(g => g != null).SelectMany(g => g))
                .SelectMany(g => g["items"]).First(i => (string)i["label"] == label)["action"].ToString();
        }

        private void Notify(string text) =>
            playnite.Messages.Add(new NotificationMessage(Guid.NewGuid().ToString(), text, NotificationType.Info));

        private List<JObject> Journal() =>
            System.IO.File.ReadAllLines(System.IO.Path.Combine(dir.Path, "changes.jsonl")).Select(JObject.Parse).ToList();

        [Test]
        public void MainMenuItem_Runs_AndReturnsTheNotificationsItPosts_WithoutWaitingTheFullTime()
        {
            var ran = 0;
            Notify("old notification");
            var plugin = Plugin();
            plugin.Main.Add(new MainMenuItem { Description = "Back up all", MenuSection = "@Saves", Action = _ => { ran++; Notify("Backed up 3 games"); } });

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var result = tool.Run($"{{'action':'{ActionOf("Back up all")}','wait_seconds':30}}");
            Assert.That(ran, Is.EqualTo(1));
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(10)), "returns once it reported and went quiet");
            Assert.That((string)result["menu"], Is.EqualTo("Extensions | Saves"));
            Assert.That((string)result["label"], Is.EqualTo("Back up all"));
            Assert.That((bool)result["returned"], Is.True);
            Assert.That(result["notifications"].Select(n => (string)n["text"]), Is.EqualTo(new[] { "Backed up 3 games" }));
            Assert.That((string)result["notifications"][0]["type"], Is.EqualTo("info"));
            Assert.That(result["note"], Is.Null);

            var journal = Journal();
            Assert.That(journal.Select(j => (string)j["call"]).Distinct().Single(), Is.EqualTo((string)result["call"]));
            Assert.That((string)journal[0]["label"], Is.EqualTo("Back up all"));
            Assert.That((string)journal[0]["menu"], Is.EqualTo("main menu | Extensions | Saves"));
            Assert.That((string)journal[1]["outcome"]["notifications"][0]["text"], Is.EqualTo("Backed up 3 games"));
        }

        [Test]
        public void ItemsWithTheSameMenuAndLabel_GetTheirOwnIds()
        {
            var ran = new List<int>();
            var plugin = Plugin();
            plugin.Main.Add(new MainMenuItem { Description = "Restore", MenuSection = "@Saves", Action = _ => ran.Add(1) });
            plugin.Main.Add(new MainMenuItem { Description = "Restore", MenuSection = "@Saves", Action = _ => ran.Add(2) });

            var items = list.Run()["extensions"][0]["main_menu"][0]["items"].Select(i => (string)i["action"]).ToList();
            Assert.That(items.Distinct().Count(), Is.EqualTo(2));

            tool.Run($"{{'action':'{items[1]}','wait_seconds':1}}");
            Assert.That(ran, Is.EqualTo(new[] { 2 }));
        }

        [Test]
        public void TheOutcomeLine_IsNotCountedAgain_AfterARestart()
        {
            Plugin().Main.Add(new MainMenuItem { Description = "Item", Action = _ => Notify("done") });
            tool.Run($"{{'action':'{ActionOf("Item")}','wait_seconds':5}}");

            Assert.That(Journal().Count, Is.EqualTo(2));
            Assert.That((int)Journal()[1]["changes"], Is.EqualTo(0));
            var restored = new ChangeBudget(10);
            restored.RestoreFrom(System.IO.Path.Combine(dir.Path, "changes.jsonl"));
            Assert.That(restored.Remaining, Is.EqualTo(9));
        }

        [Test]
        public void AWindowThatRefusesToClose_IsReportedOpen()
        {
            Plugin().Main.Add(new MainMenuItem
            {
                Description = "Edit",
                Action = _ => windows.Windows.Add(new FakeWindows.Window { Title = "Unsaved changes", RefuseClose = true })
            });

            var result = tool.Run($"{{'action':'{ActionOf("Edit")}','wait_seconds':1}}");
            var window = result["windows"].Single();
            Assert.That((string)window["close_error"], Is.EqualTo("the window did not close"));
            Assert.That(window["closed"], Is.Null);
            Assert.That((string)result["note"], Does.Contain("1 window(s) the item opened are still open"));
        }

        [Test]
        public void AWindowOpenedLongAfterTheItemFinished_IsLeftAlone()
        {
            Plugin().Main.Add(new MainMenuItem { Description = "Quick", Action = _ => { } });
            var action = ActionOf("Quick");
            var late = new FakeWindows.Window { Title = "Settings" };
            var timer = new System.Threading.Timer(_ => UiThread.Dispatcher.BeginInvoke(new Action(() => windows.Windows.Add(late))),
                null, RunExtensionActionTool.OwnWindowGrace + TimeSpan.FromSeconds(0.7), System.Threading.Timeout.InfiniteTimeSpan);
            try
            {
                var result = tool.Run($"{{'action':'{action}','wait_seconds':5}}");
                Assert.That(windows.Windows, Does.Contain(late), "not closed");
                Assert.That((string)result["windows"].Single()["not_closed"], Is.EqualTo("opened after the item had finished"));
                Assert.That((string)result["note"], Does.Contain("may be someone's at the PC"));
            }
            finally
            {
                timer.Dispose();
            }
        }

        [Test]
        public void GameMenuItem_GetsTheGames_AndNeedsTheSameIds()
        {
            var a = playnite.Game("A");
            var b = playnite.Game("B");
            List<string> got = null;
            var plugin = Plugin();
            plugin.GameItems = args => new[] { new GameMenuItem { Description = "Back up selected", Action = x => got = x.Games.Select(g => g.Name).ToList() } };

            var ids = $"'{a.Id}','{b.Id}'";
            var action = ActionOf("Back up selected", ids);
            Assert.That(() => tool.Run($"{{'action':'{action}'}}"), Throws.TypeOf<McpToolException>()
                .With.Message.Contains("Game menu items need the 'ids' they were listed with").And.Message.Contains("Nothing was run."));
            Assert.That(got, Is.Null);

            var result = tool.Run($"{{'action':'{action}','ids':[{ids}],'wait_seconds':1}}");
            Assert.That(got, Is.EqualTo(new[] { "A", "B" }));
            Assert.That(result["games"].ToObject<string[]>(), Is.EqualTo(new[] { "A", "B" }));
            Assert.That((string)result["note"], Does.Contain("returned without opening a window or posting a notification"));
            Assert.That(Journal()[0]["ids"].ToObject<string[]>(), Is.EqualTo(new[] { a.Id.ToString(), b.Id.ToString() }));
        }

        [Test]
        public void SearchTopPanelAndSidebarButtons_AreListedAndRun_ButNotViewsOrContextSwitches()
        {
            var ran = new List<string>();
            var plugin = Plugin();
            plugin.Search.Add(new SearchItem("Refresh achievements", new SearchItemAction("Run", () => ran.Add("search"))));
            plugin.Search.Add(new SearchItem("Find a save", new ContextSwitchSearchItemAction("Open", null)));
            plugin.TopPanel.Add(new TopPanelItem { Title = "Sync now", Activated = () => ran.Add("top"), Visible = true });
            plugin.TopPanel.Add(new TopPanelItem { Title = "Hidden", Activated = () => ran.Add("hidden"), Visible = false });
            plugin.Sidebar.Add(new SidebarItem { Title = "Backup", Type = SiderbarItemType.Button, Activated = () => ran.Add("sidebar"), Visible = true });
            plugin.Sidebar.Add(new SidebarItem { Title = "Statistics", Type = SiderbarItemType.View, Visible = true });

            var listed = list.Run();
            var row = listed["extensions"][0];
            Assert.That(row["global_search"][0]["items"].Select(i => (string)i["label"]), Is.EqualTo(new[] { "Refresh achievements" }));
            Assert.That(row["top_panel"][0]["items"].Select(i => (string)i["label"]), Is.EqualTo(new[] { "Sync now" }));
            Assert.That(row["sidebar"][0]["items"].Select(i => (string)i["label"]), Is.EqualTo(new[] { "Backup" }));
            Assert.That(row["global_search"][0]["menu"], Is.Null);
            Assert.That(list.Run("{'ids':['" + playnite.Game("G").Id + "']}")["extensions"], Is.Empty, "app-wide items only with main_menu");

            foreach (var label in new[] { "Refresh achievements", "Sync now", "Backup" })
            {
                var result = tool.Run($"{{'action':'{ActionOf(label)}','wait_seconds':1}}");
                Assert.That((bool)result["returned"], Is.True);
            }

            Assert.That(ran, Is.EqualTo(new[] { "search", "top", "sidebar" }));
            var journal = Journal();
            Assert.That(journal.Where(j => j["label"] != null).Select(j => (string)j["menu"]), Is.EqualTo(new[] { "global search", "top panel", "sidebar" }));
        }

        [Test]
        public void ADialog_IsDescribed_AndClosedUnanswered()
        {
            string answer = null;
            var plugin = Plugin();
            plugin.Main.Add(new MainMenuItem
            {
                Description = "Restore all",
                Action = _ =>
                {
                    var dialog = new FakeWindows.Window { Title = "Ludusavi", Texts = new[] { "Restore 3 games?" }, Buttons = new[] { "Yes", "No" } };
                    windows.ShowDialog(dialog);
                    answer = "closed";
                }
            });

            var result = tool.Run($"{{'action':'{ActionOf("Restore all")}','wait_seconds':2}}");
            Assert.That(answer, Is.EqualTo("closed"), "closing ended the nested loop, so the item went on");
            Assert.That((bool)result["returned"], Is.True);
            Assert.That(result["windows"][0].Compact(), Is.EqualTo(Json.Parse("{'title':'Ludusavi','text':['Restore 3 games?'],'buttons':['Yes','No'],'closed':true}").Compact()));
            Assert.That((string)result["note"], Does.Contain("closed unanswered"));
            Assert.That(windows.Windows, Is.Empty);
        }

        /// <summary>Like ActivateGlobalProgress: a progress window with a nested loop that ends when the work does.</summary>
        private void ShowProgress(TimeSpan work, string title = "Reading your owned Xbox games...")
        {
            var window = new FakeWindows.Window { Title = title, Progress = true };
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = work };
            timer.Tick += (s, e) => { timer.Stop(); windows.Close(window); };
            timer.Start();
            windows.ShowDialog(window);
        }

        [Test]
        public void AProgressWindow_IsNeverClosed_AndWaitedFor()
        {
            var after = false;
            var plugin = Plugin();
            plugin.Main.Add(new MainMenuItem
            {
                Description = "Preview",
                Action = _ =>
                {
                    ShowProgress(TimeSpan.FromMilliseconds(400));
                    after = true;
                    Notify("Found 12 games");
                }
            });

            var result = tool.Run($"{{'action':'{ActionOf("Preview")}','wait_seconds':5}}");
            Assert.That(after, Is.True);
            Assert.That(result["windows"][0].Compact(), Is.EqualTo(Json.Parse("{'title':'Reading your owned Xbox games...','progress':true,'finished':true}").Compact()));
            Assert.That((string)result["notifications"][0]["text"], Is.EqualTo("Found 12 games"));
            Assert.That(result["note"], Is.Null);
        }

        [Test]
        public void AProgressWindow_ThatOutlastsTheWait_IsReportedAsStillWorking()
        {
            var plugin = Plugin();
            plugin.Main.Add(new MainMenuItem { Description = "Slow", Action = _ => ShowProgress(TimeSpan.FromSeconds(3), "Refreshing") });

            var result = tool.Run($"{{'action':'{ActionOf("Slow")}','wait_seconds':1}}");
            Assert.That((bool)result["returned"], Is.False);
            Assert.That(result["windows"][0]["closed"], Is.Null);
            Assert.That((string)result["note"], Does.StartWith("The item is still working: its progress window is open after 1 s."));
            Assert.That(UiThread.Dispatcher.Invoke(() => windows.Windows.Count), Is.EqualTo(1), "left open");
        }

        [Test]
        public void AWindow_IsReadOnlyOnceLoaded()
        {
            FakeWindows.Window window = null;
            var plugin = Plugin();
            plugin.Main.Add(new MainMenuItem
            {
                Description = "Open",
                Action = _ =>
                {
                    window = new FakeWindows.Window { Title = "Loading", Ready = false };
                    windows.Windows.Add(window);
                    // Loads a little later, with its title bound by then.
                    var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
                    timer.Tick += (s, e) => { timer.Stop(); window.Title = "Host status"; window.Ready = true; };
                    timer.Start();
                }
            });

            var result = tool.Run($"{{'action':'{ActionOf("Open")}','wait_seconds':2}}");
            Assert.That((string)result["windows"][0]["title"], Is.EqualTo("Host status"));
            Assert.That((bool)result["windows"][0]["closed"], Is.True);
        }

        [Test]
        public void Leave_KeepsTheDialogOpenForTheUser()
        {
            var plugin = Plugin();
            plugin.Main.Add(new MainMenuItem
            {
                Description = "Ask",
                Action = _ => windows.ShowDialog(new FakeWindows.Window { Title = "Question", Buttons = new[] { "OK" } })
            });

            var result = tool.Run($"{{'action':'{ActionOf("Ask")}','dialogs':'leave','wait_seconds':1}}");
            Assert.That((bool)result["returned"], Is.False, "still waiting in the dialog");
            Assert.That(result["windows"][0]["closed"], Is.Null);
            Assert.That((string)result["note"], Does.Contain("1 window(s) the item opened are still open on the PC"));
            Assert.That(UiThread.Dispatcher.Invoke(() => windows.Windows.Count), Is.EqualTo(1));
        }

        [Test]
        public void ExistingWindows_AreLeftAlone()
        {
            var mine = new FakeWindows.Window { Title = "Playnite" };
            windows.Windows.Add(mine);
            var plugin = Plugin();
            plugin.Main.Add(new MainMenuItem { Description = "Quiet", Action = _ => { } });

            var result = tool.Run($"{{'action':'{ActionOf("Quiet")}','wait_seconds':1}}");
            Assert.That(result["windows"], Is.Null);
            Assert.That(windows.Windows, Is.EqualTo(new[] { mine }));
        }

        [Test]
        public void AnItemThatThrows_IsReported()
        {
            var plugin = Plugin();
            plugin.Main.Add(new MainMenuItem { Description = "Broken", Action = _ => throw new InvalidOperationException("no backup folder") });

            var result = tool.Run($"{{'action':'{ActionOf("Broken")}','wait_seconds':1}}");
            Assert.That((string)result["error"], Is.EqualTo("InvalidOperationException: no backup folder"));
            Assert.That((bool)result["returned"], Is.True);
            Assert.That((string)Journal()[1]["outcome"]["error"], Is.EqualTo("InvalidOperationException: no backup folder"));
        }

        [Test]
        public void UnknownAction_AClosedGate_AndAnEmptyBudget_RunNothing()
        {
            var ran = 0;
            var plugin = Plugin();
            plugin.Main.Add(new MainMenuItem { Description = "Item", Action = _ => ran++ });
            var action = ActionOf("Item");

            Assert.That(() => tool.Run("{'action':'0000000000'}"), Throws.TypeOf<McpToolException>().With.Message.Contains("list them again with list_extension_actions"));
            Assert.That(() => tool.Run("{}"), Throws.TypeOf<McpToolException>().With.Message.EqualTo("'action' is required."));

            var budget = new ChangeBudget(1);
            budget.Record(1);
            var spent = new RunExtensionActionTool(playnite.Api, new WriteGate(budget, null), windows);
            Assert.That(() => spent.Run($"{{'action':'{action}'}}"), Throws.TypeOf<McpToolException>().With.Message.Contains("No more changes are allowed"));

            gate.Close();
            Assert.That(() => tool.Run($"{{'action':'{action}'}}"), Throws.TypeOf<McpToolException>());
            Assert.That(ran, Is.EqualTo(0));
        }
    }
}
