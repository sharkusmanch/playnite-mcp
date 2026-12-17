using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using PlayniteMcp.Mcp;
using PlayniteMcp.Tools;

namespace PlayniteMcp.Tests
{
    public class StubTool : IMcpTool
    {
        public List<JObject> Calls { get; } = new List<JObject>();
        public Func<JObject, object> Body { get; set; } = _ => new { ok = true };

        public virtual string Name => "read_thing";
        public string Description => "Describes " + Name;
        public JObject InputSchema { get; } = JObject.Parse("{'type':'object','properties':{'a':{'type':'string'},'b':{'type':'integer'}}}");

        public object Execute(JObject arguments)
        {
            Calls.Add(arguments);
            return Body(arguments);
        }
    }

    public class StubWriteTool : StubTool, IMcpWriteTool
    {
        public override string Name => "write_thing";
    }

    public class StubGameControlTool : StubTool, IMcpGameControlTool
    {
        public override string Name => "control_thing";
    }

    public class GameControlGatingTests
    {
        private StubTool read;
        private StubWriteTool write;
        private StubGameControlTool control;

        [SetUp]
        public void SetUp()
        {
            read = new StubTool();
            write = new StubWriteTool();
            control = new StubGameControlTool();
        }

        private McpHandler Handler(bool writes, bool gameControl) =>
            new McpHandler("1.2.3", "Be nice.", writes, new IMcpTool[] { read, write, control }, gameControl);

        private static string[] Descriptions(McpHandler handler, bool canWrite = true) =>
            handler.Handle(Json.Parse("{'id':1,'method':'tools/list'}"), canWrite)["result"]["tools"].Select(t => (string)t["description"]).ToArray();

        private static JObject Call(McpHandler handler, string tool, bool canWrite = true) =>
            (JObject)handler.Handle(Json.Parse("{'id':1,'method':'tools/call','params':{'name':'" + tool + "'}}"), canWrite)["result"];

        [TestCase(false, false, "[Disabled: requires \"Allow modifications\" and \"Allow game control\" in the Playnite MCP Server extension settings.] Describes control_thing")]
        [TestCase(false, true, "[Disabled: requires \"Allow modifications\" in the Playnite MCP Server extension settings.] Describes control_thing")]
        [TestCase(true, false, "[Disabled: requires \"Allow game control\" in the Playnite MCP Server extension settings.] Describes control_thing")]
        [TestCase(true, true, "Describes control_thing")]
        public void GameControlTools_StayListedWithTheReasonTheyAreDisabled(bool writes, bool gameControl, string expected)
        {
            var descriptions = Descriptions(Handler(writes, gameControl));
            Assert.That(descriptions[2], Is.EqualTo(expected));
            Assert.That(descriptions[1].StartsWith("[Disabled"), Is.EqualTo(!writes), "write tools ignore the game control setting");
            Assert.That(descriptions[0], Is.EqualTo("Describes read_thing"));
        }

        [Test]
        public void ReadOnlyToken_DisablesGameControlToo()
        {
            Assert.That(Descriptions(Handler(true, true), canWrite: false)[2], Is.EqualTo("[Disabled: this connection uses the read-only access token.] Describes control_thing"));
            Assert.That((string)Call(Handler(true, true), "control_thing", canWrite: false)["content"][0]["text"], Is.EqualTo(McpHandler.ReadOnlyAccessMessage));
            Assert.That(control.Calls, Is.Empty);
        }

        [TestCase(false, false, McpHandler.GameControlAndWritesDisabledMessage)]
        [TestCase(false, true, McpHandler.GameControlAndWritesDisabledMessage)]
        [TestCase(true, false, McpHandler.GameControlDisabledMessage)]
        public void GameControlCall_IsRefusedUnlessBothSettingsAreOn(bool writes, bool gameControl, string expected)
        {
            var result = Call(Handler(writes, gameControl), "control_thing");
            Assert.That((bool)result["isError"], Is.True);
            Assert.That((string)result["content"][0]["text"], Is.EqualTo(expected));
            Assert.That(expected, Does.Contain("Add-ons > Extensions settings > Generic > Playnite MCP Server"));
            Assert.That(control.Calls, Is.Empty);
        }

        [Test]
        public void GameControlCall_RunsWhenBothSettingsAreOn()
        {
            Assert.That((bool)Call(Handler(true, true), "control_thing")["isError"], Is.False);
            Assert.That(control.Calls, Has.Count.EqualTo(1));
            Assert.That((bool)Call(Handler(true, false), "write_thing")["isError"], Is.False, "write tools don't need game control");
        }
    }

    public class StubExtensionActionTool : StubTool, IMcpExtensionActionTool
    {
        public override string Name => "extension_thing";
    }

    public class ExtensionActionGatingTests
    {
        private StubExtensionActionTool tool;

        [SetUp]
        public void SetUp() => tool = new StubExtensionActionTool();

        private McpHandler Handler(bool writes, bool gameControl, bool extensionActions) =>
            new McpHandler("1.2.3", "Be nice.", writes, new IMcpTool[] { tool }, gameControl, extensionActions);

        private static JObject Call(McpHandler handler, bool canWrite = true) =>
            (JObject)handler.Handle(Json.Parse("{'id':1,'method':'tools/call','params':{'name':'extension_thing'}}"), canWrite)["result"];

        private static string Description(McpHandler handler, bool canWrite = true) =>
            (string)handler.Handle(Json.Parse("{'id':1,'method':'tools/list'}"), canWrite)["result"]["tools"][0]["description"];

        [TestCase(false, false, "[Disabled: requires \"Allow modifications\" and \"Allow extension actions\" in the Playnite MCP Server extension settings.] ")]
        [TestCase(false, true, "[Disabled: requires \"Allow modifications\" in the Playnite MCP Server extension settings.] ")]
        [TestCase(true, false, "[Disabled: requires \"Allow extension actions\" in the Playnite MCP Server extension settings.] ")]
        [TestCase(true, true, "")]
        public void Listed_WithTheReasonItIsDisabled_GameControlPlaysNoPart(bool writes, bool extensionActions, string note)
        {
            Assert.That(Description(Handler(writes, true, extensionActions)), Is.EqualTo(note + "Describes extension_thing"));
            Assert.That(Description(Handler(writes, false, extensionActions)), Is.EqualTo(note + "Describes extension_thing"));
        }

        [TestCase(false, false, McpHandler.ExtensionActionsAndWritesDisabledMessage)]
        [TestCase(false, true, McpHandler.WritesDisabledMessage)]
        [TestCase(true, false, McpHandler.ExtensionActionsDisabledMessage)]
        public void Call_IsRefusedUnlessBothSettingsAreOn(bool writes, bool extensionActions, string expected)
        {
            var result = Call(Handler(writes, true, extensionActions));
            Assert.That((bool)result["isError"], Is.True);
            Assert.That((string)result["content"][0]["text"], Is.EqualTo(expected));
            Assert.That(tool.Calls, Is.Empty);
        }

        [Test]
        public void Call_RunsWithBothSettings_AndNeverWithTheReadOnlyToken()
        {
            Assert.That((string)Call(Handler(true, true, true), canWrite: false)["content"][0]["text"], Is.EqualTo(McpHandler.ReadOnlyAccessMessage));
            Assert.That(tool.Calls, Is.Empty);
            Assert.That((bool)Call(Handler(true, false, true))["isError"], Is.False);
            Assert.That(tool.Calls, Has.Count.EqualTo(1));
        }
    }

    public class McpHandlerTests
    {
        private StubTool read;
        private StubWriteTool write;

        [SetUp]
        public void SetUp()
        {
            read = new StubTool();
            write = new StubWriteTool();
        }

        private McpHandler Handler(bool allowWrites = false) =>
            new McpHandler("1.2.3", "Be nice.", allowWrites, new IMcpTool[] { read, write });

        private JObject Send(string json, bool allowWrites = false) => Handler(allowWrites).Handle(Json.Parse(json));

        private JObject Call(string parameters, bool allowWrites = false) =>
            Send("{'jsonrpc':'2.0','id':1,'method':'tools/call','params':" + parameters + "}", allowWrites);

        private static void AssertToolError(JObject reply, string text)
        {
            Assert.That(reply["error"], Is.Null);
            Assert.That((bool)reply["result"]["isError"], Is.True);
            Assert.That((string)reply["result"]["content"].Single()["text"], Is.EqualTo(text));
        }

        private static void AssertRpcError(JObject reply, int code, string message)
        {
            Assert.That(reply["result"], Is.Null);
            Assert.That((int)reply["error"]["code"], Is.EqualTo(code));
            Assert.That((string)reply["error"]["message"], Is.EqualTo(message));
        }

        [Test]
        public void Initialize_ReturnsTheWholeHandshake()
        {
            var reply = Send("{'jsonrpc':'2.0','id':7,'method':'initialize','params':{'protocolVersion':'2025-06-18'}}");

            Assert.That(reply.Compact(), Is.EqualTo(Json.Parse(@"{
                'jsonrpc':'2.0','id':7,'result':{
                    'protocolVersion':'2025-06-18',
                    'capabilities':{'tools':{'listChanged':false}},
                    'serverInfo':{'name':'playnite','version':'1.2.3'},
                    'instructions':'Be nice.'}}").Compact()));
        }

        [TestCase("'2025-06-18'", "2025-06-18")]
        [TestCase("'2025-03-26'", "2025-03-26")]
        [TestCase("'2024-11-05'", "2024-11-05")]
        [TestCase("'1999-01-01'", "2025-06-18")]
        [TestCase("null", "2025-06-18")]
        public void Initialize_EchoesKnownVersionsAndOffersTheNewestOtherwise(string requested, string expected)
        {
            var reply = Send("{'id':1,'method':'initialize','params':{'protocolVersion':" + requested + "}}");
            Assert.That((string)reply["result"]["protocolVersion"], Is.EqualTo(expected));
        }

        [Test]
        public void Initialize_WithoutParams_OffersTheNewestVersion()
        {
            Assert.That((string)Send("{'id':1,'method':'initialize'}")["result"]["protocolVersion"], Is.EqualTo("2025-06-18"));
        }

        [TestCase("1")]
        [TestCase("\"abc\"")]
        [TestCase("null")]
        public void Ping_EchoesTheIdWithItsType(string id)
        {
            Assert.That(Send("{\"id\":" + id + ",\"method\":\"ping\"}").Compact(),
                Is.EqualTo("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{}}"));
        }

        [Test]
        public void UnknownMethod_IsMethodNotFound()
        {
            AssertRpcError(Send("{'id':1,'method':'resources/list'}"), -32601, "Method not found: resources/list");
        }

        [Test]
        public void RequestWithoutMethod_IsInvalid()
        {
            AssertRpcError(Send("{'id':1}"), -32600, "Invalid request: missing method");
        }

        [Test]
        public void RequestWithNonStringMethod_IsInvalid()
        {
            var reply = Send("{'id':1,'method':{}}");
            Assert.That((int)reply["error"]["code"], Is.EqualTo(-32600));
        }

        [TestCase("{'method':'notifications/initialized'}")]
        [TestCase("{'method':'ping'}")]
        [TestCase("{'result':{}}")]
        public void MessageWithoutId_GetsNoReply(string json)
        {
            Assert.That(Send(json), Is.Null);
        }

        [Test]
        public void ToolCallSentAsNotification_DoesNotRunTheTool()
        {
            Assert.That(Send("{'method':'tools/call','params':{'name':'write_thing'}}", allowWrites: true), Is.Null);
            Assert.That(write.Calls, Is.Empty);
        }

        [Test]
        public void ToolsList_WritesOff_ListsWriteToolsMarkedAsDisabled()
        {
            var tools = (JArray)Send("{'id':1,'method':'tools/list'}")["result"]["tools"];

            Assert.That(tools.Select(t => (string)t["name"]), Is.EqualTo(new[] { "read_thing", "write_thing" }));
            Assert.That((string)tools[0]["description"], Is.EqualTo("Describes read_thing"));
            Assert.That((string)tools[1]["description"], Is.EqualTo(
                "[Disabled: requires \"Allow modifications\" in the Playnite MCP Server extension settings.] Describes write_thing"));
            Assert.That((bool)tools[0]["annotations"]["readOnlyHint"], Is.True);
            Assert.That((bool)tools[1]["annotations"]["readOnlyHint"], Is.False);
            Assert.That(JToken.DeepEquals(tools[0]["inputSchema"], read.InputSchema), Is.True);
        }

        [Test]
        public void ToolsList_WritesOn_ShowsPlainDescriptions()
        {
            var tools = Send("{'id':1,'method':'tools/list'}", allowWrites: true)["result"]["tools"];
            Assert.That(tools.Select(t => (string)t["description"]), Is.EqualTo(new[] { "Describes read_thing", "Describes write_thing" }));
        }

        [Test]
        public void ToolsList_CanBeCalledRepeatedly()
        {
            var handler = Handler();
            var first = handler.Handle(Json.Parse("{'id':1,'method':'tools/list'}")).Compact();
            Assert.That(handler.Handle(Json.Parse("{'id':1,'method':'tools/list'}")).Compact(), Is.EqualTo(first));
        }

        [Test]
        public void ToolCall_PassesArgumentsAndReturnsTheResultAsJsonText()
        {
            read.Body = a => new { echoed = (string)a["a"] };

            var reply = Call("{'name':'read_thing','arguments':{'a':'hi'}}");

            Assert.That(reply.Compact(), Is.EqualTo(
                @"{""jsonrpc"":""2.0"",""id"":1,""result"":{""content"":[{""type"":""text"",""text"":""{\""echoed\"":\""hi\""}""}],""isError"":false}}"));
        }

        [TestCase("{'name':'read_thing'}")]
        [TestCase("{'name':'read_thing','arguments':null}")]
        public void ToolCall_WithoutArguments_PassesAnEmptyObject(string parameters)
        {
            Assert.That((bool)Call(parameters)["result"]["isError"], Is.False);
            Assert.That(read.Calls.Single().Compact(), Is.EqualTo("{}"));
        }

        [TestCase("{'name':'nope'}", "Unknown tool: nope")]
        [TestCase("{'name':'Read_Thing'}", "Unknown tool: Read_Thing")]
        [TestCase("{}", "Unknown tool: ")]
        [TestCase("{'name':{}}", "Invalid params: 'name' must be a string.")]
        [TestCase("{'name':['read_thing']}", "Invalid params: 'name' must be a string.")]
        public void ToolCall_UnknownTool_IsInvalidParams(string parameters, string message)
        {
            AssertRpcError(Call(parameters), -32602, message);
        }

        [Test]
        public void ToolCall_UnknownArguments_AreNamedAndTheToolDoesNotRun()
        {
            AssertToolError(Call("{'name':'read_thing','arguments':{'a':'x','genre':'RPG','A':'y'}}"),
                "Unknown argument(s): genre, A. Valid arguments: a, b.");
            Assert.That(read.Calls, Is.Empty);
        }

        [Test]
        public void ToolCall_ArgumentsNotAnObject_IsRejected()
        {
            Call("{'name':'read_thing','arguments':['a']}");
            Assert.That(read.Calls, Is.Empty);
        }

        [Test]
        public void WriteTool_WritesOff_IsRefusedWithoutRunning()
        {
            AssertToolError(Call("{'name':'write_thing','arguments':{'a':'x'}}"),
                "Modifications are disabled. Ask the user to enable \"Allow modifications\" in Playnite: " +
                "Add-ons > Extensions settings > Generic > Playnite MCP Server, Permissions tab, then save. No changes were made.");
            Assert.That(write.Calls, Is.Empty);
        }

        [Test]
        public void WriteTool_WritesOn_Runs()
        {
            var reply = Call("{'name':'write_thing','arguments':{'a':'x'}}", allowWrites: true);
            Assert.That((bool)reply["result"]["isError"], Is.False);
            Assert.That(write.Calls.Single().Compact(), Is.EqualTo("{\"a\":\"x\"}"));
        }

        [Test]
        public void ToolException_IsReportedWithItsOwnMessage()
        {
            read.Body = _ => throw new McpToolException("Pick another genre.");
            AssertToolError(Call("{'name':'read_thing'}"), "Pick another genre.");
        }

        [Test]
        public void UnexpectedException_IsReportedAsToolFailure()
        {
            read.Body = _ => throw new InvalidOperationException("boom");
            AssertToolError(Call("{'name':'read_thing'}"), "Tool failed: boom");
        }
    }
}
