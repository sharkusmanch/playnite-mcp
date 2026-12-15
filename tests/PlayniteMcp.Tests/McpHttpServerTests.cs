using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using NUnit.Framework;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tests
{
    public class McpHttpServerTests
    {
        private const string Token = "s3cret-token";
        private const string Ping = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}";
        private const string Pong = "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{}}";

        private int port;
        private StubTool tool;
        private McpHttpServer server;

        [SetUp]
        public void SetUp()
        {
            port = Http.FreePort();
            tool = new StubTool();
            server = Create(Token);
            server.Start();
        }

        [TearDown]
        public void TearDown() => server.Dispose();

        private McpHttpServer Create(string token) =>
            new McpHttpServer(new McpHandler("1.0.0", "", false, new IMcpTool[] { tool }), port, token);

        private HttpResponseMessage Post(string body, params (string, string)[] extra) =>
            Http.Send(server.Endpoint, HttpMethod.Post, body, new[] { ("Authorization", "Bearer " + Token) }.Concat(extra).ToArray());

        private static void AssertReply(HttpResponseMessage response, int status, string body)
        {
            Assert.That(response.Text(), Is.EqualTo(body));
            Assert.That((int)response.StatusCode, Is.EqualTo(status));
        }

        [Test]
        public void Endpoint_IsLoopbackOnTheGivenPort()
        {
            Assert.That(server.Endpoint, Is.EqualTo($"http://127.0.0.1:{port}/mcp"));
        }

        [Test]
        public void Request_GetsAJsonReply()
        {
            var response = Post(Ping);
            AssertReply(response, 200, Pong);
            Assert.That(response.Content.Headers.ContentType.ToString(), Is.EqualTo("application/json; charset=utf-8"));
        }

        [Test]
        public void NonAsciiText_RoundTripsAsUtf8()
        {
            tool.Body = a => (string)a["a"];
            var response = Post("{\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"read_thing\",\"arguments\":{\"a\":\"Pokémon 東京 🎮\"}}}");
            var text = (string)Json.Parse(response.Text())["result"]["content"][0]["text"];
            Assert.That(text, Is.EqualTo("\"Pokémon 東京 🎮\""));
        }

        [Test]
        public void Notification_Gets202WithoutBody()
        {
            AssertReply(Post("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}"), 202, "");
        }

        [TestCase(null)]
        [TestCase("Bearer wrong")]
        [TestCase("Bearer s3cret-tokem")]
        [TestCase("Bearer X3cret-token")]
        [TestCase("Bearer s3cret-toke")]
        [TestCase("Bearer s3cret-token2")]
        [TestCase("Bearer S3CRET-TOKEN")]
        [TestCase("Bearer")]
        [TestCase("Basic s3cret-token")]
        [TestCase("s3cret-token")]
        public void BadCredentials_Get401AndTheRequestIsNotHandled(string authorization)
        {
            var headers = authorization == null ? new (string, string)[0] : new[] { ("Authorization", authorization) };
            var response = Http.Send(server.Endpoint, HttpMethod.Post,
                "{\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"read_thing\"}}", headers);

            AssertReply(response, 401, "");
            Assert.That(response.Headers.WwwAuthenticate.ToString(), Is.EqualTo("Bearer"));
            Assert.That(tool.Calls, Is.Empty);
        }

        [TestCase("bearer s3cret-token")]
        [TestCase("Bearer   s3cret-token  ")]
        public void SchemeCaseAndPadding_AreAccepted(string authorization)
        {
            AssertReply(Http.Send(server.Endpoint, HttpMethod.Post, Ping, ("Authorization", authorization)), 200, Pong);
        }

        [Test]
        public void ConfiguredTokenWithPadding_StillAuthenticates()
        {
            server.Dispose();
            server = Create(" " + Token + " ");
            server.Start();
            AssertReply(Post(Ping), 200, Pong);
        }

        [TestCase("http://localhost", 200)]
        [TestCase("http://localhost:3000", 200)]
        [TestCase("https://127.0.0.1:8443", 200)]
        [TestCase("http://[::1]:5000", 200)]
        [TestCase("https://evil.example", 403)]
        [TestCase("http://localhost.evil.example", 403)]
        [TestCase("http://127.0.0.1.evil.example", 403)]
        [TestCase("http://192.168.1.10", 403)]
        [TestCase("null", 403)]
        public void Origin_MustBeLocal(string origin, int status)
        {
            AssertReply(Post(Ping, ("Origin", origin)), status, status == 200 ? Pong : "");
        }

        [Test]
        public void ForeignOrigin_IsRefusedBeforeTheTokenIsChecked()
        {
            AssertReply(Http.Send(server.Endpoint, HttpMethod.Post, Ping, ("Origin", "https://evil.example")), 403, "");
        }

        [Test]
        public void DnsRebindingRequest_IsRefusedByItsOrigin()
        {
            // The browser connects to 127.0.0.1 but names the attacker's host. HttpListener accepts any Host
            // on an IP prefix, so the Origin check is the only thing that stops this before the token check.
            var reply = Http.Raw(port, "POST /mcp HTTP/1.1\r\nHost: evil.example\r\nOrigin: http://evil.example\r\nAuthorization: Bearer " + Token +
                $"\r\nConnection: close\r\nContent-Length: {Ping.Length}\r\n\r\n{Ping}");
            Assert.That(reply, Does.StartWith("HTTP/1.1 403 "));
        }

        [TestCase("/mcp", 200)]
        [TestCase("/mcp/", 200)]
        [TestCase("/mcp?x=1", 200)]
        [TestCase("/", 404)]
        [TestCase("/MCP", 404)]
        [TestCase("/mcp/tools", 404)]
        [TestCase("/sse", 404)]
        public void OnlyTheMcpPath_IsServed(string path, int status)
        {
            var response = Http.Send($"http://127.0.0.1:{port}{path}", HttpMethod.Post, Ping, ("Authorization", "Bearer " + Token));
            AssertReply(response, status, status == 200 ? Pong : "");
        }

        [TestCase("GET")]
        [TestCase("HEAD")]
        [TestCase("PUT")]
        [TestCase("DELETE")]
        [TestCase("OPTIONS")]
        public void OtherMethods_Get405(string method)
        {
            var response = Http.Send(server.Endpoint, new HttpMethod(method), null, ("Authorization", "Bearer " + Token));
            AssertReply(response, 405, "");
            Assert.That(response.Content.Headers.Allow, Is.EqualTo(new[] { "POST" }));
        }

        [Test]
        public void Head_LeavesTheServerWorking()
        {
            for (var i = 0; i < 3; i++)
            {
                Http.Send(server.Endpoint, HttpMethod.Head, null, ("Authorization", "Bearer " + Token));
            }

            AssertReply(Post(Ping), 200, Pong);
        }

        [TestCase("{\"id\":1,")]
        [TestCase("not json")]
        [TestCase("")]
        public void MalformedJson_IsAParseError(string body)
        {
            AssertReply(Post(body), 400, "{\"jsonrpc\":\"2.0\",\"id\":null,\"error\":{\"code\":-32700,\"message\":\"Parse error\"}}");
        }

        [Test]
        public void TrailingGarbageAfterTheMessage_IsAParseError()
        {
            Assert.That((int)Post(Ping + " }garbage").StatusCode, Is.EqualTo(400));
        }

        [TestCase("42")]
        [TestCase("\"ping\"")]
        [TestCase("null")]
        public void JsonThatIsNotAMessage_IsInvalid(string body)
        {
            AssertReply(Post(body), 400, "{\"jsonrpc\":\"2.0\",\"id\":null,\"error\":{\"code\":-32600,\"message\":\"Invalid request\"}}");
        }

        [TestCase(60, 200)]
        [TestCase(70, 400)]
        public void Nesting_IsLimited(int depth, int status)
        {
            var body = "{\"id\":1,\"method\":\"ping\",\"params\":" + new string('[', depth) + new string(']', depth) + "}";
            Assert.That((int)Post(body).StatusCode, Is.EqualTo(status));
        }

        [Test]
        public void NonStringMethod_GetsAJsonRpcError()
        {
            var response = Post("{\"id\":1,\"method\":{}}");
            Assert.That((int)response.StatusCode, Is.Not.EqualTo(500));
            Assert.That((int)Json.Parse(response.Text())["error"]["code"], Is.EqualTo(-32600));
        }

        [Test]
        public void TimestampText_ReachesTheToolUnchanged()
        {
            tool.Body = a => new { type = a["a"].Type.ToString() };
            var response = Post("{\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"read_thing\",\"arguments\":{\"a\":\"2024-03-10T12:00:00Z\"}}}");
            Assert.That((string)Json.Parse(response.Text())["result"]["content"][0]["text"], Is.EqualTo("{\"type\":\"String\"}"));
        }

        [TestCase("[]")]
        [TestCase("[1]")]
        [TestCase("[{\"method\":\"a\"},{\"method\":\"b\"}]")]
        [TestCase("[{\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"read_thing\"}},{\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"read_thing\"}}]")]
        public void Batches_AreRefusedAndNothingRuns(string body)
        {
            AssertReply(Post(body), 400,
                "{\"jsonrpc\":\"2.0\",\"id\":null,\"error\":{\"code\":-32600,\"message\":\"Invalid request: batches are not supported\"}}");
            Assert.That(tool.Calls, Is.Empty);
        }

        private static string PingPaddedTo(int bytes) =>
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\",\"pad\":\"" + new string('x', bytes - Ping.Length - 9) + "\"}";

        [Test]
        public void BodyAtTheLimit_IsServed()
        {
            var body = PingPaddedTo(McpHttpServer.DefaultMaxBodyBytes);
            Assert.That(Encoding.UTF8.GetByteCount(body), Is.EqualTo(McpHttpServer.DefaultMaxBodyBytes));
            AssertReply(Post(body), 200, Pong);
        }

        [Test]
        public void BodyOverTheLimit_Gets413AndTheServerKeepsWorking()
        {
            AssertReply(Post(PingPaddedTo(McpHttpServer.DefaultMaxBodyBytes + 1)), 413, "");
            AssertReply(Post(Ping), 200, Pong);
        }

        [Test]
        public void ChunkedBodyOverTheLimit_Gets413()
        {
            // No Content-Length, so the limit has to be enforced while reading.
            var chunk = new string('x', 64 * 1024);
            var request = new StringBuilder($"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer {Token}\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n");
            for (var i = 0; i < 5; i++)
            {
                request.Append($"{chunk.Length:X}\r\n{chunk}\r\n");
            }

            request.Append("0\r\n\r\n");
            Assert.That(Http.Raw(port, request.ToString()), Does.StartWith("HTTP/1.1 413 "));
            AssertReply(Post(Ping), 200, Pong);
        }

        private McpHttpServer Restart(int maxConcurrentRequests, TimeSpan? bodyDeadline = null)
        {
            server.Dispose();
            server = new McpHttpServer(new McpHandler("1.0.0", "", false, new IMcpTool[] { tool }), port, Token, "ro-token",
                maxConcurrentRequests: maxConcurrentRequests, bodyDeadline: bodyDeadline);
            server.Start();
            return server;
        }

        [Test]
        public void BodyTrickledByteByByte_IsDroppedAtTheDeadlineAndFreesItsSlot()
        {
            Restart(1, TimeSpan.FromSeconds(1));
            using (var tcp = new TcpClient("127.0.0.1", port))
            {
                var stream = tcp.GetStream();
                var head = Encoding.ASCII.GetBytes($"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer {Token}\r\nContent-Length: 1000\r\n\r\n");
                stream.Write(head, 0, head.Length);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var dropped = false;
                // One byte every 300 ms would keep HTTP.sys's own body timeout from ever firing.
                while (watch.Elapsed < TimeSpan.FromSeconds(6))
                {
                    try
                    {
                        stream.WriteByte((byte)'x');
                    }
                    catch (System.IO.IOException)
                    {
                        dropped = true;
                        break;
                    }

                    Thread.Sleep(300);
                }

                Assert.That(dropped, Is.True, "the trickling client was not disconnected");
                Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
            }

            AssertReply(Post(Ping), 200, Pong);
        }

        [Test]
        public void ClientsWithoutAValidToken_NeverTakeASlot()
        {
            Restart(1);
            using (var tcp = new TcpClient("127.0.0.1", port))
            {
                var head = Encoding.ASCII.GetBytes($"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer wrong\r\nContent-Length: 1000\r\n\r\n{{");
                tcp.GetStream().Write(head, 0, head.Length);
                Thread.Sleep(200);
                AssertReply(Post(Ping), 200, Pong);
            }
        }

        [Test]
        public void ReadOnlyClients_CannotTakeTheSlotsReservedForFullAccess()
        {
            Restart(3);
            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                tool.Body = _ =>
                {
                    entered.Set();
                    return release.Wait(10000);
                };
                var call = "{\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"read_thing\"}}";
                var slow = System.Threading.Tasks.Task.Run(() => Http.Send(server.Endpoint, HttpMethod.Post, call, ("Authorization", "Bearer ro-token")).Text());
                Assert.That(entered.Wait(10000), Is.True);

                // 3 slots, 2 reserved: the second read-only request is refused, full access still gets in.
                AssertReply(Http.Send(server.Endpoint, HttpMethod.Post, Ping, ("Authorization", "Bearer ro-token")), 503, "");
                AssertReply(Post(Ping), 200, Pong);

                release.Set();
                Assert.That(slow.Result, Does.Contain("\"text\":\"true\""));
                AssertReply(Http.Send(server.Endpoint, HttpMethod.Post, Ping, ("Authorization", "Bearer ro-token")), 200, Pong);
            }
        }

        [Test]
        public void RequestsOverTheConcurrencyLimit_Get503()
        {
            server.Dispose();
            server = new McpHttpServer(new McpHandler("1.0.0", "", false, new IMcpTool[] { tool }), port, Token, maxConcurrentRequests: 1);
            server.Start();

            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                tool.Body = _ =>
                {
                    entered.Set();
                    return release.Wait(10000);
                };
                var slow = System.Threading.Tasks.Task.Run(() => Post("{\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"read_thing\"}}").Text());
                Assert.That(entered.Wait(10000), Is.True);

                var refused = Post(Ping);
                AssertReply(refused, 503, "");
                Assert.That(refused.Headers.RetryAfter.ToString(), Is.EqualTo("1"));

                release.Set();
                Assert.That(slow.Result, Does.Contain("\"text\":\"true\""));
                AssertReply(Post(Ping), 200, Pong);
            }
        }

        [Test]
        public void ClientThatDisconnectsMidBody_DoesNotBreakTheServer()
        {
            for (var i = 0; i < 3; i++)
            {
                using (var tcp = new TcpClient("127.0.0.1", port))
                {
                    var bytes = Encoding.ASCII.GetBytes($"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer {Token}\r\nContent-Length: 5000\r\n\r\n{{\"id\":1,");
                    tcp.GetStream().Write(bytes, 0, bytes.Length);
                    tcp.LingerState = new LingerOption(true, 0);
                }
            }

            AssertReply(Post(Ping), 200, Pong);
        }

        [Test]
        public void ClientThatDisconnectsBeforeTheReply_DoesNotBreakTheServer()
        {
            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                tool.Body = _ =>
                {
                    entered.Set();
                    release.Wait(10000);
                    return new string('x', 1000000);
                };
                var body = "{\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"read_thing\"}}";
                using (var tcp = new TcpClient("127.0.0.1", port))
                {
                    var bytes = Encoding.ASCII.GetBytes($"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer {Token}\r\nContent-Length: {body.Length}\r\n\r\n{body}");
                    tcp.GetStream().Write(bytes, 0, bytes.Length);
                    Assert.That(entered.Wait(10000), Is.True);
                    tcp.LingerState = new LingerOption(true, 0);
                }

                release.Set();
                AssertReply(Post(Ping), 200, Pong);
            }
        }

        [Test]
        public void SlowRequest_DoesNotBlockOthers()
        {
            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                tool.Body = _ =>
                {
                    entered.Set();
                    return release.Wait(10000);
                };
                var slow = System.Threading.Tasks.Task.Run(() => Post("{\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"read_thing\"}}").Text());
                Assert.That(entered.Wait(10000), Is.True);
                AssertReply(Post(Ping), 200, Pong);
                release.Set();
                Assert.That(slow.Result, Does.Contain("\"text\":\"true\""));
            }
        }

        [Test]
        public void Restart_OnTheSamePort_ServesTheNewConfiguration()
        {
            for (var i = 0; i < 5; i++)
            {
                AssertReply(Post(Ping), 200, Pong);
                server.Dispose();
                server = Create(i % 2 == 0 ? "other" : Token);
                server.Start();
                Assert.That((int)Post(Ping).StatusCode, Is.EqualTo(i % 2 == 0 ? 401 : 200));
                if (i % 2 == 0)
                {
                    server.Dispose();
                    server = Create(Token);
                    server.Start();
                }
            }
        }

        [Test]
        public void Dispose_StopsListeningAndCanBeRepeated()
        {
            server.Dispose();
            server.Dispose();
            Assert.Throws<HttpRequestException>(() => Post(Ping));
        }

        [Test]
        public void Start_OnAPortAlreadyServed_Throws()
        {
            using (var second = Create(Token))
            {
                Assert.Throws<HttpListenerException>(second.Start);
            }

            AssertReply(Post(Ping), 200, Pong);
        }
    }
}
