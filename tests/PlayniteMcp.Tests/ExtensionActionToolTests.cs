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
}
