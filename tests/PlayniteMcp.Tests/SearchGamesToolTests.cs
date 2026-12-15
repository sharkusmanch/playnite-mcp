using System;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playnite.SDK.Models;
using PlayniteMcp.Mcp;
using PlayniteMcp.Tools;

namespace PlayniteMcp.Tests
{
    public class SearchGamesToolTests
    {
        private FakePlaynite playnite;
        private SearchGamesTool tool;
        private Game alpha;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            tool = new SearchGamesTool(playnite.Api);
            var p = playnite;

            alpha = p.Game("Alpha Quest", g =>
            {
                g.SourceId = FakePlaynite.Id(p.Sources, "Steam");
                g.PlatformIds = FakePlaynite.Ids(p.Platforms, "PC", "Linux");
                g.GenreIds = FakePlaynite.Ids(p.Genres, "RPG", "Action", "Indie", "Puzzle", "Story");
                g.TagIds = FakePlaynite.Ids(p.Tags, "co-op");
                g.DeveloperIds = FakePlaynite.Ids(p.Companies, "Acme");
                g.PublisherIds = FakePlaynite.Ids(p.Companies, "BigPub");
                g.CompletionStatusId = FakePlaynite.Id(p.Statuses, "Beaten");
                g.IsInstalled = true;
                g.Favorite = true;
                g.Playtime = 7200;
                g.PlayCount = 3;
                g.InstallSize = 1610612736;
                g.LastActivity = new DateTime(2024, 3, 10, 22, 30, 0);
                g.Added = new DateTime(2023, 1, 5);
                g.ReleaseDate = new ReleaseDate(2020, 5, 17);
                g.UserScore = 90;
                g.CriticScore = 85;
                g.CommunityScore = 70;
            });
            p.Game("beta Racer", g =>
            {
                g.SourceId = FakePlaynite.Id(p.Sources, "GOG");
                g.PlatformIds = FakePlaynite.Ids(p.Platforms, "PC");
                g.GenreIds = FakePlaynite.Ids(p.Genres, "Racing");
                g.DeveloperIds = FakePlaynite.Ids(p.Companies, "BigPub");
                g.Playtime = 1800;
                g.LastActivity = new DateTime(2024, 3, 11, 0, 0, 0);
                g.Added = new DateTime(2023, 2, 1);
                g.ReleaseDate = new ReleaseDate(2019, 3);
                g.UserScore = 50;
                g.CriticScore = 95;
                g.CommunityScore = 60;
            });
            p.Game("Gamma", g =>
            {
                g.SortingName = "Aaa";
                g.SourceId = FakePlaynite.Id(p.Sources, "Steam");
                g.PlatformIds = FakePlaynite.Ids(p.Platforms, "Switch");
                g.GenreIds = FakePlaynite.Ids(p.Genres, "RPG");
                g.Added = new DateTime(2022, 1, 1);
                g.ReleaseDate = new ReleaseDate(2021);
            });
            p.Game("Hidden Gem", g =>
            {
                g.Hidden = true;
                g.SourceId = FakePlaynite.Id(p.Sources, "Steam");
                g.Playtime = 36000;
                g.LastActivity = new DateTime(2024, 4, 1);
            });
        }

        [TearDown]
        public void TearDown() => playnite.Dispose();

        private string Names(string args) => string.Join(",", tool.Run(args)["games"].Select(g => (string)g["name"]));

        [Test]
        public void NoFilters_ReturnsVisibleGamesBySortingName()
        {
            var result = tool.Run();
            Assert.That(result["games"].Select(g => (string)g["name"]), Is.EqualTo(new[] { "Gamma", "Alpha Quest", "beta Racer" }));
            Assert.That((int)result["total"], Is.EqualTo(3));
            Assert.That((int)result["offset"], Is.EqualTo(0));
            Assert.That((int)result["returned"], Is.EqualTo(3));
            Assert.That(result["next_offset"], Is.Null);
        }

        [Test]
        public void Row_HasTheCompactFieldsAndAtMostFourGenres()
        {
            var row = tool.Run("{'query':'alpha'}")["games"].Single();
            Assert.That(row.Compact(), Is.EqualTo(Json.Parse(@"{
                'id':'" + alpha.Id + @"','name':'Alpha Quest','source':'Steam','platforms':['PC','Linux'],'installed':true,
                'playtime_h':2.0,'last_played':'2024-03-10','completion':'Beaten','release_year':2020,
                'user_score':90,'critic_score':85,'genres':['RPG','Action','Indie','Puzzle'],'favorite':true}").Compact()));
        }

        [Test]
        public void Row_OmitsEmptyFields()
        {
            var row = (JObject)tool.Run("{'query':'gamma'}")["games"].Single();
            Assert.That(row.Properties().Select(p => p.Name), Is.EqualTo(new[] { "id", "name", "source", "platforms", "release_year", "genres" }));
        }

        [Test]
        [SetCulture("th-TH")]
        public void Row_DatesAreIsoUnderEveryCulture()
        {
            Assert.That((string)tool.Run("{'query':'alpha'}")["games"][0]["last_played"], Is.EqualTo("2024-03-10"));
        }

        [TestCase("{'query':'QUEST'}", "Alpha Quest")]
        [TestCase("{'query':'zzz'}", "")]
        [TestCase("{'sources':['steam']}", "Gamma,Alpha Quest")]
        [TestCase("{'sources':'GOG'}", "beta Racer")]
        [TestCase("{'genres':['Racing','Action']}", "Alpha Quest,beta Racer")]
        [TestCase("{'genres':['RPG'],'platforms':['PC']}", "Alpha Quest")]
        [TestCase("{'tags':['CO-OP']}", "Alpha Quest")]
        [TestCase("{'developers':['BigPub']}", "beta Racer")]
        [TestCase("{'publishers':['BigPub']}", "Alpha Quest")]
        [TestCase("{'completion_statuses':['Beaten']}", "Alpha Quest")]
        [TestCase("{'installed':true}", "Alpha Quest")]
        [TestCase("{'installed':false}", "Gamma,beta Racer")]
        [TestCase("{'favorite':true}", "Alpha Quest")]
        [TestCase("{'favorite':false}", "Gamma,beta Racer")]
        [TestCase("{'hidden':true}", "Hidden Gem")]
        [TestCase("{'hidden':false}", "Gamma,Alpha Quest,beta Racer")]
        [TestCase("{'min_playtime_hours':2}", "Alpha Quest")]
        [TestCase("{'max_playtime_hours':0.5}", "Gamma,beta Racer")]
        [TestCase("{'max_playtime_hours':0}", "Gamma")]
        [TestCase("{'min_release_year':2020}", "Gamma,Alpha Quest")]
        [TestCase("{'max_release_year':2020}", "Alpha Quest,beta Racer")]
        [TestCase("{'min_user_score':50,'max_user_score':89}", "beta Racer")]
        [TestCase("{'min_critic_score':90}", "beta Racer")]
        [TestCase("{'max_critic_score':85}", "Alpha Quest")]
        [TestCase("{'min_community_score':70}", "Alpha Quest")]
        [TestCase("{'max_community_score':69}", "beta Racer")]
        [TestCase("{'last_played_after':'2024-03-11'}", "beta Racer")]
        [TestCase("{'last_played_before':'2024-03-10'}", "Alpha Quest")]
        [TestCase("{'last_played_after':'2024-03-10','last_played_before':'2024-03-11'}", "Alpha Quest,beta Racer")]
        public void Filters(string args, string expected) => Assert.That(Names(args), Is.EqualTo(expected));

        // Games without a value come last in both directions.
        [TestCase("{'sort':'name','order':'desc'}", "beta Racer,Alpha Quest,Gamma")]
        [TestCase("{'sort':'playtime'}", "Alpha Quest,beta Racer,Gamma")]
        [TestCase("{'sort':'playtime','order':'asc'}", "Gamma,beta Racer,Alpha Quest")]
        [TestCase("{'sort':'last_played'}", "beta Racer,Alpha Quest,Gamma")]
        [TestCase("{'sort':'last_played','order':'asc'}", "Alpha Quest,beta Racer,Gamma")]
        [TestCase("{'sort':'added'}", "beta Racer,Alpha Quest,Gamma")]
        [TestCase("{'sort':'release_date'}", "Gamma,Alpha Quest,beta Racer")]
        [TestCase("{'sort':'user_score','order':'asc'}", "beta Racer,Alpha Quest,Gamma")]
        [TestCase("{'sort':'critic_score'}", "beta Racer,Alpha Quest,Gamma")]
        [TestCase("{'sort':'community_score'}", "Alpha Quest,beta Racer,Gamma")]
        public void Sorting(string args, string expected) => Assert.That(Names(args), Is.EqualTo(expected));

        [Test]
        public void ReleaseDateSort_ComparesMonthsBeforeDaysAndPutsVagueDatesFirst()
        {
            playnite.Game("Rel C", g => g.ReleaseDate = new ReleaseDate(2010, 2, 1));
            playnite.Game("Rel B", g => g.ReleaseDate = new ReleaseDate(2010, 1, 31));
            playnite.Game("Rel A", g => g.ReleaseDate = new ReleaseDate(2010));
            playnite.Game("Rel D", g => g.ReleaseDate = new ReleaseDate(2010, 2, 2));
            Assert.That(Names("{'query':'rel ','sort':'release_date','order':'asc'}"), Is.EqualTo("Rel A,Rel B,Rel C,Rel D"));
        }

        [Test]
        public void ShortcutTools_DefaultTo20AndAllowAtMost100()
        {
            for (var i = 0; i < 25; i++)
            {
                playnite.Game("Filler " + i, g => { g.Playtime = 60; g.LastActivity = new DateTime(2024, 1, 1); });
            }

            foreach (var shortcut in new IMcpTool[] { new GetRecentlyPlayedTool(tool), new GetMostPlayedTool(tool) })
            {
                Assert.That((int)shortcut.Run()["returned"], Is.EqualTo(20));
                Assert.That((int)shortcut.Run("{'limit':100}")["returned"], Is.EqualTo(27));
                Assert.That(Assert.Throws<McpToolException>(() => shortcut.Run("{'limit':101}")).Message,
                    Is.EqualTo("'limit' must be a whole number between 1 and 100."));
            }
        }

        [Test]
        public void EqualSortValues_FallBackToName()
        {
            foreach (var name in new[] { "Tie C", "Tie A", "Tie B" })
            {
                playnite.Game(name, g => g.Playtime = 100);
            }

            Assert.That(Names("{'query':'tie','sort':'playtime','order':'desc'}"), Is.EqualTo("Tie A,Tie B,Tie C"));
        }

        [TestCase("pokemon")]
        [TestCase("POKÉMON")]
        [TestCase("Pokémon")]
        public void Query_IgnoresCaseAndAccents(string query)
        {
            playnite.Game("Pokémon Legends");
            Assert.That(Names("{'query':'" + query + "'}"), Is.EqualTo("Pokémon Legends"));
        }

        [TestCase("́")]
        [TestCase("­")]
        public void Query_WithOnlyIgnoredCharacters_IsAnError(string query)
        {
            Assert.That(Assert.Throws<McpToolException>(() => tool.Run(new JObject { ["query"] = query }.ToString())).Message,
                Is.EqualTo("'query' has no searchable characters."));
        }

        [Test]
        public void LibraryChangingWhileItIsCopied_DoesNotFailTheSearch()
        {
            playnite.Games.GrowDuringCopy = () => new Game("Added meanwhile");
            Assert.That((int)tool.Run("{}")["total"], Is.GreaterThan(0));
        }

        [Test]
        public void UnknownValue_SuggestionsIgnoreAccents()
        {
            FakePlaynite.Id(playnite.Genres, "Rôle-playing");
            Assert.That(Assert.Throws<McpToolException>(() => tool.Run("{'genres':['role']}")).Message, Does.Contain("'Rôle-playing'"));
        }

        [Test]
        public void Paging_ThroughIdenticalNames_ReturnsEveryGameOnce()
        {
            var ids = Enumerable.Range(0, 30).Select(_ => playnite.Game("Same Name").Id.ToString()).ToList();
            playnite.Games.ShuffleEnumeration = true;
            var seen = new System.Collections.Generic.List<string>();
            for (var offset = 0; offset < 30; offset += 7)
            {
                var page = tool.Run("{'query':'same name','limit':7,'offset':" + offset + "}")["games"];
                seen.AddRange(page.Select(g => (string)g["id"]));
            }

            Assert.That(seen, Is.EquivalentTo(ids));
        }

        [Test]
        public void Paging_WalksTheWholeResult()
        {
            var first = tool.Run("{'limit':2}");
            Assert.That(first["games"].Count(), Is.EqualTo(2));
            Assert.That((int)first["total"], Is.EqualTo(3));
            Assert.That((int)first["next_offset"], Is.EqualTo(2));

            var second = tool.Run("{'limit':2,'offset':2}");
            Assert.That((string)second["games"].Single()["name"], Is.EqualTo("beta Racer"));
            Assert.That((int)second["returned"], Is.EqualTo(1));
            Assert.That(second["next_offset"], Is.Null);
        }

        [Test]
        public void Paging_ExactlyOnTheEnd_HasNoNextPage()
        {
            Assert.That(tool.Run("{'limit':3}")["next_offset"], Is.Null);
            Assert.That(tool.Run("{'offset':2147483647}")["games"].Count(), Is.EqualTo(0));
        }

        [Test]
        public void DefaultLimit_Is50AndMaximumIs500()
        {
            for (var i = 0; i < 60; i++)
            {
                playnite.Game("Filler " + i);
            }

            Assert.That((int)tool.Run()["returned"], Is.EqualTo(50));
            Assert.That((int)tool.Run("{'limit':500}")["returned"], Is.EqualTo(63));
            Assert.That(Assert.Throws<McpToolException>(() => tool.Run("{'limit':501}")).Message,
                Is.EqualTo("'limit' must be a whole number between 1 and 500."));
        }

        [Test]
        public void Include_AddsOnlyTheRequestedFields()
        {
            var row = tool.Run("{'query':'alpha','include':['tags','developers','publishers','community_score','added','play_count','install_size_gb']}")["games"][0];
            Assert.That(row["tags"].Strings(), Is.EqualTo(new[] { "co-op" }));
            Assert.That(row["developers"].Strings(), Is.EqualTo(new[] { "Acme" }));
            Assert.That(row["publishers"].Strings(), Is.EqualTo(new[] { "BigPub" }));
            Assert.That((int)row["community_score"], Is.EqualTo(70));
            Assert.That((string)row["added"], Is.EqualTo("2023-01-05"));
            Assert.That((int)row["play_count"], Is.EqualTo(3));
            Assert.That((double)row["install_size_gb"], Is.EqualTo(1.5));
            Assert.That(tool.Run("{'query':'alpha'}")["games"][0]["tags"], Is.Null);
        }

        [TestCase("{'include':['tags','bogus']}", "Unknown include field(s): bogus. Valid: tags, features, developers, publishers, series, categories, community_score, added, play_count, install_size_gb.")]
        [TestCase("{'genres':['RP']}", "Unknown genre 'RP'. Did you mean: 'RPG'?")]
        [TestCase("{'genres':['Opera']}", "Unknown genre 'Opera'. Use list_values with field 'genres' to see valid values.")]
        [TestCase("{'sort':'size'}", "'sort' must be one of: name, playtime, last_played, added, release_date, user_score, critic_score, community_score.")]
        [TestCase("{'last_played_after':'March'}", "'last_played_after' must be a date in YYYY-MM-DD format.")]
        public void InvalidArguments_ExplainThemselves(string args, string message)
        {
            Assert.That(Assert.Throws<McpToolException>(() => tool.Run(args)).Message, Is.EqualTo(message));
        }

        [Test]
        public void RecentlyPlayed_IsNewestFirstAndSkipsNeverPlayedAndHidden()
        {
            var recent = new GetRecentlyPlayedTool(tool);
            Assert.That(recent.Run()["games"].Select(g => (string)g["name"]), Is.EqualTo(new[] { "beta Racer", "Alpha Quest" }));
            Assert.That((string)recent.Run("{'limit':1}")["games"].Single()["name"], Is.EqualTo("beta Racer"));
        }

        [Test]
        public void RecentlyPlayed_DaysCountsFromMidnight()
        {
            var midnight = DateTime.Now.Date;
            playnite.Game("Edge", g => g.LastActivity = midnight.AddDays(-3));
            playnite.Game("Too old", g => g.LastActivity = midnight.AddDays(-3).AddSeconds(-1));
            Assert.That(new GetRecentlyPlayedTool(tool).Run("{'days':3}")["games"].Select(g => (string)g["name"]), Is.EqualTo(new[] { "Edge" }));
        }

        [Test]
        public void MostPlayed_IsLongestFirstAndSkipsUnplayedAndHidden()
        {
            var most = new GetMostPlayedTool(tool);
            Assert.That(most.Run()["games"].Select(g => (string)g["name"]), Is.EqualTo(new[] { "Alpha Quest", "beta Racer" }));
            Assert.That((int)most.Run("{'limit':1}")["next_offset"], Is.EqualTo(1));
        }
    }
}
