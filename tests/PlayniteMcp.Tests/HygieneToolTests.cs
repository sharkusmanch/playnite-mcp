using System;
using System.Collections.ObjectModel;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playnite.SDK.Models;
using PlayniteMcp.Mcp;
using PlayniteMcp.Tools;

namespace PlayniteMcp.Tests
{
    public class NameNormalizerTests
    {
        private static string Key(string name, NameMatch match = NameMatch.Normalized) => NameNormalizer.Normalize(name, match).Key;

        [TestCase("Hades", "HADES")]
        [TestCase("Pokémon Legends", "Pokemon Legends")]
        [TestCase("Half-Life 2", "Half Life 2")]
        [TestCase("DOOM™", "Doom")]
        [TestCase("Tom Clancy's Rainbow Six® Siege", "Tom Clancys Rainbow Six Siege")]
        [TestCase("Ｈａｄｅｓ", "Hades")]
        public void ExactName_IgnoresCaseAccentsSymbolsAndPunctuation(string a, string b)
        {
            Assert.That(Key(a, NameMatch.ExactName), Is.EqualTo(Key(b, NameMatch.ExactName)).And.Not.Empty);
        }

        [TestCase("Age of Empires II: Definitive Edition", "Age of Empires II")]
        [TestCase("Fallout 3: Game of the Year Edition", "Fallout 3")]
        [TestCase("Fallout 3 GOTY", "Fallout 3")]
        [TestCase("Batman: Arkham City - Game of the Year Edition", "Batman Arkham City")]
        [TestCase("The Witcher 3: Wild Hunt - Complete Edition", "The Witcher 3: Wild Hunt")]
        [TestCase("Divinity: Original Sin 2 - The Definitive Edition", "Divinity Original Sin 2")]
        [TestCase("Death Stranding Director's Cut", "Death Stranding")]
        [TestCase("Death Stranding Director’s Cut", "Death Stranding")]
        [TestCase("Celeste (PC)", "Celeste")]
        [TestCase("Celeste [Windows]", "Celeste")]
        [TestCase("Forza Horizon 3 (Windows 10 Edition)", "Forza Horizon 3")]
        [TestCase("Minecraft for Windows 10", "Minecraft")]
        [TestCase("Grounded (Game Preview)", "Grounded")]
        [TestCase("Prey (2017)", "Prey")]
        [TestCase("Doom II", "Doom 2")]
        [TestCase("Final Fantasy VII", "FINAL FANTASY 7")]
        [TestCase("Ratchet & Clank", "Ratchet and Clank")]
        [TestCase("The Witness", "Witness")]
        [TestCase("Control Ultimate Edition (PC) (2020)", "Control")]
        [TestCase("Mass Effect™ Legendary Edition", "Mass Effect")]
        public void Normalized_GroupsCopiesOfOneGame(string a, string b)
        {
            Assert.That(Key(a), Is.EqualTo(Key(b)).And.Not.Empty);
        }

        [TestCase("Pokémon Gold", "Pokémon Platinum")]
        [TestCase("Madden NFL 2005", "Madden NFL 2006")]
        [TestCase("FIFA 22", "FIFA 23")]
        [TestCase("Mega Man X", "Mega Man 10")]
        [TestCase("Half-Life", "Half-Life 2")]
        [TestCase("Dark Souls Remastered", "Dark Souls")]
        [TestCase("Resident Evil 2 Remake", "Resident Evil 2")]
        [TestCase("Halo: Combat Evolved Anniversary", "Halo: Combat Evolved")]
        [TestCase("Portal 2", "Portal 2 Demo")]
        [TestCase("Celeste (Demo)", "Celeste")]
        [TestCase("The Witcher 3: Wild Hunt", "The Witcher 2")]
        [TestCase("XCOM 2", "XCOM: Enemy Unknown")]
        [TestCase("Civilization VI", "Civilization V")]
        [TestCase("Alan Wake", "Alan Wake 2")]
        [TestCase("Shadow Warrior", "Shadow Warrior 2")]
        public void Normalized_KeepsDifferentGamesApart(string a, string b)
        {
            Assert.That(Key(a), Is.Not.EqualTo(Key(b)));
        }

        [TestCase("Dark Souls Remastered", "Dark Souls")]
        [TestCase("Resident Evil 2 (Remake)", "Resident Evil 2")]
        [TestCase("Halo: Combat Evolved Anniversary", "Halo: Combat Evolved")]
        [TestCase("Okami HD", "Okami")]
        [TestCase("Spyro Reignited Trilogy", "Spyro Reignited Trilogy")]
        public void Loose_AlsoGroupsRemasters(string a, string b)
        {
            Assert.That(Key(a, NameMatch.Loose), Is.EqualTo(Key(b, NameMatch.Loose)));
        }

        [TestCase("Definitive Edition")]
        [TestCase("(PC)")]
        [TestCase("The")]
        [TestCase("GOTY")]
        public void NameThatIsOnlyASuffix_IsKept(string name)
        {
            Assert.That(Key(name), Is.Not.Empty);
        }

        [Test]
        public void ExactName_KeepsEditionsAndTagsApart()
        {
            Assert.That(Key("Celeste (PC)", NameMatch.ExactName), Is.Not.EqualTo(Key("Celeste", NameMatch.ExactName)));
            Assert.That(Key("Doom II", NameMatch.ExactName), Is.Not.EqualTo(Key("Doom 2", NameMatch.ExactName)));
        }

        [Test]
        public void Removed_NamesTheRulesAndTheirText()
        {
            var name = NameNormalizer.Normalize("The Game: GOTY Edition (PC) (2015)", NameMatch.Normalized);
            Assert.That(name.Key, Is.EqualTo("game"));
            Assert.That(name.Removed["year_in_name"], Is.EqualTo("2015"));
            Assert.That(name.Removed["platform"], Is.EqualTo("pc"));
            Assert.That(name.Removed["edition"], Is.EqualTo("goty edition"));
            Assert.That(name.Removed["the"], Is.EqualTo("the"));
        }
    }

    public class FindDuplicatesToolTests
    {
        private FakePlaynite playnite;
        private FindDuplicatesTool tool;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            tool = new FindDuplicatesTool(playnite.Api);
        }

        [TearDown]
        public void TearDown() => playnite.Dispose();

        private Game Add(string name, string source, Action<Game> setup = null) => playnite.Game(name, g =>
        {
            g.SourceId = source == null ? Guid.Empty : FakePlaynite.Id(playnite.Sources, source);
            setup?.Invoke(g);
        });

        private static string[] Names(JToken group) => group["games"].Select(g => (string)g["name"]).ToArray();

        /// <summary>The group's alphabetically first name, as copies without playtime are in id order.</summary>
        private static string First(JToken group) => Names(group).OrderBy(n => n, StringComparer.Ordinal).First();

        [Test]
        public void EmptyLibrary_HasNoGroups()
        {
            Assert.That(tool.Run().Compact(), Is.EqualTo("{\"duplicate_games\":0,\"total\":0,\"offset\":0,\"returned\":0,\"groups\":[]}"));
        }

        [Test]
        public void Group_HasCompactRowsMostPlayedFirst()
        {
            var steam = Add("Hades", "Steam", g =>
            {
                g.PlatformIds = FakePlaynite.Ids(playnite.Platforms, "PC (Windows)");
                g.Playtime = 36000;
                g.LastActivity = new DateTime(2024, 5, 1);
                g.IsInstalled = true;
                g.ReleaseDate = new ReleaseDate(2020, 9, 17);
                g.GenreIds = FakePlaynite.Ids(playnite.Genres, "Roguelike");
                g.UserScore = 95;
                g.TagIds = FakePlaynite.Ids(playnite.Tags, "Owned twice");
            });
            var xbox = Add("HADES", "Xbox", g => g.ReleaseDate = new ReleaseDate(2020));
            Add("Celeste", "Steam");

            var result = tool.Run();
            Assert.That((int)result["duplicate_games"], Is.EqualTo(2));
            Assert.That((int)result["total"], Is.EqualTo(1));
            Assert.That(result["groups"][0].Compact(), Is.EqualTo(Json.Parse(@"{
                'confidence':'high','why':['same_name','release_years_match'],'games':[
                {'id':'" + steam.Id + @"','name':'Hades','source':'Steam','platforms':['PC (Windows)'],'installed':true,
                 'playtime_h':10.0,'last_played':'2024-05-01','release_year':2020},
                {'id':'" + xbox.Id + @"','name':'HADES','source':'Xbox','release_year':2020}]}").Compact()));
        }

        [Test]
        public void Why_NamesOnlyTheRulesThatDifferBetweenCopies()
        {
            Add("Control Ultimate Edition (PC)", "Epic");
            Add("Control Ultimate Edition", "Steam");
            Add("Control: Ultimate Edition", "GOG");
            Add("The Witcher 3: Wild Hunt - Game of the Year Edition", "GOG");
            Add("The Witcher 3: Wild Hunt", "Steam");
            Add("Pokémon Legends", null);
            Add("Pokemon Legends", "Switch");

            // Every Control copy is an Ultimate Edition, and the colon went with the suffix: only the tag differs.
            var whys = tool.Run("{'sort':'name'}")["groups"].ToDictionary(First, g => string.Join(",", g["why"].Strings()));
            Assert.That(whys, Is.EqualTo(new System.Collections.Generic.Dictionary<string, string>
            {
                ["Control Ultimate Edition"] = "platform",
                ["Pokemon Legends"] = "spelling",
                ["The Witcher 3: Wild Hunt"] = "edition"
            }));
        }

        [Test]
        public void ReleaseYears_RaiseOrLowerConfidence()
        {
            Add("Doom (2016)", "Steam", g => g.ReleaseDate = new ReleaseDate(2016, 5, 13));
            Add("DOOM", "Xbox", g => g.ReleaseDate = new ReleaseDate(2016));
            Add("Prey", "Steam", g => g.ReleaseDate = new ReleaseDate(2006));
            Add("Prey (2017)", "Epic", g => g.ReleaseDate = new ReleaseDate(2017));
            Add("Fallout 3 GOTY", "GOG");
            Add("Fallout 3", "Steam");

            var groups = tool.Run("{'sort':'name'}")["groups"];
            Assert.That(groups.Select(g => (string)g["confidence"] + ":" + string.Join(",", g["why"].Strings())), Is.EqualTo(new[]
            {
                "high:year_in_name,release_years_match",
                "medium:edition",
                "low:year_in_name,release_years_differ"
            }));
        }

        [Test]
        public void AYearInBrackets_WithoutDatesToConfirmIt_IsLow()
        {
            // Stores add the year to tell a reboot from the original; with no dates nothing says they are one game.
            Add("Thief", "Steam");
            Add("Thief (2014)", "Epic");
            // The bracketed year confirms a copy whose release date matches it.
            Add("Hitman", "Steam", g => g.ReleaseDate = new ReleaseDate(2016));
            Add("Hitman (2016)", "Epic");

            var groups = tool.Run("{'sort':'name'}")["groups"];
            Assert.That(groups.Select(g => First(g) + "=" + (string)g["confidence"]), Is.EqualTo(new[] { "Hitman=medium", "Thief=low" }));
        }

        [Test]
        public void SameNameOnDifferentPlatforms_IsLow()
        {
            Add("Tetris", "RomM", g => g.PlatformIds = FakePlaynite.Ids(playnite.Platforms, "Nintendo Entertainment System"));
            Add("Tetris", "RomM", g => g.PlatformIds = FakePlaynite.Ids(playnite.Platforms, "Nintendo Game Boy"));
            // One copy without a platform says nothing either way.
            Add("Celeste", "Steam", g => g.PlatformIds = FakePlaynite.Ids(playnite.Platforms, "PC (Windows)"));
            Add("Celeste", "Manual");

            var groups = tool.Run("{'sort':'name'}")["groups"];
            Assert.That(groups.Select(g => First(g) + "=" + (string)g["confidence"] + ":" + string.Join(",", g["why"].Strings())),
                Is.EqualTo(new[] { "Celeste=high:same_name", "Tetris=low:same_name,platforms_differ" }));
        }

        [Test]
        public void PlatformPhrases_AreNotStrongLikeBracketedTags()
        {
            // "Minecraft for Windows" is Bedrock, a different game from Java's "Minecraft".
            // Matching years do not make it high either.
            Add("Minecraft for Windows", "Xbox", g => g.ReleaseDate = new ReleaseDate(2011));
            Add("Minecraft", "Manual", g => g.ReleaseDate = new ReleaseDate(2011));
            Add("Celeste (PC)", "Epic");
            Add("Celeste", "Steam");

            var groups = tool.Run("{'sort':'name'}")["groups"];
            Assert.That(groups.Select(g => First(g) + "=" + (string)g["confidence"] + ":" + string.Join(",", g["why"].Strings())),
                Is.EqualTo(new[] { "Celeste=high:platform", "Minecraft=medium:platform_name,release_years_match" }));
        }

        [Test]
        public void YearsOneApart_StillMatch()
        {
            Add("Hollow Knight", "Steam", g => g.ReleaseDate = new ReleaseDate(2017));
            Add("Hollow Knight", "Xbox", g => g.ReleaseDate = new ReleaseDate(2018));
            Assert.That(tool.Run()["groups"][0]["why"].Strings(), Is.EqualTo(new[] { "same_name", "release_years_match" }));
        }

        [Test]
        public void MatchMode_DecidesWhatGroups()
        {
            Add("Dark Souls Remastered", "Steam");
            Add("Dark Souls", "Steam");
            Add("Celeste (PC)", "Steam");
            Add("Celeste", "Xbox");

            Assert.That((int)tool.Run("{'match':'exact_name'}")["total"], Is.EqualTo(0));
            Assert.That(tool.Run()["groups"].Select(First), Is.EqualTo(new[] { "Celeste" }));
            var loose = tool.Run("{'match':'loose','sort':'name'}")["groups"];
            Assert.That(loose.Select(g => (string)g["confidence"] + ":" + string.Join(",", g["why"].Strings())),
                Is.EqualTo(new[] { "high:platform", "low:remaster" }));
            Assert.That(Assert.Throws<McpToolException>(() => tool.Run("{'match':'fuzzy'}")).Message,
                Is.EqualTo("'match' must be one of: exact_name, normalized, loose."));
        }

        [Test]
        public void Confidence_PutsLikelyMatchesFirstThenSplitPlaytime()
        {
            Add("Remnant", "Steam", g => g.ReleaseDate = new ReleaseDate(2019));
            Add("Remnant", "Xbox", g => g.ReleaseDate = new ReleaseDate(2023));
            Add("Brotato", "Steam");
            Add("Brotato", "Xbox");
            Add("Celeste", "Steam", g => g.Playtime = 3600);
            Add("Celeste", "Xbox", g => g.Playtime = 60);
            Add("Abzu", "Steam", g => g.Playtime = 7200);
            Add("Abzu", "Epic");

            Assert.That(tool.Run()["groups"].Select(g => Names(g)[0]), Is.EqualTo(new[] { "Celeste", "Abzu", "Brotato", "Remnant" }));
            Assert.That(tool.Run("{'sort':'playtime'}")["groups"].Select(g => Names(g)[0]), Is.EqualTo(new[] { "Celeste", "Abzu", "Brotato", "Remnant" }));
            Assert.That(tool.Run("{'sort':'name'}")["groups"].Select(g => Names(g)[0]), Is.EqualTo(new[] { "Abzu", "Brotato", "Celeste", "Remnant" }));
        }

        [Test]
        public void Paging_CountsGroupsAndContinues()
        {
            foreach (var name in new[] { "A", "B", "C", "D", "E" })
            {
                Add(name + " Game", "Steam");
                Add(name + " Game", "Xbox");
            }

            var first = tool.Run("{'sort':'name','limit':2}");
            Assert.That((int)first["total"], Is.EqualTo(5));
            Assert.That((int)first["duplicate_games"], Is.EqualTo(10));
            Assert.That((int)first["next_offset"], Is.EqualTo(2));
            Assert.That(first["groups"].Select(g => Names(g)[0]), Is.EqualTo(new[] { "A Game", "B Game" }));

            var last = tool.Run("{'sort':'name','limit':2,'offset':4}");
            Assert.That(last["groups"].Select(g => Names(g)[0]), Is.EqualTo(new[] { "E Game" }));
            Assert.That(last["next_offset"], Is.Null);
            Assert.Throws<McpToolException>(() => tool.Run("{'limit':201}"));
        }

        [Test]
        public void LargeGroup_IsCutWithItsTotal()
        {
            for (var i = 0; i < FindDuplicatesTool.MaxGamesPerGroup + 2; i++)
            {
                Add("Untitled", "Steam");
            }

            var group = tool.Run()["groups"][0];
            Assert.That(group["games"].Count(), Is.EqualTo(FindDuplicatesTool.MaxGamesPerGroup));
            Assert.That((int)group["games_total"], Is.EqualTo(FindDuplicatesTool.MaxGamesPerGroup + 2));
        }

        [Test]
        public void Filter_ScopesTheGamesCompared()
        {
            Add("Hades", "Steam");
            Add("Hades", "Xbox");
            Add("Hades", "Epic", g => g.Hidden = true);
            Add("Celeste", "Steam", g => g.Hidden = true);
            Add("Celeste", "Xbox", g => g.Hidden = true);
            Add("Abzu", "Steam");
            Add("Abzu", "Steam");

            Assert.That(tool.Run("{'sort':'name'}")["groups"].Select(g => Names(g).Length), Is.EqualTo(new[] { 2, 2 }), "hidden games left out");
            Assert.That(tool.Run("{'filter':{'sources':['Xbox','Epic']},'sort':'name'}")["total"].Value<int>(), Is.EqualTo(0));
            Assert.That(tool.Run("{'filter':{'sources':['Steam','Xbox']},'sort':'name'}")["groups"].Select(g => Names(g)[0]), Is.EqualTo(new[] { "Abzu", "Hades" }));
            var hidden = tool.Run("{'filter':{'hidden':true}}")["groups"].Single();
            Assert.That(Names(hidden), Is.EqualTo(new[] { "Celeste", "Celeste" }));
            Assert.That((bool)hidden["games"][0]["hidden"], Is.True);
            Assert.That(tool.Run("{'filter':{}}")["total"].Value<int>(), Is.EqualTo(2));
        }

        [TestCase("{'filter':{'colour':'red'}}", "Unknown filter(s): colour.")]
        [TestCase("{'filter':{'tags':[]}}", "Filter value(s) without content: tags.")]
        [TestCase("{'filter':'Steam'}", "'filter' must be an object with search_games filters.")]
        [TestCase("{'filter':{'sources':['Stem']}}", "Unknown source 'Stem'.")]
        public void InvalidFilter_IsRefused(string args, string message)
        {
            Add("Hades", "Steam");
            Assert.That(Assert.Throws<McpToolException>(() => tool.Run(args)).Message, Does.StartWith(message));
        }
    }

    public class FindMetadataGapsToolTests
    {
        private FakePlaynite playnite;
        private FindMetadataGapsTool tool;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            tool = new FindMetadataGapsTool(playnite.Api);
        }

        [TearDown]
        public void TearDown() => playnite.Dispose();

        /// <summary>A game with every checked field set; <paramref name="change"/> takes some away.</summary>
        private Game Complete(string name, string source, Action<Game> change = null) => playnite.Game(name, g =>
        {
            g.SourceId = source == null ? Guid.Empty : FakePlaynite.Id(playnite.Sources, source);
            g.CoverImage = "https://example.com/cover.jpg";
            g.BackgroundImage = "https://example.com/bg.jpg";
            g.Icon = "https://example.com/icon.png";
            g.Description = "<p>A game.</p>";
            g.GenreIds = FakePlaynite.Ids(playnite.Genres, "RPG");
            g.ReleaseDate = new ReleaseDate(2020);
            g.DeveloperIds = FakePlaynite.Ids(playnite.Companies, "Dev");
            g.PublisherIds = FakePlaynite.Ids(playnite.Companies, "Pub");
            g.PlatformIds = FakePlaynite.Ids(playnite.Platforms, "PC");
            g.FeatureIds = FakePlaynite.Ids(playnite.Features, "Single Player");
            g.SeriesIds = FakePlaynite.Ids(playnite.Series, "Saga");
            g.AgeRatingIds = FakePlaynite.Ids(playnite.AgeRatings, "PEGI 12");
            g.Links = new ObservableCollection<Link> { new Link("Store", "https://example.com") };
            g.CriticScore = 80;
            g.CommunityScore = 70;
            change?.Invoke(g);
        });

        [Test]
        public void EmptyLibrary_ReportsZeroCounts()
        {
            Assert.That(tool.Run().Compact(), Is.EqualTo(Json.Parse(@"{'games_checked':0,
                'missing':{'cover':0,'background':0,'icon':0,'description':0,'genres':0,'release_date':0,'developers':0,'publishers':0},
                'by_source':[],'total':0,'offset':0,'returned':0,'games':[]}").Compact()));
        }

        [Test]
        public void CompleteGame_HasNoGaps()
        {
            Complete("Hades", "Steam");
            var result = tool.Run($"{{'fields':{Newtonsoft.Json.JsonConvert.SerializeObject(FindMetadataGapsTool.AllFields)}}}");
            Assert.That((int)result["games_checked"], Is.EqualTo(1));
            Assert.That(((JObject)result["missing"]).Properties().All(p => (int)p.Value == 0), Is.True);
            Assert.That(result["by_source"].Compact(), Is.EqualTo("[{\"source\":\"Steam\",\"games\":1}]"));
            Assert.That((int)result["total"], Is.EqualTo(0));
        }

        [TestCase("cover", "CoverImage")]
        [TestCase("background", "BackgroundImage")]
        [TestCase("icon", "Icon")]
        [TestCase("description", "Description")]
        [TestCase("genres", "GenreIds")]
        [TestCase("release_date", "ReleaseDate")]
        [TestCase("developers", "DeveloperIds")]
        [TestCase("publishers", "PublisherIds")]
        [TestCase("platforms", "PlatformIds")]
        [TestCase("features", "FeatureIds")]
        [TestCase("series", "SeriesIds")]
        [TestCase("age_ratings", "AgeRatingIds")]
        [TestCase("links", "Links")]
        [TestCase("critic_score", "CriticScore")]
        [TestCase("community_score", "CommunityScore")]
        public void EachField_IsMissingWhenUnset(string field, string property)
        {
            var game = Complete("Gap", "Steam", g => typeof(Game).GetProperty(property).SetValue(g, null));
            Complete("Full", "Steam");
            var result = tool.Run($"{{'fields':['{field}']}}");
            Assert.That(result["missing"].Compact(), Is.EqualTo($"{{\"{field}\":1}}"));
            Assert.That(result["games"].Compact(), Is.EqualTo($"[{{\"id\":\"{game.Id}\",\"name\":\"Gap\",\"source\":\"Steam\",\"missing\":[\"{field}\"]}}]"));
        }

        [Test]
        public void BlankValuesAndUnknownIds_CountAsMissing()
        {
            Complete("Blank", "Steam", g =>
            {
                g.CoverImage = "  ";
                g.Description = " \n";
                g.GenreIds = new System.Collections.Generic.List<Guid>();
                g.DeveloperIds = new System.Collections.Generic.List<Guid> { Guid.NewGuid() };
                g.Links = new ObservableCollection<Link>();
            });
            var missing = tool.Run("{'fields':['cover','description','genres','developers','links']}")["games"][0]["missing"].Strings();
            Assert.That(missing, Is.EqualTo(new[] { "cover", "description", "genres", "developers", "links" }));
        }

        [TestCase("&nbsp;<br>&nbsp;", true)]
        [TestCase("<div class=\"x\"><img src=\"a.png\"/></div>", true)]
        [TestCase("&lt;b&gt; 1", false)]
        [TestCase("<p></p>", true)]
        [TestCase("<p> <br/> </p>", true)]
        [TestCase("<p>x</p>", false)]
        public void MarkupWithoutText_CountsAsAMissingDescription(string description, bool missing)
        {
            Complete("Html", "Steam", g => g.Description = description);
            var gaps = tool.Run("{'fields':['description']}")["games"];
            Assert.That(gaps.Any(), Is.EqualTo(missing));
        }

        [Test]
        public void Summary_CountsPerFieldOverallAndPerSource()
        {
            Complete("S1", "Steam", g => { g.CoverImage = null; g.Description = null; });
            Complete("S2", "Steam", g => g.CoverImage = null);
            Complete("S3", "Steam");
            Complete("X1", "Xbox", g => g.GenreIds = null);
            Complete("M1", null, g => { g.CoverImage = null; g.ReleaseDate = null; });

            var result = tool.Run("{'fields':['cover','description','genres','release_date']}");
            Assert.That(result["missing"].Compact(), Is.EqualTo("{\"cover\":3,\"description\":1,\"genres\":1,\"release_date\":1}"));
            Assert.That(result["by_source"].Compact(), Is.EqualTo(Json.Parse(@"{'a':[
                {'source':'Steam','games':3,'missing':{'cover':2,'description':1}},
                {'source':'(none)','games':1,'missing':{'cover':1,'release_date':1}},
                {'source':'Xbox','games':1,'missing':{'genres':1}}]}")["a"].Compact()));
            Assert.That((int)result["total"], Is.EqualTo(4));
            Assert.That(result["games"].Select(g => (string)g["name"]), Is.EqualTo(new[] { "M1", "S1", "S2", "X1" }), "most missing first, then name");
            Assert.That(result["games"][0]["source"], Is.Null, "no source is omitted from rows");
        }

        [Test]
        public void SortAndPaging()
        {
            for (var i = 1; i <= 5; i++)
            {
                var day = i;
                Complete("G" + i, "Steam", g => { g.Icon = null; g.Added = new DateTime(2024, 1, day); });
            }

            var page = tool.Run("{'sort':'added','limit':2,'offset':1}");
            Assert.That(page["games"].Select(g => (string)g["name"]), Is.EqualTo(new[] { "G4", "G3" }));
            Assert.That((int)page["total"], Is.EqualTo(5));
            Assert.That((int)page["next_offset"], Is.EqualTo(3));
            Assert.That(tool.Run("{'sort':'name','offset':4}")["games"].Select(g => (string)g["name"]), Is.EqualTo(new[] { "G5" }));
        }

        [Test]
        public void Filter_ScopesTheCheck()
        {
            Complete("Steam installed", "Steam", g => { g.CoverImage = null; g.IsInstalled = true; });
            Complete("Steam", "Steam", g => g.CoverImage = null);
            Complete("Xbox", "Xbox", g => g.CoverImage = null);
            Complete("Hidden", "Steam", g => { g.CoverImage = null; g.Hidden = true; });

            Assert.That((int)tool.Run()["missing"]["cover"], Is.EqualTo(3), "hidden games left out");
            var steam = tool.Run("{'filter':{'sources':['Steam'],'installed':true}}");
            Assert.That((int)steam["games_checked"], Is.EqualTo(1));
            Assert.That(steam["games"].Select(g => (string)g["name"]), Is.EqualTo(new[] { "Steam installed" }));
            Assert.That(tool.Run("{'filter':{'hidden':true}}")["games"].Select(g => (string)g["name"]), Is.EqualTo(new[] { "Hidden" }));
        }

        [Test]
        public void CheckFiles_ReportsImagesWhoseFileIsGone()
        {
            var full = new TempDir();
            try
            {
                var ok = Complete("Ok", "Steam");
                ok.CoverImage = playnite.StoreFile(ok.Id, new byte[] { 1 });
                ok.Icon = full.Write("icon.png", "x");
                var broken = Complete("Broken", "Steam", g =>
                {
                    g.CoverImage = System.IO.Path.Combine(g.Id.ToString(), "gone.png");
                    g.BackgroundImage = System.IO.Path.Combine(full.Path, "gone.jpg");
                    g.Icon = @"\\nas\share\icon.png";
                    g.Description = null;
                });

                Assert.That(tool.Run()["broken"], Is.Null, "files are only checked on request");
                var result = tool.Run("{'check_files':true}");
                Assert.That(result["broken"].Compact(), Is.EqualTo("{\"cover\":1,\"background\":1,\"icon\":0}"));
                Assert.That(result["missing"]["cover"].Value<int>(), Is.EqualTo(0));
                Assert.That(result["by_source"][0]["broken"].Compact(), Is.EqualTo("{\"cover\":1,\"background\":1}"));
                Assert.That(result["games"].Compact(), Is.EqualTo(
                    $"[{{\"id\":\"{broken.Id}\",\"name\":\"Broken\",\"source\":\"Steam\",\"missing\":[\"description\"],\"broken\":[\"cover\",\"background\"]}}]"));

                var onlyIcons = tool.Run("{'check_files':true,'fields':['icon','description']}");
                Assert.That(onlyIcons["broken"].Compact(), Is.EqualTo("{\"icon\":0}"));
            }
            finally
            {
                full.Dispose();
            }
        }

        [TestCase("http://example.com/a.png", false)]
        [TestCase("resources:/Images/x.png", false)]
        [TestCase(@"\\server\share\a.png", false)]
        [TestCase("abc\\missing.png", true)]
        [TestCase("bad|path.png", true)]
        public void IsBroken(string image, bool expected)
        {
            Assert.That(FindMetadataGapsTool.IsBroken(playnite.Api.Database, image), Is.EqualTo(expected));
        }

        [Test]
        public void UnknownField_IsRefused()
        {
            Assert.That(Assert.Throws<McpToolException>(() => tool.Run("{'fields':['cover','tags']}")).Message,
                Does.StartWith("Unknown field(s): tags. Valid: cover, background, icon,"));
        }
    }
}
