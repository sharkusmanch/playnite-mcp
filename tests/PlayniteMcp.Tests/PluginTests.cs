using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NUnit.Framework;
using Playnite.SDK;
using Playnite.SDK.Data;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tests
{
    /// <summary>
    /// Plugin startup and settings against real config files in a temp folder. Installing a serializer is
    /// internal to the SDK, so a Newtonsoft-backed one is set by reflection.
    /// The server is only ever started on a free port, never the default one the user's Playnite may hold.
    /// </summary>
    public class PluginTests
    {
        private const string ConfigPath = @"91541e68-421b-45d8-9e16-aa33d1ff269b\config.json";
        private static readonly MethodInfo initSerialization = typeof(Serialization).GetMethod("Init", BindingFlags.Static | BindingFlags.NonPublic);

        private FakePlaynite playnite;
        private TempDir data;
        private PlayniteMcpPlugin plugin;
        private int port;

        [SetUp]
        public void SetUp()
        {
            var serializer = Substitute.For<IDataSerializer>();
            serializer.ToJson(Arg.Any<object>(), Arg.Any<bool>()).Returns(c => JsonConvert.SerializeObject(c.ArgAt<object>(0)));
            serializer.FromJsonFile<StoredSettings>(Arg.Any<string>()).Returns(c => JsonConvert.DeserializeObject<StoredSettings>(File.ReadAllText(c.ArgAt<string>(0))));
            initSerialization.Invoke(null, new object[] { serializer });

            playnite = new FakePlaynite();
            data = new TempDir();
            playnite.Api.Paths.ExtensionsDataPath.Returns(data.Path);
            port = Http.FreePort();
        }

        [TearDown]
        public void TearDown()
        {
            plugin?.OnApplicationStopped(null);
            plugin = null;
            playnite.Dispose();
            data.Dispose();
            initSerialization.Invoke(null, new object[] { null });
        }

        private string SavedText() => File.ReadAllText(Path.Combine(data.Path, ConfigPath));

        private StoredSettings Saved() => JsonConvert.DeserializeObject<StoredSettings>(SavedText());

        private string SavedToken() => TokenProtection.Unprotect(Saved().ProtectedToken);

        private string SavedReadOnlyToken() => TokenProtection.Unprotect(Saved().ProtectedReadOnlyToken);

        private void Load(bool enabled = true, bool writes = false, bool gameControl = false, string listenAddress = null)
        {
            data.Write(ConfigPath, JsonConvert.SerializeObject(new StoredSettings { Enabled = enabled, Port = port, ProtectedToken = TokenProtection.Protect("tok"), ProtectedReadOnlyToken = TokenProtection.Protect("ro"), AllowModifications = writes, AllowGameControl = gameControl, ListenAddress = listenAddress ?? ListenAddress.Local }));
            plugin = new PlayniteMcpPlugin(playnite.Api);
        }

        private McpSettingsViewModel ViewModel() => (McpSettingsViewModel)plugin.GetSettings(false);

        private static JObject Rpc(int port, string token, string body)
        {
            var response = Http.Send($"http://127.0.0.1:{port}/mcp", HttpMethod.Post, body, ("Authorization", "Bearer " + token));
            Assert.That((int)response.StatusCode, Is.EqualTo(200));
            return Json.Parse(response.Text());
        }

        [Test]
        public void FirstRun_SavesSafeDefaultsAndAFreshToken()
        {
            plugin = new PlayniteMcpPlugin(playnite.Api);
            var saved = Saved();
            Assert.That(saved.Token, Is.Null);
            Assert.That(SavedToken(), Does.Match("^[A-Za-z0-9_-]{43}$"));
            Assert.That(SavedReadOnlyToken(), Does.Match("^[A-Za-z0-9_-]{43}$").And.Not.EqualTo(SavedToken()));
            Assert.That(SavedText(), Does.Not.Contain(SavedToken()).And.Not.Contain(SavedReadOnlyToken()));
            Assert.That(saved.Enabled, Is.True);
            Assert.That(saved.Port, Is.EqualTo(39821));
            Assert.That(saved.AllowModifications, Is.False);
            Assert.That(McpSettings.GenerateToken(), Is.Not.EqualTo(SavedToken()));
        }

        [Test]
        public void LaterRuns_KeepTheSavedToken()
        {
            Load();
            Assert.That((ViewModel().Token, ViewModel().ReadOnlyToken), Is.EqualTo(("tok", "ro")));
            Assert.That((SavedToken(), SavedReadOnlyToken()), Is.EqualTo(("tok", "ro")));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Start_ServesEveryToolAndDescribesWhetherWritesAreAllowed(bool writes)
        {
            Load(writes: writes);
            plugin.OnApplicationStarted(null);

            Assert.That(ViewModel().Status, Is.EqualTo($"Running at http://127.0.0.1:{port}/mcp."));
            var init = Rpc(port, "tok", "{\"id\":1,\"method\":\"initialize\"}")["result"];
            Assert.That((string)init["serverInfo"]["version"], Is.EqualTo(typeof(PlayniteMcpPlugin).Assembly.GetName().Version.ToString(3)));
            Assert.That(((string)init["instructions"]).Contains("Modifications are currently disabled"), Is.EqualTo(!writes));

            var tools = Rpc(port, "tok", "{\"id\":1,\"method\":\"tools/list\"}")["result"]["tools"];
            Assert.That(tools.Select(t => (string)t["name"]), Is.EqualTo(new[]
            {
                "get_library_stats", "get_library_health", "list_notifications", "search_games", "get_game", "fetch_metadata", "list_values", "get_recently_played", "get_most_played",
                "get_playnite_info", "list_extension_actions", "run_extension_action", "list_extension_integrations", "get_running_game", "get_selected_games", "list_emulators", "find_duplicates", "find_metadata_gaps", "set_completion_status", "add_tags", "remove_tags", "rename_value", "merge_values", "delete_values", "set_favorite", "set_hidden", "set_user_score", "append_note",
                "update_game_metadata", "set_game_image", "remove_games", "list_filter_presets", "save_filter_preset", "delete_filter_presets",
                "apply_filter_preset", "select_games", "dismiss_notifications", "list_import_exclusions", "add_import_exclusions", "remove_import_exclusions", "update_library",
                "get_install_status", "install_game", "uninstall_game", "start_game", "add_game"
            }));
            // Game control and extension actions are off by default, so their four tools stay disabled even with modifications allowed.
            Assert.That(tools.Count(t => ((string)t["description"]).StartsWith("[Disabled")), Is.EqualTo(writes ? 5 : 26));
            Assert.That(((string)init["instructions"]).Contains("Game control is currently disabled"), Is.True);
        }

        [Test]
        public void GameControl_IsOffByDefaultAndSavedSeparately()
        {
            plugin = new PlayniteMcpPlugin(playnite.Api);
            Assert.That(Saved().AllowGameControl, Is.False);

            plugin = null;
            Load(writes: true);
            var settings = ViewModel();
            Assert.That(settings.AllowGameControl, Is.False);
            settings.AllowGameControl = true;
            settings.CancelEdit();
            Assert.That(settings.AllowGameControl, Is.False);

            settings.AllowGameControl = true;
            settings.EndEdit();
            Assert.That((Saved().AllowGameControl, Saved().AllowModifications), Is.EqualTo((true, true)));
            Assert.That(ViewModel().AllowGameControl, Is.True);
        }

        [Test]
        public void ExtensionActions_AreOffByDefault_AndTheSettingIsSavedAndApplied()
        {
            Load(writes: true);
            plugin.OnApplicationStarted(null);
            var call = "{\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"run_extension_action\",\"arguments\":{\"action\":\"0000000000\"}}}";
            Assert.That(ViewModel().AllowExtensionActions, Is.False);
            Assert.That((string)Rpc(port, "tok", call)["result"]["content"][0]["text"], Is.EqualTo(McpHandler.ExtensionActionsDisabledMessage));
            Assert.That((string)Rpc(port, "tok", "{\"id\":1,\"method\":\"initialize\"}")["result"]["instructions"], Does.Contain("Extension actions are currently disabled"));

            var settings = ViewModel();
            settings.AllowExtensionActions = true;
            settings.EndEdit();
            Assert.That(Saved().AllowExtensionActions, Is.True);
            Assert.That(ViewModel().AllowExtensionActions, Is.True);
            Assert.That((string)Rpc(port, "tok", "{\"id\":1,\"method\":\"initialize\"}")["result"]["instructions"], Does.Not.Contain("Extension actions are currently disabled"));
            // The tool itself now runs, and refuses the unknown action.
            Assert.That((string)Rpc(port, "tok", call)["result"]["content"][0]["text"], Does.Contain("No item has action '0000000000'"));
        }

        [Test]
        public void ExtensionIntegrations_AreFoundAtStart_AndTheirWritesNeedTheNewSetting()
        {
            var extension = new IntegrationPlugin(playnite.Api);
            extension.Body = (tool, args) => "{\"tool\":\"" + tool + "\",\"args\":" + args + "}";
            playnite.Api.Addons.Plugins.Returns(_ => new List<Playnite.SDK.Plugins.Plugin> { extension });
            Load(writes: true);
            plugin.OnApplicationStarted(null);
            Assert.That(Saved().AllowExtensionIntegrations, Is.False);
            Assert.That(ViewModel().AllowExtensionIntegrations, Is.False);

            var tools = Rpc(port, "tok", "{\"id\":1,\"method\":\"tools/list\"}")["result"]["tools"];
            Assert.That(tools.Select(t => (string)t["name"]).Skip(tools.Count() - 2), Is.EqualTo(new[] { "graphics_profiles_status", "graphics_profiles_import" }));
            var instructions = (string)Rpc(port, "tok", "{\"id\":1,\"method\":\"initialize\"}")["result"]["instructions"];
            Assert.That(instructions, Does.Contain("Extension integrations' write tools are currently disabled").And.Contain("Graphics Profiles (graphics_profiles_*)"));

            var status = "{\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"graphics_profiles_status\",\"arguments\":{\"app\":5}}}";
            Assert.That((string)Rpc(port, "ro", status)["result"]["content"][0]["text"], Is.EqualTo("{\"tool\":\"status\",\"args\":{\"app\":5}}"));
            var import = "{\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"graphics_profiles_import\",\"arguments\":{\"values\":{}}}}";
            Assert.That((string)Rpc(port, "tok", import)["result"]["content"][0]["text"], Is.EqualTo(McpHandler.IntegrationsDisabledMessage));

            var settings = ViewModel();
            settings.AllowExtensionIntegrations = true;
            settings.EndEdit();
            Assert.That(Saved().AllowExtensionIntegrations, Is.True);
            Assert.That(ViewModel().AllowExtensionIntegrations, Is.True);
            Assert.That((string)Rpc(port, "tok", "{\"id\":1,\"method\":\"initialize\"}")["result"]["instructions"], Does.Not.Contain("Extension integrations' write tools are currently disabled"));
            Assert.That((bool)Rpc(port, "tok", import)["result"]["isError"], Is.False);
            var journal = File.ReadAllLines(Path.Combine(data.Path, "91541e68-421b-45d8-9e16-aa33d1ff269b", "changes.jsonl"));
            Assert.That((string)Json.Parse(journal.Single())["tool"], Is.EqualTo("graphics_profiles_import"));

            var listed = Rpc(port, "tok", "{\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"list_extension_integrations\"}}");
            var info = Json.Parse((string)listed["result"]["content"][0]["text"]);
            Assert.That((string)info["integrations"][0]["namespace"], Is.EqualTo("graphics_profiles"));
            Assert.That((bool)info["write_tools_enabled"], Is.True);
        }

        [Test]
        public void GameControlCall_RunsOnlyWithBothSettings()
        {
            var game = playnite.Game("Not Installed");
            var call = "{\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"start_game\",\"arguments\":{\"id\":\"" + game.Id + "\"}}}";
            Load(writes: true);
            plugin.OnApplicationStarted(null);
            Assert.That((string)Rpc(port, "tok", call)["result"]["content"][0]["text"], Is.EqualTo(McpHandler.GameControlDisabledMessage));

            var settings = ViewModel();
            settings.AllowGameControl = true;
            settings.EndEdit();
            var tools = Rpc(port, "tok", "{\"id\":1,\"method\":\"tools/list\"}")["result"]["tools"];
            Assert.That(tools.Where(t => ((string)t["description"]).StartsWith("[Disabled")).Select(t => (string)t["name"]), Is.EqualTo(new[] { "run_extension_action" }),
                "extension actions have their own setting");
            Assert.That((string)Rpc(port, "tok", "{\"id\":1,\"method\":\"initialize\"}")["result"]["instructions"], Does.Not.Contain("Game control is currently disabled"));

            // The tool itself now runs, and refuses because the game is not installed.
            var reply = Rpc(port, "tok", call)["result"];
            Assert.That((string)reply["content"][0]["text"], Is.EqualTo("'Not Installed' is not installed; install it first (install_game). Nothing was started."));
            playnite.Api.DidNotReceive().StartGame(Arg.Any<Guid>());

            settings.AllowModifications = false;
            settings.EndEdit();
            Assert.That((string)Rpc(port, "tok", call)["result"]["content"][0]["text"], Is.EqualTo(McpHandler.GameControlAndWritesDisabledMessage));
        }

        [Test]
        public void SavingSettings_KeepsTheSteamWatchers_ClosingPlayniteStopsThem()
        {
            var field = typeof(PlayniteMcpPlugin).GetField("steamWatchers", BindingFlags.Instance | BindingFlags.NonPublic);
            Load(writes: true, gameControl: true);
            plugin.OnApplicationStarted(null);
            var watchers = (PlayniteMcp.Tools.SteamWatchers)field.GetValue(plugin);
            Assert.That(watchers, Is.Not.Null);

            // No loop and a given log offset: the watcher never reads the real Steam folder.
            watchers.RunLoops = false;
            var gameId = Guid.NewGuid();
            var watcher = watchers.Watch(gameId, "G", 1, PlayniteMcp.Tools.WatchKind.Install, "install_game", "c", logOffset: 0);
            Assert.That(watcher, Is.Not.Null);
            var oldGate = watchers.Gate;

            // A settings save restarts the server: an install in progress is still watched, with the new server's gate.
            ViewModel().EndEdit();
            Assert.That(field.GetValue(plugin), Is.SameAs(watchers));
            Assert.That(watchers.Get(gameId), Is.SameAs(watcher));
            Assert.That(watcher.Outcome, Is.Null);
            Assert.That(watchers.Gate, Is.Not.SameAs(oldGate).And.Not.Null);

            plugin.OnApplicationStopped(null);
            Assert.That(field.GetValue(plugin), Is.Null);
            Assert.That(watchers.Get(gameId), Is.Null);
            Assert.That(watchers.Watch(Guid.NewGuid(), "G", 1, PlayniteMcp.Tools.WatchKind.Install, "install_game", "c", logOffset: 0), Is.Null);
            plugin = null;
        }

        [Test]
        public void WriteCall_ChangesTheLibraryOnlyWhenAllowed()
        {
            var game = playnite.Game("G");
            var call = "{\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"set_favorite\",\"arguments\":{\"ids\":[\"" + game.Id + "\"],\"favorite\":true}}}";
            Load();
            plugin.OnApplicationStarted(null);
            Assert.That((bool)Rpc(port, "tok", call)["result"]["isError"], Is.True);
            Assert.That(game.Favorite, Is.False);

            var settings = ViewModel();
            settings.AllowModifications = true;
            settings.EndEdit();
            Assert.That((bool)Rpc(port, "tok", call)["result"]["isError"], Is.False);
            Assert.That(game.Favorite, Is.True);
        }

        [Test]
        public void Disabled_DoesNotListen()
        {
            Load(enabled: false);
            plugin.OnApplicationStarted(null);
            Assert.That(ViewModel().Status, Is.EqualTo("Server is disabled."));
            Assert.Throws<HttpRequestException>(() => Http.Send($"http://127.0.0.1:{port}/mcp", HttpMethod.Post, "{}"));
        }

        [Test]
        public void Stop_ClosesThePort()
        {
            Load();
            plugin.OnApplicationStarted(null);
            Rpc(port, "tok", "{\"id\":1,\"method\":\"ping\"}");
            plugin.OnApplicationStopped(null);
            Assert.Throws<HttpRequestException>(() => Http.Send($"http://127.0.0.1:{port}/mcp", HttpMethod.Post, "{}"));
        }

        [Test]
        public void PortInUse_NotifiesTheUserAndMovingPortRecovers()
        {
            using (var blocker = new McpHttpServer(null, port, "x"))
            {
                blocker.Start();
                Load();
                plugin.OnApplicationStarted(null);
                Assert.That(ViewModel().Status, Is.EqualTo($"Port {port} is already in use by another program. Choose another port in the extension settings."));
                playnite.Api.Notifications.Received(1).Add(Arg.Is<NotificationMessage>(n =>
                    n.Id == "PlayniteMcp_ServerError" && n.Type == NotificationType.Error && n.Text == $"Playnite MCP server could not start. Port {port} is already in use by another program. Choose another port in the extension settings."));

                var other = Http.FreePort();
                playnite.Api.Notifications.ClearReceivedCalls();
                var settings = ViewModel();
                settings.Port = other;
                settings.EndEdit();
                playnite.Api.Notifications.Received(1).Remove("PlayniteMcp_ServerError");
                Assert.That(Rpc(other, "tok", "{\"id\":1,\"method\":\"ping\"}")["result"].Compact(), Is.EqualTo("{}"));
            }
        }

        [Test]
        public void SavingSettings_PersistsThemAndRestartsWithTheNewToken()
        {
            Load();
            plugin.OnApplicationStarted(null);
            var settings = ViewModel();
            settings.RegenerateTokenCommand.Execute(null);
            var token = settings.Token;
            Assert.That(token, Does.Match("^[A-Za-z0-9_-]{43}$"));
            Assert.That(SavedToken(), Is.EqualTo("tok"), "not saved before EndEdit");

            settings.EndEdit();
            Assert.That(SavedToken(), Is.EqualTo(token));
            Rpc(port, token, "{\"id\":1,\"method\":\"ping\"}");
            Assert.That((int)Http.Send($"http://127.0.0.1:{port}/mcp", HttpMethod.Post, "{}", ("Authorization", "Bearer tok")).StatusCode, Is.EqualTo(401));
        }

        [Test]
        public void CancelEdit_RestoresTheSavedValues()
        {
            Load();
            var settings = ViewModel();
            settings.Port = 5000;
            settings.Token = "changed";
            settings.Enabled = false;
            settings.AllowModifications = true;
            settings.CancelEdit();
            Assert.That((settings.Port, settings.Token, settings.Enabled, settings.AllowModifications), Is.EqualTo((port, "tok", true, false)));
        }

        [Test]
        public void BeginEdit_ReloadsSavedValuesAndRefreshesTheStatus()
        {
            Load();
            var settings = ViewModel();
            plugin.OnApplicationStarted(null);
            settings.Token = "changed";
            var changed = new List<string>();
            settings.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
            settings.BeginEdit();
            Assert.That(settings.Token, Is.EqualTo("tok"));
            Assert.That(changed, Does.Contain("Status"));
            Assert.That(settings.Status, Is.EqualTo($"Running at http://127.0.0.1:{port}/mcp."));
        }

        [TestCase(1023, "t", "Port must be between 1024 and 65535.")]
        [TestCase(1024, "t", "")]
        [TestCase(65535, "t", "")]
        [TestCase(65536, "t", "Port must be between 1024 and 65535.")]
        [TestCase(5000, " ", "Access token must not be empty.")]
        [TestCase(0, "", "Port must be between 1024 and 65535.|Access token must not be empty.")]
        [TestCase(5000, " ro ", "The read-only token must differ from the full-access token.")]
        public void VerifySettings(int newPort, string token, string expected)
        {
            Load();
            var settings = ViewModel();
            settings.Port = newPort;
            settings.Token = token;
            Assert.That(settings.VerifySettings(out var errors), Is.EqualTo(expected == ""));
            Assert.That(string.Join("|", errors), Is.EqualTo(expected));
        }

        [Test]
        public void ClientConfigurations_FollowThePortAndToken()
        {
            Load();
            var settings = ViewModel();
            var changed = new List<string>();
            settings.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
            settings.Port = 5000;
            settings.Token = "T";

            Assert.That(changed, Is.EqualTo(new[] { "Port", "Endpoint", "ClaudeCommand", "ClaudeDesktopConfig", "JsonConfig", "UrlAclCommand", "FirewallCommand", "RemoteEndpoints", "Token", "ClaudeCommand", "ClaudeDesktopConfig", "JsonConfig" }));
            Assert.That(settings.ClaudeCommand, Is.EqualTo(
                "claude mcp add --transport http --scope user playnite http://127.0.0.1:5000/mcp --header \"Authorization: Bearer T\""));
            Assert.That(Json.Parse(settings.JsonConfig).Compact(), Is.EqualTo(
                "{\"mcpServers\":{\"playnite\":{\"url\":\"http://127.0.0.1:5000/mcp\",\"headers\":{\"Authorization\":\"Bearer T\"}}}}"));
            Assert.That(Json.Parse(settings.ClaudeDesktopConfig).Compact(), Is.EqualTo(
                "{\"mcpServers\":{\"playnite\":{\"command\":\"npx\",\"args\":[\"-y\",\"mcp-remote\",\"http://127.0.0.1:5000/mcp\",\"--header\",\"Authorization:${AUTH_HEADER}\"],\"env\":{\"AUTH_HEADER\":\"Bearer T\"}}}}"));
        }

        [Test]
        public void PlainTextTokenFromAnEarlierVersion_IsEncryptedOnLoad()
        {
            data.Write(ConfigPath, "{\"Enabled\":true,\"Port\":" + port + ",\"Token\":\"legacy-token\",\"AllowModifications\":false}");
            plugin = new PlayniteMcpPlugin(playnite.Api);

            Assert.That(SavedText(), Does.Not.Contain("legacy-token"));
            Assert.That(SavedToken(), Is.EqualTo("legacy-token"));
            Assert.That(SavedReadOnlyToken(), Does.Match("^[A-Za-z0-9_-]{43}$"));
            plugin.OnApplicationStarted(null);
            Rpc(port, "legacy-token", "{\"id\":1,\"method\":\"ping\"}");
        }

        [Test]
        public void PlainTextTokenNextToAnEncryptedOne_IsNeverAdopted()
        {
            // Someone who can write config.json corrupts the encrypted token and plants one they know.
            data.Write(ConfigPath, "{\"Port\":" + port + ",\"Token\":\"planted\",\"ProtectedToken\":\"AQAAAG5vdCByZWFsbHk=\"}");
            plugin = new PlayniteMcpPlugin(playnite.Api);
            Assert.That(SavedToken(), Is.Not.EqualTo("planted").And.Match("^[A-Za-z0-9_-]{43}$"));
            Assert.That(SavedText(), Does.Not.Contain("planted"));
        }

        [Test]
        public void TokenThatCannotBeDecrypted_IsReplaced()
        {
            // As if config.json was copied from another Windows user or PC.
            data.Write(ConfigPath, "{\"Port\":" + port + ",\"ProtectedToken\":\"AQAAAG5vdCByZWFsbHk=\",\"ProtectedReadOnlyToken\":\"not base64!\"}");
            plugin = new PlayniteMcpPlugin(playnite.Api);
            Assert.That(SavedToken(), Does.Match("^[A-Za-z0-9_-]{43}$"));
            Assert.That(SavedReadOnlyToken(), Does.Match("^[A-Za-z0-9_-]{43}$"));
        }

        [Test]
        public void ReadOnlyToken_ReadsButNeverWritesEvenWhenWritesAreAllowed()
        {
            var game = playnite.Game("G");
            var call = "{\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"set_favorite\",\"arguments\":{\"ids\":[\"" + game.Id + "\"],\"favorite\":true}}}";
            Load(writes: true);
            plugin.OnApplicationStarted(null);

            Assert.That((string)Rpc(port, "ro", "{\"id\":1,\"method\":\"initialize\"}")["result"]["instructions"], Does.EndWith("write tools will refuse to run."));
            var tools = Rpc(port, "ro", "{\"id\":1,\"method\":\"tools/list\"}")["result"]["tools"];
            Assert.That(tools.Count(t => ((string)t["description"]).StartsWith("[Disabled: this connection uses the read-only access token.]")), Is.EqualTo(26));
            Assert.That((bool)Rpc(port, "ro", "{\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"get_library_stats\"}}")["result"]["isError"], Is.False);

            var refused = Rpc(port, "ro", call)["result"];
            Assert.That((bool)refused["isError"], Is.True);
            Assert.That((string)refused["content"][0]["text"], Is.EqualTo(McpHandler.ReadOnlyAccessMessage));
            Assert.That(game.Favorite, Is.False);

            Assert.That((bool)Rpc(port, "tok", call)["result"]["isError"], Is.False);
            Assert.That(game.Favorite, Is.True);
        }

        [Test]
        public void WriteQueuedWhileModificationsAreTurnedOff_DoesNotRun()
        {
            var game = playnite.Game("G");
            var call = "{\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"set_favorite\",\"arguments\":{\"ids\":[\"" + game.Id + "\"],\"favorite\":true}}}";
            Load(writes: true);
            plugin.OnApplicationStarted(null);
            var settings = ViewModel();

            using (var release = new System.Threading.ManualResetEventSlim())
            {
                // The UI thread is busy; the user saves settings with modifications off while the write waits for it.
                UiThread.Dispatcher.BeginInvoke(new Action(() =>
                {
                    release.Wait(10000);
                    settings.AllowModifications = false;
                    settings.EndEdit();
                }));
                var write = System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        return Http.Send($"http://127.0.0.1:{port}/mcp", HttpMethod.Post, call, ("Authorization", "Bearer tok")).Text();
                    }
                    catch (HttpRequestException)
                    {
                        // The restart may cut the connection; what matters is that nothing changed.
                        return null;
                    }
                });
                System.Threading.Thread.Sleep(1000);
                release.Set();

                var reply = write.Result;
                // The write was queued at Send priority before this, so it has run once the UI thread reaches idle.
                UiThread.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                Assert.That(game.Favorite, Is.False);
                if (reply != null)
                {
                    Assert.That(reply, Does.Contain("was restarted"));
                }
            }
        }

        [Test]
        public void ChangeLimit_IsSavedAndWritesAreJournalled()
        {
            var game = playnite.Game("G");
            Load(writes: true);
            var settings = ViewModel();
            settings.MaxChangesPerHour = 1;
            settings.EndEdit();
            Assert.That(Saved().MaxChangesPerHour, Is.EqualTo(1));

            var call = "{\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"set_favorite\",\"arguments\":{\"ids\":[\"" + game.Id + "\"],\"favorite\":%V%}}}";
            Assert.That((bool)Rpc(port, "tok", call.Replace("%V%", "true"))["result"]["isError"], Is.False);
            var refused = Rpc(port, "tok", call.Replace("%V%", "false"))["result"];
            Assert.That((string)refused["content"][0]["text"], Does.StartWith("No more changes are allowed in the next hour (limit 1 per hour"));

            // Restarting the server (saving settings) must not reset the hourly budget.
            settings.EndEdit();
            Assert.That((string)Rpc(port, "tok", call.Replace("%V%", "false"))["result"]["content"][0]["text"], Does.StartWith("No more changes are allowed in the next hour"));

            var journal = File.ReadAllLines(Path.Combine(data.Path, @"91541e68-421b-45d8-9e16-aa33d1ff269b\changes.jsonl"));
            Assert.That(journal, Has.Length.EqualTo(1));
            Assert.That((bool)Json.Parse(journal[0])["after"], Is.True);
        }

        [TestCase(-1, "Changes per hour must be between 0 (no limit) and 100000.")]
        [TestCase(0, "")]
        [TestCase(100001, "Changes per hour must be between 0 (no limit) and 100000.")]
        public void VerifySettings_ChangeLimit(int limit, string expected)
        {
            Load();
            var settings = ViewModel();
            settings.MaxChangesPerHour = limit;
            settings.VerifySettings(out var errors);
            Assert.That(string.Join("|", errors), Is.EqualTo(expected));
        }

        [Test]
        public void SettingsView_Loads()
        {
            Load();
            UiThread.Dispatcher.Invoke(() => Assert.That(plugin.GetSettingsView(false), Is.InstanceOf<McpSettingsView>()));
        }
        [Test]
        public void ListenAddress_DefaultsToThisPc_AndABadStoredOneFallsBackToIt()
        {
            plugin = new PlayniteMcpPlugin(playnite.Api);
            Assert.That(ViewModel().ListenAddress, Is.EqualTo("127.0.0.1"));
            plugin = null;

            // Never to every interface: an address that is not valid any more means this PC only.
            Load(listenAddress: "not-an-address");
            Assert.That(ViewModel().ListenAddress, Is.EqualTo("127.0.0.1"));
            plugin.OnApplicationStarted(null);
            Assert.That(ViewModel().Status, Is.EqualTo($"Running at http://127.0.0.1:{port}/mcp."));
            Rpc(port, "tok", "{\"id\":1,\"method\":\"tools/list\"}");
        }

        [Test]
        public void ListenAddress_IsCheckedNormalizedAndSaved()
        {
            Load();
            var settings = ViewModel();
            Assert.That(settings.IsRemote, Is.False);

            settings.ListenAddress = "1.2";
            Assert.That(settings.VerifySettings(out var errors), Is.False);
            Assert.That(errors, Has.Some.StartsWith("Listen addresses must be"));

            var changed = new List<string>();
            settings.PropertyChanged += (s, e) => changed.Add(e.PropertyName);
            settings.ListenAddress = "100.64.0.7";
            Assert.That(changed, Does.Contain("UrlAclCommand").And.Contain("FirewallCommand").And.Contain("RemoteEndpoints"));
            Assert.That(settings.IsRemote, Is.True);
            // This PC keeps using 127.0.0.1, which is always served; other machines use the added address.
            Assert.That(settings.Endpoint, Is.EqualTo($"http://127.0.0.1:{port}/mcp"));
            Assert.That(settings.RemoteEndpoints, Is.EqualTo($"http://100.64.0.7:{port}/mcp"));
            Assert.That(settings.UrlAclCommand.Split(new[] { Environment.NewLine }, StringSplitOptions.None).Select(c => c.Split(' ')[4]),
                Is.EqualTo(new[] { $"url=http://127.0.0.1:{port}/", $"url=http://100.64.0.7:{port}/" }));
            Assert.That(settings.FirewallCommand, Does.EndWith("-RemoteAddress 100.64.0.0/10"));
            settings.AllowRemoteFullAccess = true;
            settings.EndEdit();
            Assert.That(Saved().ListenAddress, Is.EqualTo("127.0.0.1, 100.64.0.7"));
            Assert.That(Saved().AllowRemoteFullAccess, Is.True);

            settings.BeginEdit();
            settings.ListenAddress = " LOCALHOST ";
            Assert.That(settings.VerifySettings(out _), Is.True);
            settings.EndEdit();
            Assert.That(Saved().ListenAddress, Is.EqualTo("127.0.0.1"));
        }

        [Test]
        public void ListeningOnEveryInterface_RunsOrSaysWhichReservationIsMissing()
        {
            Load();
            plugin.OnApplicationStarted(null);
            var settings = ViewModel();
            settings.ListenAddress = "*";
            settings.EndEdit();

            // Without administrator rights Windows refuses the wildcard until it is reserved, and this PC keeps working;
            // as administrator (CI) it runs on every interface.
            if (ViewModel().Status.Contains("Not listening"))
            {
                Assert.That(ViewModel().Status, Does.StartWith($"Running at http://127.0.0.1:{port}/mcp. Not listening on every interface:")
                    .And.Contain("netsh http add urlacl url=http://+:" + port + "/"));
                playnite.Api.Notifications.Received().Add(Arg.Is<NotificationMessage>(n => n.Id == "PlayniteMcp_ListenWarning"));
            }
            else
            {
                Assert.That(ViewModel().Status, Is.EqualTo(
                    $"Running at http://127.0.0.1:{port}/mcp. Reachable from other machines at every network address of this PC, port {port}."));
            }

            Rpc(port, "tok", "{\"id\":1,\"method\":\"tools/list\"}");

            Assert.That(Saved().ListenAddress, Is.EqualTo("*"));
        }

    }
}
