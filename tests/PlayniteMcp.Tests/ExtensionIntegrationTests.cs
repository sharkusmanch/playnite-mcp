using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Playnite.SDK;
using Playnite.SDK.Plugins;
using PlayniteMcp.Mcp;
using PlayniteMcp.Tools;

namespace PlayniteMcp.Tests
{
    /// <summary>An extension with the integration contract's two methods, like Graphics Profiles. Shares no types with Playnite MCP.</summary>
    public class IntegrationPlugin : GenericPlugin
    {
        private readonly Guid id = Guid.NewGuid();

        public IntegrationPlugin(IPlayniteAPI api, string descriptor = null) : base(api)
        {
            Descriptor = () => descriptor ?? Standard;
        }

        public override Guid Id => id;

        public const string Standard = @"{
            'contract': 1, 'namespace': 'graphics_profiles', 'title': 'Graphics Profiles',
            'tools': [
                { 'name': 'status', 'description': 'Shows a profile.', 'access': 'read',
                  'inputSchema': { 'type': 'object', 'properties': { 'app': { 'type': 'integer' } } } },
                { 'name': 'import', 'description': 'Imports values.', 'access': 'write',
                  'inputSchema': { 'type': 'object', 'properties': { 'values': { 'type': 'object' } }, 'required': ['values'] } }
            ] }";

        public Func<string> Descriptor;
        public Func<string, string, string> Body = (tool, args) => "{\"tool\":\"" + tool + "\"}";
        public List<(string Tool, string Arguments, Thread Thread)> Calls = new List<(string, string, Thread)>();

        public string GetMcpIntegration() => Descriptor();

        public string InvokeMcpTool(string tool, string argumentsJson)
        {
            lock (Calls)
            {
                Calls.Add((tool, argumentsJson, Thread.CurrentThread));
            }

            return Body(tool, argumentsJson);
        }
    }

    /// <summary>Has GetMcpIntegration but no InvokeMcpTool.</summary>
    public class HalfIntegrationPlugin : GenericPlugin
    {
        public HalfIntegrationPlugin(IPlayniteAPI api) : base(api) { }

        public override Guid Id { get; } = Guid.NewGuid();

        public string GetMcpIntegration() => IntegrationPlugin.Standard;
    }

    /// <summary>Has both names with the wrong signatures.</summary>
    public class WrongSignaturePlugin : GenericPlugin
    {
        public WrongSignaturePlugin(IPlayniteAPI api) : base(api) { }

        public override Guid Id { get; } = Guid.NewGuid();

        public object GetMcpIntegration() => IntegrationPlugin.Standard;

        public string InvokeMcpTool(string tool, string argumentsJson) => "{}";
    }

    /// <summary>Has InvokeMcpTool with the wrong parameters.</summary>
    public class WrongInvokePlugin : GenericPlugin
    {
        public WrongInvokePlugin(IPlayniteAPI api) : base(api) { }

        public override Guid Id { get; } = Guid.NewGuid();

        public string GetMcpIntegration() => IntegrationPlugin.Standard;

        public string InvokeMcpTool(string tool, JObject arguments) => "{}";
    }

    /// <summary>The methods exist but are static, so not part of the contract.</summary>
    public class StaticIntegrationPlugin : GenericPlugin
    {
        public StaticIntegrationPlugin(IPlayniteAPI api) : base(api) { }

        public override Guid Id { get; } = Guid.NewGuid();

        public static string GetMcpIntegration() => IntegrationPlugin.Standard;

        public static string InvokeMcpTool(string tool, string argumentsJson) => "{}";
    }

    public class ExtensionIntegrationDiscoveryTests
    {
        private static readonly string[] BuiltIn = { "search_games", "get_game", "list_extension_integrations" };

        private FakePlaynite playnite;

        [SetUp]
        public void SetUp() => playnite = new FakePlaynite();

        [TearDown]
        public void TearDown() => playnite.Dispose();

        private ExtensionIntegrations Discover(params Plugin[] plugins) => Discover(BuiltIn, plugins);

        private ExtensionIntegrations Discover(string[] reserved, params Plugin[] plugins)
        {
            var integrations = new ExtensionIntegrations(() => plugins, discoveryTimeout: TimeSpan.FromMilliseconds(500));
            integrations.Start(reserved);
            return integrations;
        }

        private IntegrationPlugin With(string descriptor) => new IntegrationPlugin(playnite.Api, descriptor);

        private static string Skipped(ExtensionIntegrations integrations)
        {
            Assert.That(integrations.Result.Integrations, Is.Empty);
            return integrations.Result.Skipped.Single().Reason;
        }

        private static string Descriptor(string tools, string ns = "graphics_profiles") =>
            "{'contract':1,'namespace':'" + ns + "','title':'GP','tools':[" + tools + "]}";

        private static string Tool(string name, string access = "read") =>
            "{'name':'" + name + "','description':'Does " + name + ".','access':'" + access + "','inputSchema':{'type':'object'}}";

        [Test]
        public void ValidDescriptor_GivesNamespacedTools()
        {
            var integrations = Discover(new IntegrationPlugin(playnite.Api));
            var found = integrations.Result.Integrations.Single();
            Assert.That((found.Namespace, found.Title), Is.EqualTo(("graphics_profiles", "Graphics Profiles")));
            Assert.That(integrations.Tools.Select(t => t.Name), Is.EqualTo(new[] { "graphics_profiles_status", "graphics_profiles_import" }));
            Assert.That(integrations.Tools[0], Is.Not.InstanceOf<IMcpWriteTool>());
            Assert.That(integrations.Tools[1], Is.InstanceOf<IMcpIntegrationWriteTool>());
            Assert.That(integrations.Tools[0].Description, Is.EqualTo("From the Graphics Profiles extension: Shows a profile."));
            Assert.That((string)integrations.Tools[1].InputSchema["required"][0], Is.EqualTo("values"));
            Assert.That(integrations.Result.Skipped, Is.Empty);
            Assert.That(integrations.Instructions, Does.Contain("Graphics Profiles (graphics_profiles_*)"));
        }

        [Test]
        public void ExtensionsWithoutTheMethods_AreIgnored()
        {
            var integrations = Discover(new MenuPlugin(playnite.Api), new StaticIntegrationPlugin(playnite.Api));
            Assert.That(integrations.Result.Integrations, Is.Empty);
            Assert.That(integrations.Result.Skipped, Is.Empty);
            Assert.That(integrations.Instructions, Is.Empty);
        }

        [Test]
        public void NotStarted_HasNoTools() =>
            Assert.That(new ExtensionIntegrations(() => new Plugin[] { new IntegrationPlugin(playnite.Api) }).Tools, Is.Empty);

        [Test]
        public void HalfTheContract_IsSkippedWithTheReason()
        {
            Assert.That(Skipped(Discover(new HalfIntegrationPlugin(playnite.Api))), Does.Contain("no public method 'string InvokeMcpTool(string tool, string argumentsJson)'"));
            Assert.That(Skipped(Discover(new WrongSignaturePlugin(playnite.Api))), Does.Contain("no public method 'string GetMcpIntegration()'"));
            Assert.That(Skipped(Discover(new WrongInvokePlugin(playnite.Api))), Does.Contain("InvokeMcpTool"));
        }

        [Test]
        public void DescriptorThatThrows_IsSkipped_AndOthersStillLoad()
        {
            var broken = With(null);
            broken.Descriptor = () => throw new NotImplementedException("not yet");
            var good = With(Descriptor(Tool("status"), ns: "other"));
            var integrations = Discover(broken, good);
            Assert.That(integrations.Result.Skipped.Single().Reason, Is.EqualTo("GetMcpIntegration threw System.NotImplementedException: not yet"));
            Assert.That(integrations.Tools.Single().Name, Is.EqualTo("other_status"));
        }

        [Test]
        public void DescriptorThatHangs_IsSkippedAfterTheTimeout()
        {
            using (var release = new ManualResetEventSlim())
            {
                var slow = With(null);
                slow.Descriptor = () => { release.Wait(10000); return IntegrationPlugin.Standard; };
                Assert.That(Skipped(Discover(slow)), Is.EqualTo("GetMcpIntegration did not return within 0.5 seconds."));
                release.Set();
            }
        }

        [Test]
        public void ExtensionsAreAskedAtOnce_SoHungOnesCostTheTimeoutOnce()
        {
            using (var release = new ManualResetEventSlim())
            {
                var hung = Enumerable.Range(0, 4).Select(_ =>
                {
                    var p = With(null);
                    p.Descriptor = () => { release.Wait(10000); return IntegrationPlugin.Standard; };
                    return (Plugin)p;
                }).ToArray();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var integrations = Discover(hung);
                Assert.That(integrations.Result.Skipped, Has.Count.EqualTo(4));
                Assert.That(watch.ElapsedMilliseconds, Is.LessThan(1500), "4 x 0.5 s one after another would take 2 s");
                release.Set();
            }
        }

        [Test]
        public void ADescriptorCallThatHung_IsNotRepeatedOnTheNextStart()
        {
            using (var release = new ManualResetEventSlim())
            {
                var asked = 0;
                var slow = With(null);
                slow.Descriptor = () => { Interlocked.Increment(ref asked); release.Wait(10000); return IntegrationPlugin.Standard; };
                Assert.That(Skipped(Discover(slow)), Does.Contain("did not return"));
                Assert.That(Skipped(Discover(slow)), Does.Contain("did not return"));
                Assert.That(asked, Is.EqualTo(1));

                // Once it has answered, the next start uses a fresh answer.
                release.Set();
                Thread.Sleep(100);
                Assert.That(Discover(slow).Tools, Has.Count.EqualTo(2));
            }
        }

        [TestCase("Line one\nline two")]
        [TestCase("A title that is much too long to be used in every tool description and the instructions")]
        [TestCase("   ")]
        public void UnusableTitles_FallBackToTheExtensionName(string title)
        {
            var plugin = With(null);
            plugin.Descriptor = () => new JObject { ["contract"] = 1, ["namespace"] = "abc", ["title"] = title, ["tools"] = new JArray() }.ToString();
            var found = Discover(plugin).Result.Integrations.Single();
            Assert.That(found.Title, Is.EqualTo(found.ExtensionName));
        }

        [TestCase(null, "GetMcpIntegration returned null.")]
        [TestCase("", "the descriptor is not valid JSON")]
        [TestCase("{'contract':1,", "the descriptor is not valid JSON")]
        [TestCase("{'contract':1} {}", "the descriptor is not valid JSON")]
        [TestCase("[1]", "the descriptor is not a JSON object.")]
        [TestCase("{'namespace':'abc','tools':[]}", "the descriptor has no 'contract'.")]
        [TestCase("{'contract':'1','namespace':'abc','tools':[]}", "'contract' must be an integer, not \"1\".")]
        [TestCase("{'contract':1.0,'namespace':'abc','tools':[]}", "'contract' must be an integer")]
        [TestCase("{'contract':2,'namespace':'abc','tools':[]}", "contract 2 is not supported; this version of Playnite MCP supports contract 1.")]
        [TestCase("{'contract':1,'tools':[]}", "the descriptor has no 'namespace' string.")]
        [TestCase("{'contract':1,'namespace':'Graphics','tools':[]}", "namespace 'Graphics' must match")]
        [TestCase("{'contract':1,'namespace':'g','tools':[]}", "namespace 'g' must match")]
        [TestCase("{'contract':1,'namespace':'1abc','tools':[]}", "namespace '1abc' must match")]
        [TestCase("{'contract':1,'namespace':'a-b','tools':[]}", "namespace 'a-b' must match")]
        [TestCase("{'contract':1,'namespace':'abc\\n','tools':[]}", "must match")]
        [TestCase("{'contract':1,'namespace':'abcdefghijklmnopqrstuvwxyz012345','tools':[]}", "must match")]
        [TestCase("{'contract':1,'namespace':'abc'}", "the descriptor has no 'tools' array.")]
        [TestCase("{'contract':1,'namespace':'abc','tools':{}}", "the descriptor has no 'tools' array.")]
        public void InvalidDescriptor_IsSkippedWithTheReason(string descriptor, string reason)
        {
            var plugin = With(null);
            plugin.Descriptor = () => descriptor?.Replace('\'', '"');
            Assert.That(Skipped(Discover(plugin)), Does.Contain(reason));
        }

        [Test]
        public void TitleIsOptional_AndUnknownFieldsAreIgnored()
        {
            var integrations = Discover(With("{'contract':1,'namespace':'abc','future':true,'tools':[]}"));
            var found = integrations.Result.Integrations.Single();
            Assert.That(found.Title, Is.EqualTo(found.ExtensionName), "falls back to the extension's name");
            Assert.That(found.Tools, Is.Empty);
        }

        [Test]
        public void LongestNames_AreAccepted()
        {
            var ns = "a" + new string('b', 30);
            var name = "c" + new string('d', 30);
            var integrations = Discover(With(Descriptor(Tool(name), ns)));
            Assert.That(integrations.Tools.Single().Name, Has.Length.EqualTo(63));
        }

        [Test]
        public void BadTools_AreSkippedOneByOne()
        {
            var tools = string.Join(",",
                "5",
                "{'description':'x','access':'read','inputSchema':{'type':'object'}}",
                Tool("Status"),
                Tool("status-two"),
                Tool("abcdefghijklmnopqrstuvwxyz012345"),
                Tool("status"),
                Tool("status", "write"),
                "{'name':'nodesc','access':'read','inputSchema':{'type':'object'}}",
                "{'name':'blank','description':'  ','access':'read','inputSchema':{'type':'object'}}",
                Tool("upper", "Write"),
                Tool("admin", "admin"),
                "{'name':'noaccess','description':'x','inputSchema':{'type':'object'}}",
                "{'name':'noschema','description':'x','access':'read'}",
                "{'name':'arrayschema','description':'x','access':'read','inputSchema':{'type':'array'}}",
                Tool("import", "write"));
            var found = Discover(With(Descriptor(tools))).Result.Integrations.Single();

            Assert.That(found.Tools.Select(t => t.Name), Is.EqualTo(new[] { "graphics_profiles_status", "graphics_profiles_import" }));
            Assert.That(found.SkippedTools.Select(s => s.Key + ": " + s.Value), Is.EqualTo(new[]
            {
                "#1: is not a JSON object.",
                "#2: has no 'name' string.",
                "Status: the name must match ^[a-z][a-z0-9_]{0,30}$.",
                "status-two: the name must match ^[a-z][a-z0-9_]{0,30}$.",
                "abcdefghijklmnopqrstuvwxyz012345: the name must match ^[a-z][a-z0-9_]{0,30}$.",
                "status: the descriptor lists this name more than once.",
                "nodesc: has no 'description'.",
                "blank: has no 'description'.",
                "upper: unknown access 'Write' (expected 'read' or 'write').",
                "admin: unknown access 'admin' (expected 'read' or 'write').",
                "noaccess: has no 'access' ('read' or 'write').",
                "noschema: 'inputSchema' must be a JSON Schema object with \"type\": \"object\".",
                "arrayschema: 'inputSchema' must be a JSON Schema object with \"type\": \"object\"."
            }));
        }

        [TestCase("oneOf")]
        [TestCase("anyOf")]
        [TestCase("allOf")]
        public void TopLevelCombinatorsInTheSchema_SkipTheTool(string keyword)
        {
            var schema = "{'type':'object','properties':{'app':{'type':'integer'},'playnite_id':{'type':'string'}}," +
                "'" + keyword + "':[{'required':['app']},{'required':['playnite_id']}]}";
            var tools = Tool("ok") + ",{'name':'status','description':'Shows a profile.','access':'read','inputSchema':" + schema + "}";
            var found = Discover(With(Descriptor(tools))).Result.Integrations.Single();
            Assert.That(found.Tools.Select(t => t.Name), Is.EqualTo(new[] { "graphics_profiles_ok" }));
            Assert.That(found.SkippedTools.Single(), Is.EqualTo(new KeyValuePair<string, string>("status",
                "'inputSchema' can't use oneOf/anyOf/allOf at the top level (Claude's API rejects such tools); " +
                "describe alternatives in property descriptions and check them in InvokeMcpTool.")));
        }

        [Test]
        public void CombinatorsInsideProperties_AreAllowed()
        {
            var schema = "{'type':'object','properties':{" +
                "'target':{'oneOf':[{'type':'integer'},{'type':'string'}],'description':'App id or game id.'}," +
                "'values':{'type':'object','additionalProperties':{'anyOf':[{'type':'string'},{'type':'number'}]}}," +
                "'mode':{'allOf':[{'type':'string'},{'enum':['a','b']}]}}}";
            var tools = "{'name':'status','description':'Shows a profile.','access':'read','inputSchema':" + schema + "}";
            var found = Discover(With(Descriptor(tools))).Result.Integrations.Single();
            Assert.That(found.Tools.Single().Name, Is.EqualTo("graphics_profiles_status"));
            Assert.That(found.SkippedTools, Is.Empty);
            Assert.That(found.Tools.Single().InputSchema["properties"]["target"]["oneOf"], Is.Not.Null, "passed on unchanged");
        }

        [Test]
        public void NamesOfBuiltInTools_AreSkipped()
        {
            var found = Discover(With(Descriptor(Tool("games") + "," + Tool("ok"), ns: "search"))).Result.Integrations.Single();
            Assert.That(found.Tools.Single().Name, Is.EqualTo("search_ok"));
            Assert.That(found.SkippedTools.Single().Value, Is.EqualTo("'search_games' is the name of a built-in tool."));
        }

        [Test]
        public void ToolNameCollisionAcrossIntegrations_IsSkipped_FirstOneWins()
        {
            // "ab_cd" + "c" and "ab" + "cd_c" both make ab_cd_c.
            var first = With(Descriptor(Tool("c"), ns: "ab_cd"));
            var second = With(Descriptor(Tool("cd_c"), ns: "ab"));
            var integrations = Discover(first, second);
            Assert.That(integrations.Tools.Select(t => t.Name), Is.EqualTo(new[] { "ab_cd_c" }));
            Assert.That(integrations.Result.Integrations[1].SkippedTools.Single().Value, Does.StartWith("'ab_cd_c' is already a tool of"));
        }

        [Test]
        public void SecondIntegrationWithTheSameNamespace_IsSkipped()
        {
            var integrations = Discover(new IntegrationPlugin(playnite.Api), new IntegrationPlugin(playnite.Api));
            Assert.That(integrations.Result.Integrations, Has.Count.EqualTo(1));
            Assert.That(integrations.Result.Skipped.Single().Reason, Does.StartWith("namespace 'graphics_profiles' is already used by"));
        }

        [Test]
        public void TheSamePluginListedTwice_IsReadOnce()
        {
            var plugin = new IntegrationPlugin(playnite.Api);
            var integrations = Discover(plugin, plugin);
            Assert.That(integrations.Result.Integrations, Has.Count.EqualTo(1));
            Assert.That(integrations.Result.Skipped, Is.Empty);
        }

        [Test]
        public void ListTool_ShowsIntegrationsAndSkipped()
        {
            var broken = With("{'contract':9,'namespace':'abc','tools':[]}".Replace('\'', '"'));
            var good = With(Descriptor(Tool("status") + "," + Tool("import", "write") + "," + Tool("bad", "x")));
            var integrations = Discover(good, broken);

            var result = new ListExtensionIntegrationsTool(integrations, allowWrites: true, allowIntegrations: false).Run();
            var row = result["integrations"].Single();
            Assert.That((string)row["namespace"], Is.EqualTo("graphics_profiles"));
            Assert.That((string)row["title"], Is.EqualTo("GP"));
            Assert.That(row["tools"].Select(t => (string)t["name"] + ":" + (string)t["access"]), Is.EqualTo(new[] { "graphics_profiles_status:read", "graphics_profiles_import:write" }));
            Assert.That((string)row["skipped_tools"][0]["tool"], Is.EqualTo("bad"));
            Assert.That((string)result["skipped"][0]["reason"], Does.StartWith("contract 9 is not supported"));
            Assert.That((bool)result["write_tools_enabled"], Is.False);
            Assert.That((string)result["note"], Does.Contain("\"Allow extension integrations\"").And.Not.Contain("\"Allow modifications\""));
            Assert.That((int)result["contract"], Is.EqualTo(1));

            var none = new ListExtensionIntegrationsTool(Discover(), allowWrites: true, allowIntegrations: true).Run();
            Assert.That((string)none["note"], Is.EqualTo("No extension offers an integration."));
            Assert.That((bool)none["write_tools_enabled"], Is.True);
        }
    }

    public class ExtensionIntegrationCallTests
    {
        private FakePlaynite playnite;
        private TempDir dir;
        private string journal;
        private WriteGate gate;
        private IntegrationPlugin plugin;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            dir = new TempDir();
            journal = Path.Combine(dir.Path, "changes.jsonl");
            gate = new WriteGate(new ChangeBudget(10), journal);
            plugin = new IntegrationPlugin(playnite.Api);
        }

        [TearDown]
        public void TearDown()
        {
            playnite.Dispose();
            dir.Dispose();
        }

        private ExtensionIntegrations Integrations(TimeSpan? timeout = null, WriteGate withGate = null)
        {
            var integrations = new ExtensionIntegrations(() => new Plugin[] { plugin }, withGate ?? gate, callTimeout: timeout);
            integrations.Start(new[] { "search_games" });
            return integrations;
        }

        private McpHandler Handler(ExtensionIntegrations integrations, bool writes = true, bool allowIntegrations = true) =>
            new McpHandler("1.0.0", "Base.", writes, new IMcpTool[] { new StubTool() }, allowExtensionIntegrations: allowIntegrations, extraTools: integrations);

        private static JObject Call(McpHandler handler, string tool, string arguments = "{}", bool canWrite = true) =>
            (JObject)handler.Handle(Json.Parse("{'id':1,'method':'tools/call','params':{'name':'" + tool + "','arguments':" + arguments + "}}"), canWrite)["result"];

        private static string Text(JObject result) => (string)result["content"][0]["text"];

        private List<JObject> Journal() => File.Exists(journal) ? File.ReadAllLines(journal).Select(Json.Parse).ToList() : new List<JObject>();

        [Test]
        public void Arguments_ArePassedAsJsonText_AndTheResultComesBackAsCompactJson()
        {
            const string answer = "{ \"when\": \"2026-12-17T10:00:00+01:00\",  \"ratio\": 1.50, \"list\": [ ] }";
            plugin.Body = (tool, args) => answer;
            var handler = Handler(Integrations());

            // Unknown arguments are the extension's business: no "Unknown argument" check.
            var result = Call(handler, "graphics_profiles_status", "{'app':123,'since':'2026-12-17T10:00:00+01:00','extra':{'x':[1,2]}}");
            Assert.That((bool)result["isError"], Is.False);
            Assert.That(Text(result), Is.EqualTo("{\"when\":\"2026-12-17T10:00:00+01:00\",\"ratio\":1.5,\"list\":[]}"), "dates stay text");
            var call = plugin.Calls.Single();
            Assert.That(call.Tool, Is.EqualTo("status"), "the extension gets its own name, without the namespace");
            Assert.That(call.Arguments, Is.EqualTo("{\"app\":123,\"since\":\"2026-12-17T10:00:00+01:00\",\"extra\":{\"x\":[1,2]}}"));
        }

        [Test]
        public void MissingArguments_ArePassedAsAnEmptyObject()
        {
            var handler = Handler(Integrations());
            handler.Handle(Json.Parse("{'id':1,'method':'tools/call','params':{'name':'graphics_profiles_status'}}"));
            Assert.That(plugin.Calls.Single().Arguments, Is.EqualTo("{}"));
        }

        [Test]
        public void Calls_RunOffTheUiThread_EvenWhenMadeFromIt()
        {
            var tool = Integrations().Tools[0];
            UiThread.Dispatcher.Invoke(() => tool.Execute(new JObject()));
            tool.Execute(new JObject());
            Assert.That(plugin.Calls.Select(c => c.Thread), Has.None.EqualTo(UiThread.Dispatcher.Thread));
            Assert.That(plugin.Calls.Select(c => c.Thread), Has.None.EqualTo(Thread.CurrentThread));
        }

        private static IEnumerable<TestCaseData> RefusalCases()
        {
            yield return new TestCaseData(new ArgumentException("No profile for app 123.")).Returns("No profile for app 123.");
            yield return new TestCaseData(new ArgumentNullException("app", "app is required.")).Returns("app is required." + Environment.NewLine + "Parameter name: app");
            yield return new TestCaseData(new InvalidOperationException("The game is running.")).Returns("The game is running.");
            yield return new TestCaseData(new ObjectDisposedException("profile", "Locked.")).Returns("Locked." + Environment.NewLine + "Object name: 'profile'.");
            yield return new TestCaseData(new TargetInvocationException(new InvalidOperationException("Wrapped."))).Returns("Wrapped.");
        }

        [TestCaseSource(nameof(RefusalCases))]
        public string ArgumentAndInvalidOperationExceptions_BecomeToolErrorsWithTheirMessage(Exception thrown)
        {
            plugin.Body = (tool, args) => throw thrown;
            var result = Call(Handler(Integrations()), "graphics_profiles_status");
            Assert.That((bool)result["isError"], Is.True);
            return Text(result);
        }

        [Test]
        public void OtherExceptions_BecomeAGenericErrorNamingTheType()
        {
            plugin.Body = (tool, args) => throw new IOException("C:\\secret\\path is locked");
            var result = Call(Handler(Integrations()), "graphics_profiles_status");
            Assert.That((bool)result["isError"], Is.True);
            Assert.That(Text(result), Is.EqualTo("The Graphics Profiles extension failed with System.IO.IOException. Playnite's extensions.log has the details."));

            plugin.Body = (tool, args) => throw new TargetInvocationException(new NullReferenceException());
            Assert.That(Text(Call(Handler(Integrations()), "graphics_profiles_status")), Does.Contain("System.NullReferenceException"));
        }

        [Test]
        public void NullOrInvalidResults_AreToolErrors()
        {
            plugin.Body = (tool, args) => null;
            Assert.That(Text(Call(Handler(Integrations()), "graphics_profiles_status")), Is.EqualTo("The Graphics Profiles extension returned no result."));
            plugin.Body = (tool, args) => "{not json";
            var result = Call(Handler(Integrations()), "graphics_profiles_status");
            Assert.That((bool)result["isError"], Is.True);
            Assert.That(Text(result), Is.EqualTo("The Graphics Profiles extension returned a result that is not valid JSON."));
        }

        [Test]
        public void LenientJson_IsPassedOnAsStrictJson()
        {
            plugin.Body = (tool, args) => "/* lead */ {'a':1, /* inside */ b:['x']} // tail";
            Assert.That(Text(Call(Handler(Integrations()), "graphics_profiles_status")), Is.EqualTo("{\"a\":1,\"b\":[\"x\"]}"));
        }

        [TestCase("{\"a\":NaN}")]
        [TestCase("[Infinity]")]
        [TestCase("new Date(1)")]
        [TestCase("{\"a\":undefined}")]
        [TestCase("/* only a comment */")]
        [TestCase("{} {}")]
        public void ValuesThatAreNotJson_AreRefused(string answer)
        {
            plugin.Body = (tool, args) => answer;
            Assert.That(Text(Call(Handler(Integrations()), "graphics_profiles_status")), Is.EqualTo("The Graphics Profiles extension returned a result that is not valid JSON."));
        }

        [Test]
        public void HugeResults_AreRefused()
        {
            plugin.Body = (tool, args) => "\"" + new string('x', ExtensionIntegrations.MaxResultLength) + "\"";
            Assert.That(Text(Call(Handler(Integrations()), "graphics_profiles_status")), Does.Contain("more than the 1048576 allowed"));
        }

        [Test]
        public void SlowCalls_TimeOut()
        {
            using (var release = new ManualResetEventSlim())
            {
                plugin.Body = (tool, args) => { release.Wait(10000); return "{}"; };
                var handler = Handler(Integrations(TimeSpan.FromMilliseconds(300)));
                var result = Call(handler, "graphics_profiles_status");
                Assert.That((bool)result["isError"], Is.True);
                Assert.That(Text(result), Is.EqualTo("The Graphics Profiles extension did not answer within 0.3 seconds. It may still finish; try again later."));

                // One call at a time per extension: the next one waits for the first, then gives up.
                Assert.That(Text(Call(handler, "graphics_profiles_status")), Does.StartWith("The Graphics Profiles extension is still busy with an earlier call"));
                Assert.That(plugin.Calls, Has.Count.EqualTo(1));

                release.Set();
                Assert.That(() => (bool)Call(handler, "graphics_profiles_status")["isError"], Is.False.After(3000, 50));
            }
        }

        [Test]
        public void SuccessfulWrites_AreJournaledAndCounted_ReadsAndFailuresAreNot()
        {
            plugin.Body = (tool, args) => tool == "import" ? "{\"changed\":[\"Width\"]}" : "{}";
            var handler = Handler(Integrations());
            Call(handler, "graphics_profiles_status", "{'app':1}");
            Assert.That(Journal(), Is.Empty);

            var result = Call(handler, "graphics_profiles_import", "{'app':1,'values':{'Width':'1920'}}");
            Assert.That((bool)result["isError"], Is.False);
            var entry = Journal().Single();
            Assert.That((string)entry["tool"], Is.EqualTo("graphics_profiles_import"));
            Assert.That((string)entry["integration"], Is.EqualTo("graphics_profiles"));
            Assert.That(entry["arguments"].Compact(), Is.EqualTo("{\"app\":1,\"values\":{\"Width\":\"1920\"}}"));
            Assert.That(entry["result"].Compact(), Is.EqualTo("{\"changed\":[\"Width\"]}"));
            Assert.That((string)entry["call"], Has.Length.EqualTo(12));
            Assert.That(entry["after_timeout"], Is.Null);
            Assert.That(gate.Budget.Remaining, Is.EqualTo(9));

            plugin.Body = (tool, args) => throw new InvalidOperationException("The game is running.");
            Assert.That((bool)Call(handler, "graphics_profiles_import", "{'values':{}}")["isError"], Is.True);
            Assert.That(Journal(), Has.Count.EqualTo(1));
            Assert.That(gate.Budget.Remaining, Is.EqualTo(9));

            // A journal line counts as one change after a restart, like the budget did.
            var restored = new ChangeBudget(10);
            restored.RestoreFrom(journal);
            Assert.That(restored.Remaining, Is.EqualTo(9));
        }

        [Test]
        public void LargeResults_AreLeftOutOfTheJournal()
        {
            var big = "{\"text\":\"" + new string('x', ExtensionIntegrations.MaxJournaledResult) + "\"}";
            plugin.Body = (tool, args) => big;
            Assert.That(Text(Call(Handler(Integrations()), "graphics_profiles_import", "{'values':{}}")), Is.EqualTo(big));
            var entry = Journal().Single();
            Assert.That(entry["result"], Is.Null);
            Assert.That((string)entry["result_omitted"], Is.EqualTo($"{big.Length} characters"));
        }

        [Test]
        public void WritesThatReturnInvalidJson_AreStillJournaled()
        {
            plugin.Body = (tool, args) => "done";
            var result = Call(Handler(Integrations()), "graphics_profiles_import", "{'values':{}}");
            Assert.That(Text(result), Does.Contain("not valid JSON").And.Contain("recorded in the change journal"));
            Assert.That((string)Journal().Single()["result_invalid"], Is.EqualTo("done"));
        }

        [Test]
        public void WriteThatFinishesAfterTheTimeout_IsJournaledWhenItDoes()
        {
            using (var release = new ManualResetEventSlim())
            {
                plugin.Body = (tool, args) => { release.Wait(10000); return "{\"ok\":true}"; };
                var result = Call(Handler(Integrations(TimeSpan.FromMilliseconds(200))), "graphics_profiles_import", "{'values':{}}");
                Assert.That(Text(result), Does.Contain("did not answer within 0.2 seconds").And.Contain("recorded in the change journal"));
                Assert.That(Journal(), Is.Empty);

                release.Set();
                Assert.That(() => Journal().Count, Is.EqualTo(1).After(3000, 50));
                Assert.That((bool)Journal()[0]["after_timeout"], Is.True);
                Assert.That(gate.Budget.Remaining, Is.EqualTo(9));
            }
        }

        /// <summary>Holds the extension in a 'status' call until released, so other calls queue behind it.</summary>
        private ManualResetEventSlim Hold()
        {
            var release = new ManualResetEventSlim();
            plugin.Body = (tool, args) =>
            {
                if (tool == "status")
                {
                    release.Wait(10000);
                }

                return "{}";
            };
            return release;
        }

        private static void WaitFor(Func<bool> condition)
        {
            var until = DateTime.UtcNow.AddSeconds(5);
            while (!condition() && DateTime.UtcNow < until)
            {
                Thread.Sleep(20);
            }

            Assert.That(condition(), Is.True);
        }

        [Test]
        public void AQueuedWrite_IsRefused_WhenTheGateClosesWhileItWaits()
        {
            using (var release = Hold())
            {
                var handler = Handler(Integrations());
                var first = System.Threading.Tasks.Task.Run(() => Call(handler, "graphics_profiles_status"));
                WaitFor(() => plugin.Calls.Count == 1);
                var write = System.Threading.Tasks.Task.Run(() => Call(handler, "graphics_profiles_import", "{'values':{}}"));
                Thread.Sleep(200);
                gate.Close();
                release.Set();

                Assert.That(Text(write.Result), Is.EqualTo(WriteTool.GateClosedMessage));
                Assert.That((bool)first.Result["isError"], Is.False);
                Assert.That(plugin.Calls.Select(c => c.Tool), Is.EqualTo(new[] { "status" }));
                Assert.That(Journal(), Is.Empty);
            }
        }

        [Test]
        public void QueuedWrites_CanNotOverspendTheHourlyLimit()
        {
            gate = new WriteGate(new ChangeBudget(1), journal);
            using (var release = Hold())
            {
                var handler = Handler(Integrations());
                var first = System.Threading.Tasks.Task.Run(() => Call(handler, "graphics_profiles_status"));
                WaitFor(() => plugin.Calls.Count == 1);
                var writes = Enumerable.Range(0, 3).Select(_ => System.Threading.Tasks.Task.Run(() => Call(handler, "graphics_profiles_import", "{'values':{}}"))).ToList();
                Thread.Sleep(200);
                release.Set();

                var texts = writes.Select(w => Text(w.Result)).ToList();
                Assert.That(texts.Count(t => t == "{}"), Is.EqualTo(1));
                Assert.That(texts.Count(t => t.StartsWith("No more changes are allowed in the next hour")), Is.EqualTo(2));
                Assert.That(plugin.Calls.Count(c => c.Tool == "import"), Is.EqualTo(1));
                Assert.That(Journal(), Has.Count.EqualTo(1));
                Assert.That((bool)first.Result["isError"], Is.False);
            }
        }

        [Test]
        public void OneCallAtATime_AlsoAcrossServerRestarts()
        {
            using (var release = Hold())
            {
                var before = Handler(Integrations(TimeSpan.FromMilliseconds(200)));
                Assert.That(Text(Call(before, "graphics_profiles_status")), Does.Contain("did not answer within 0.2 seconds"));

                // Saving the settings starts a new server with new integrations; the extension is still busy.
                var after = Handler(Integrations(TimeSpan.FromMilliseconds(200)));
                Assert.That(Text(Call(after, "graphics_profiles_import", "{'values':{}}")), Does.StartWith("The Graphics Profiles extension is still busy").And.EndWith("Nothing was run."));
                release.Set();
                Assert.That(() => (bool)Call(after, "graphics_profiles_status")["isError"], Is.False.After(3000, 50));
            }
        }

        [Test]
        public void Writes_AreRefusedWithoutBudgetOrOnceTheGateIsClosed()
        {
            var spent = new WriteGate(new ChangeBudget(1), null);
            spent.Budget.Record(1);
            var result = Call(Handler(Integrations(withGate: spent)), "graphics_profiles_import", "{'values':{}}");
            Assert.That(Text(result), Does.StartWith("No more changes are allowed in the next hour"));

            var closed = new WriteGate(new ChangeBudget(10), null);
            closed.Close();
            Assert.That(Text(Call(Handler(Integrations(withGate: closed)), "graphics_profiles_import", "{'values':{}}")), Is.EqualTo(WriteTool.GateClosedMessage));

            // Reads don't need budget or an open gate.
            Assert.That((bool)Call(Handler(Integrations(withGate: spent)), "graphics_profiles_status")["isError"], Is.False);
            Assert.That(plugin.Calls.Select(c => c.Tool), Is.EqualTo(new[] { "status" }));
        }

        [Test]
        public void IntegrationTools_AreListedAfterTheBuiltInOnes_WithHints()
        {
            var handler = Handler(Integrations());
            var tools = handler.Handle(Json.Parse("{'id':1,'method':'tools/list'}"))["result"]["tools"];
            Assert.That(tools.Select(t => (string)t["name"]), Is.EqualTo(new[] { "read_thing", "graphics_profiles_status", "graphics_profiles_import" }));
            Assert.That(tools.Select(t => (bool)t["annotations"]["readOnlyHint"]), Is.EqualTo(new[] { true, true, false }));
            Assert.That((string)tools[1]["inputSchema"]["properties"]["app"]["type"], Is.EqualTo("integer"));

            var instructions = (string)handler.Handle(Json.Parse("{'id':1,'method':'initialize'}"))["result"]["instructions"];
            Assert.That(instructions, Does.StartWith("Base. Extension integrations add these extensions' own tools: Graphics Profiles (graphics_profiles_*)."));
        }

        [Test]
        public void AToolNamedLikeABuiltInOne_NeverReplacesIt()
        {
            var handler = new McpHandler("1.0.0", "Base.", true, new IMcpTool[] { new StubTool() }, extraTools: new FixedSource(new StubWriteTool { }, new NamedStub("read_thing")));
            var names = handler.Handle(Json.Parse("{'id':1,'method':'tools/list'}"))["result"]["tools"].Select(t => (string)t["name"]);
            Assert.That(names, Is.EqualTo(new[] { "read_thing", "write_thing" }));
        }

        private class NamedStub : StubTool
        {
            private readonly string name;

            public NamedStub(string name) => this.name = name;

            public override string Name => name;
        }

        private class FixedSource : IMcpToolSource
        {
            public FixedSource(params IMcpTool[] tools) => Tools = tools;

            public IReadOnlyList<IMcpTool> Tools { get; }

            public string Instructions => "";
        }
    }

    public class ExtensionIntegrationGatingTests
    {
        private FakePlaynite playnite;
        private IntegrationPlugin plugin;
        private ExtensionIntegrations integrations;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            plugin = new IntegrationPlugin(playnite.Api);
            integrations = new ExtensionIntegrations(() => new Plugin[] { plugin });
            integrations.Start(new string[0]);
        }

        [TearDown]
        public void TearDown() => playnite.Dispose();

        private McpHandler Handler(bool writes, bool allowIntegrations, bool extensionActions = true, bool gameControl = true) =>
            new McpHandler("1.0.0", "Base.", writes, new IMcpTool[0], gameControl, extensionActions, allowIntegrations, integrations);

        private static JObject Call(McpHandler handler, string tool, bool canWrite = true) =>
            (JObject)handler.Handle(Json.Parse("{'id':1,'method':'tools/call','params':{'name':'" + tool + "','arguments':{}}}"), canWrite)["result"];

        private static string[] Descriptions(McpHandler handler, bool canWrite = true) =>
            handler.Handle(Json.Parse("{'id':1,'method':'tools/list'}"), canWrite)["result"]["tools"].Select(t => (string)t["description"]).ToArray();

        [TestCase(false, false, "[Disabled: requires \"Allow modifications\" and \"Allow extension integrations\" in the Playnite MCP Server extension settings.] ")]
        [TestCase(false, true, "[Disabled: requires \"Allow modifications\" in the Playnite MCP Server extension settings.] ")]
        [TestCase(true, false, "[Disabled: requires \"Allow extension integrations\" in the Playnite MCP Server extension settings.] ")]
        [TestCase(true, true, "")]
        public void WriteTools_StayListedWithTheReasonTheyAreDisabled(bool writes, bool allowIntegrations, string note)
        {
            // Extension actions and game control play no part.
            foreach (var other in new[] { true, false })
            {
                var descriptions = Descriptions(Handler(writes, allowIntegrations, other, other));
                Assert.That(descriptions[1], Is.EqualTo(note + "From the Graphics Profiles extension: Imports values."));
                Assert.That(descriptions[0], Is.EqualTo("From the Graphics Profiles extension: Shows a profile."), "read tools are never disabled");
            }
        }

        [TestCase(false, false, McpHandler.IntegrationsAndWritesDisabledMessage)]
        [TestCase(false, true, McpHandler.WritesDisabledMessage)]
        [TestCase(true, false, McpHandler.IntegrationsDisabledMessage)]
        public void WriteCalls_AreRefusedUnlessBothSettingsAreOn(bool writes, bool allowIntegrations, string expected)
        {
            var result = Call(Handler(writes, allowIntegrations), "graphics_profiles_import");
            Assert.That((bool)result["isError"], Is.True);
            Assert.That((string)result["content"][0]["text"], Is.EqualTo(expected));
            Assert.That(plugin.Calls, Is.Empty);
        }

        [Test]
        public void ReadOnlyToken_RefusesWriteTools_ButNotReadTools()
        {
            var handler = Handler(true, true);
            Assert.That(Descriptions(handler, canWrite: false)[1], Does.StartWith("[Disabled: this connection uses the read-only access token.]"));
            Assert.That((string)Call(handler, "graphics_profiles_import", canWrite: false)["content"][0]["text"], Is.EqualTo(McpHandler.ReadOnlyAccessMessage));
            Assert.That(plugin.Calls, Is.Empty);

            Assert.That((bool)Call(handler, "graphics_profiles_status", canWrite: false)["isError"], Is.False);
            Assert.That((bool)Call(Handler(false, false), "graphics_profiles_status", canWrite: false)["isError"], Is.False, "read tools need no setting");
            Assert.That((bool)Call(handler, "graphics_profiles_import")["isError"], Is.False);
            Assert.That(plugin.Calls.Select(c => c.Tool), Is.EqualTo(new[] { "status", "status", "import" }));
        }
    }
}
