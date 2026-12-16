using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playnite.SDK.Models;
using PlayniteMcp.Mcp;
using PlayniteMcp.Tools;

namespace PlayniteMcp.Tests
{
    public class AddGameToolTests
    {
        private FakePlaynite playnite;
        private TempDir dir;
        private WriteGate gate;
        private string exe;
        private string rom;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            dir = new TempDir();
            gate = new WriteGate(new ChangeBudget(10), Path.Combine(dir.Path, "changes.jsonl"));
            Directory.CreateDirectory(Path.Combine(dir.Path, "Game"));
            exe = Path.Combine(dir.Path, "Game", "game.exe");
            File.WriteAllText(exe, "");
            rom = Path.Combine(dir.Path, "Chrono Trigger (USA).sfc");
            File.WriteAllText(rom, "");
            FakePlaynite.Ids(playnite.Platforms, "PC (Windows)", "Nintendo SNES");
        }

        [TearDown]
        public void TearDown()
        {
            playnite.Dispose();
            dir.Dispose();
        }

        private JObject Add(JObject args) => new AddGameTool(playnite.Api, gate).Run(args.ToString());

        private string Message(JObject args) => Assert.Throws<McpToolException>(() => new AddGameTool(playnite.Api, gate).Execute(args)).Message;

        private Emulator Snes9x(int profiles)
        {
            var emulator = new Emulator("Snes9x")
            {
                CustomProfiles = new ObservableCollection<CustomEmulatorProfile>(Enumerable.Range(1, profiles)
                    .Select(i => new CustomEmulatorProfile { Name = "Profile " + i, Executable = @"C:\snes9x\snes9x.exe" }))
            };
            playnite.Emulators.Add(emulator);
            return emulator;
        }

        [Test]
        public void AddsAProgram_AsACustomInstalledGame_AndJournalsIt()
        {
            var result = Add(new JObject
            {
                ["name"] = " My Game ",
                ["platforms"] = new JArray("pc (windows)"),
                ["source"] = "itch.io",
                ["path"] = exe.Replace('\\', '/'),
                ["arguments"] = "-windowed"
            });

            var game = playnite.Games.Single();
            Assert.That(game.Name, Is.EqualTo("My Game"));
            Assert.That(game.PluginId, Is.EqualTo(Guid.Empty));
            Assert.That(game.IsInstalled, Is.True);
            Assert.That(game.IncludeLibraryPluginAction, Is.True);
            Assert.That(game.Added, Is.Not.Null);
            Assert.That(game.InstallDirectory, Is.EqualTo(Path.GetDirectoryName(exe)));
            Assert.That(game.PlatformIds, Is.EqualTo(new[] { FakePlaynite.Id(playnite.Platforms, "PC (Windows)") }));
            Assert.That(playnite.Sources.Get(game.SourceId).Name, Is.EqualTo("itch.io"));
            var action = game.GameActions.Single();
            Assert.That((action.Type, action.IsPlayAction, action.Path, action.Arguments, action.WorkingDir),
                Is.EqualTo((GameActionType.File, true, exe, "-windowed", Path.GetDirectoryName(exe))));
            Assert.That(playnite.Games.ChangeThreads.Single(), Is.SameAs(UiThread.Dispatcher.Thread));

            Assert.That((string)result["added"]["id"], Is.EqualTo(game.Id.ToString()));
            Assert.That((string)result["game"]["play"]["path"], Is.EqualTo(exe));
            Assert.That(gate.Budget.Remaining, Is.EqualTo(8), "the game and the new source");
            var entry = Json.Parse(File.ReadAllLines(Path.Combine(dir.Path, "changes.jsonl")).Last());
            Assert.That((string)entry["tool"], Is.EqualTo("add_game"));
            Assert.That((string)entry["id"], Is.EqualTo(game.Id.ToString()));
            Assert.That((string)entry["added"]["source"], Is.EqualTo("itch.io"));
        }

        [Test]
        public void AddsAnEmulatedGame_WithItsRom()
        {
            var emulator = Snes9x(2);
            var profile = emulator.CustomProfiles[1];

            Add(new JObject { ["name"] = "Chrono Trigger", ["emulator"] = "snes9x", ["emulator_profile"] = "Profile 2", ["rom"] = rom, ["installed"] = false });

            var game = playnite.Games.Single();
            var action = game.GameActions.Single();
            Assert.That((action.Type, action.EmulatorId, action.EmulatorProfileId), Is.EqualTo((GameActionType.Emulator, emulator.Id, profile.Id)));
            Assert.That(game.Roms.Single().Path, Is.EqualTo(rom));
            Assert.That(game.Roms.Single().Name, Is.EqualTo("Chrono Trigger (USA)"));
            Assert.That(game.IsInstalled, Is.False);
            Assert.That(game.InstallDirectory, Is.EqualTo(dir.Path));
        }

        [Test]
        public void TheOnlyProfile_IsTheDefault_AndSeveralNeedOne()
        {
            Snes9x(2);
            Assert.That(Message(new JObject { ["name"] = "X", ["emulator"] = "Snes9x", ["rom"] = rom }),
                Does.Contain("several profiles; give 'emulator_profile': 'Profile 1', 'Profile 2'"));
            Assert.That(Message(new JObject { ["name"] = "X", ["emulator"] = "Snes9x", ["emulator_profile"] = "Nope", ["rom"] = rom }),
                Does.Contain("has no profile 'Nope'"));

            playnite.Emulators.Remove(playnite.Emulators.Single().Id);
            var single = Snes9x(1);
            Add(new JObject { ["name"] = "X", ["emulator"] = single.Id.ToString(), ["rom"] = rom });
            Assert.That(playnite.Games.Single().GameActions[0].EmulatorProfileId, Is.EqualTo(single.CustomProfiles[0].Id));
        }

        [Test]
        public void RefusesDuplicates_UnlessAllowed()
        {
            var existing = playnite.Game("Portal");
            Assert.That(Message(new JObject { ["name"] = "portal", ["path"] = exe }),
                Is.EqualTo($"The library already has 'Portal' (id {existing.Id}). Set allow_duplicate to add another. {AddGameTool.Nothing}"));

            Add(new JObject { ["name"] = "portal", ["path"] = exe, ["allow_duplicate"] = true });
            Assert.That(playnite.Games.Count, Is.EqualTo(2));
        }

        [Test]
        public void RefusesBadPaths_AndCombinations()
        {
            Assert.That(Message(new JObject { ["name"] = "X", ["path"] = @"\\server\share\game.exe" }), Does.Contain("must be a full path on a drive"));
            Assert.That(Message(new JObject { ["name"] = "X", ["path"] = "game.exe" }), Does.Contain("must be a full path on a drive"));
            Assert.That(Message(new JObject { ["name"] = "X", ["path"] = exe + ":stream" }), Does.Contain("must be a full path on a drive"));
            Assert.That(Message(new JObject { ["name"] = "X", ["path"] = exe + ".missing" }), Does.StartWith("'path': there is no file"));
            Assert.That(Message(new JObject { ["name"] = "X", ["path"] = exe, ["working_directory"] = exe }), Does.StartWith("'working_directory': there is no folder"));
            Assert.That(Message(new JObject { ["name"] = "X", ["path"] = exe, ["rom"] = rom }), Does.StartWith("Give either 'path'"));
            Assert.That(Message(new JObject { ["name"] = "X", ["arguments"] = "-x" }), Does.StartWith("'arguments' and 'working_directory' need 'path'"));
            Assert.That(Message(new JObject { ["name"] = "X", ["rom"] = rom }), Does.StartWith("An emulated game needs both"));
            Assert.That(Message(new JObject { ["name"] = "X", ["emulator"] = "Nope", ["rom"] = rom }), Does.StartWith("There is no emulator 'Nope'"));
            Assert.That(Message(new JObject { ["name"] = "X", ["platforms"] = new JArray("Amiga") }), Does.StartWith("There is no platform named 'Amiga'"));
            Assert.That(Message(new JObject { ["name"] = " " }), Does.StartWith("'name' is required"));
            Assert.That(playnite.Games.Count, Is.EqualTo(0));
            Assert.That(gate.Budget.Remaining, Is.EqualTo(10));
        }

        [Test]
        public void RespectsTheGateAndTheBudget_AndIsAGameControlTool()
        {
            var closed = new WriteGate(new ChangeBudget(10), null);
            closed.Close();
            Assert.That(Assert.Throws<McpToolException>(() => new AddGameTool(playnite.Api, closed).Execute(new JObject { ["name"] = "X" })).Message,
                Is.EqualTo(WriteTool.GateClosedMessage));

            var spent = new WriteGate(new ChangeBudget(1), null);
            spent.Budget.Record(1);
            Assert.That(Assert.Throws<McpToolException>(() => new AddGameTool(playnite.Api, spent).Execute(new JObject { ["name"] = "X" })).Message,
                Does.StartWith("This call would make 1 change"));
            Assert.That(playnite.Games.Count, Is.EqualTo(0));
            Assert.That(new AddGameTool(playnite.Api), Is.InstanceOf<IMcpGameControlTool>());
        }

        [Test]
        public void ANameOnly_AddsAGameWithoutAnAction()
        {
            Add(new JObject { ["name"] = "Board game night", ["installed"] = false });
            var game = playnite.Games.Single();
            Assert.That(game.GameActions, Is.Null);
            Assert.That(game.InstallDirectory, Is.Null);
            Assert.That(game.IsInstalled, Is.False);
        }

        [Test]
        public void AFailedSave_IsReported_AndNotCharged_AndTheNewSourceRemoved()
        {
            playnite.Games.FailAdd = _ => true;
            Assert.That(Message(new JObject { ["name"] = "X", ["path"] = exe, ["source"] = "New store" }), Does.StartWith("Playnite could not add the game: Disk full"));
            Assert.That(playnite.Sources.Count, Is.EqualTo(0));
            Assert.That(gate.Budget.Remaining, Is.EqualTo(10));
            Assert.That(File.Exists(Path.Combine(dir.Path, "changes.jsonl")), Is.False);
        }

        [Test]
        public void ANewSource_CountsAndIsJournaled_AnExistingOneIsNot()
        {
            var steam = FakePlaynite.Id(playnite.Sources, "Steam");
            Add(new JObject { ["name"] = "A", ["source"] = "steam" });
            Assert.That(playnite.Games.Single().SourceId, Is.EqualTo(steam));
            Assert.That(gate.Budget.Remaining, Is.EqualTo(9));

            Add(new JObject { ["name"] = "B", ["source"] = "itch.io" });
            Assert.That(gate.Budget.Remaining, Is.EqualTo(7));
            var lines = File.ReadAllLines(Path.Combine(dir.Path, "changes.jsonl")).Select(Json.Parse).ToList();
            Assert.That((string)lines[1]["created_source"]["name"], Is.EqualTo("itch.io"));
            Assert.That((string)lines[2]["name"], Is.EqualTo("B"));
        }
    }
}
