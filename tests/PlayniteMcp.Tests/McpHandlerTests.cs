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
        [KnownBug("McpHandler.cs:44 reads 'method' outside the try block, so a non-string method throws (HTTP 500)")]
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
        [KnownBug("McpHandler.cs:140 turns a non-object 'arguments' into {}, so the tool runs as if no filter was given")]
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
                "Add-ons > Extensions settings > Generic > Playnite MCP Server, then save. No changes were made.");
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
