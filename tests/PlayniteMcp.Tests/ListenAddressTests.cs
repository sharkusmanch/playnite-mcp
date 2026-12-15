using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using NUnit.Framework;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tests
{
    public class ListenAddressTests
    {
        [TestCase(null, "127.0.0.1")]
        [TestCase("", "127.0.0.1")]
        [TestCase(" localhost ", "127.0.0.1")]
        [TestCase("127.0.0.1", "127.0.0.1")]
        [TestCase("127.0.0.2", "127.0.0.1")]
        [TestCase("*", "*")]
        [TestCase("+", "*")]
        [TestCase("0.0.0.0", "*")]
        [TestCase("All", "*")]
        [TestCase("100.64.0.7", "100.64.0.7")]
        [TestCase(" 192.168.1.20 ", "192.168.1.20")]
        [TestCase("1.2", null)]
        [TestCase("1", null)]
        [TestCase("010.0.0.1", null)]
        [TestCase("256.1.1.1", null)]
        [TestCase("224.0.0.1", null)]
        [TestCase("255.255.255.255", null)]
        [TestCase("::1", null)]
        [TestCase("apollo", null)]
        [TestCase("http://127.0.0.1", null)]
        public void Normalize_OneAddress(string text, string expected)
        {
            Assert.That(ListenAddress.Normalize(text), Is.EqualTo(expected));
        }

        [TestCase(null, "127.0.0.1")]
        [TestCase("100.64.0.1", "127.0.0.1, 100.64.0.1")]
        [TestCase("100.64.0.1, 127.0.0.1", "127.0.0.1, 100.64.0.1")]
        [TestCase("127.0.0.1;100.64.0.1 192.168.1.5,100.64.0.1", "127.0.0.1, 100.64.0.1, 192.168.1.5")]
        [TestCase("100.64.0.1, *", "*")]
        [TestCase("100.64.0.1, nope", null)]
        public void NormalizeList_Always127First_StarAlone(string text, string expected)
        {
            Assert.That(ListenAddress.NormalizeList(text), Is.EqualTo(expected));
        }

        [Test]
        public void PrefixesEndpointsAndCommands()
        {
            Assert.That(ListenAddress.Prefix("*", 39821), Is.EqualTo("http://+:39821/"));
            Assert.That(ListenAddress.Prefix("100.64.0.7", 39821), Is.EqualTo("http://100.64.0.7:39821/"));
            Assert.That(ListenAddress.Endpoint("127.0.0.1, 100.64.0.7", 39821), Is.EqualTo("http://127.0.0.1:39821/mcp"));
            Assert.That(ListenAddress.Endpoint("*", 39821), Is.EqualTo("http://127.0.0.1:39821/mcp"));

            // HTTP.sys keeps each kind of host apart: an address needs its own reservation, not http://+:port/.
            var commands = ListenAddress.UrlAclCommands("127.0.0.1, 100.64.0.7, 192.168.1.5", 39821);
            // ... and 127.0.0.1 needs one as soon as the port has any.
            Assert.That(commands.Select(c => c.Split(' ')[4]), Is.EqualTo(new[] { "url=http://127.0.0.1:39821/", "url=http://100.64.0.7:39821/", "url=http://192.168.1.5:39821/" }));
            Assert.That(ListenAddress.UrlAclCommands("*", 39821).Single(), Does.StartWith("netsh http add urlacl url=http://+:39821/ user="));
            Assert.That(ListenAddress.UrlAclCommands("127.0.0.1", 39821), Is.Empty);

            Assert.That(ListenAddress.FirewallCommand("127.0.0.1, 100.64.0.7", 39821), Does.EndWith("-RemoteAddress 100.64.0.0/10"));
            Assert.That(ListenAddress.FirewallCommand("127.0.0.1, 100.64.0.7, 192.168.1.5", 39821), Does.EndWith("-Profile Private"));
            Assert.That(ListenAddress.FirewallCommand("*", 39821), Does.EndWith("-Profile Private"));
            Assert.That(ListenAddress.IsTailnet("100.127.255.1"), Is.True);
            Assert.That(ListenAddress.IsTailnet("100.128.0.1"), Is.False);
        }

        [Test]
        public void StartFailures_SayWhatToDo()
        {
            Assert.That(ListenAddress.StartFailure(new HttpListenerException(5), "100.64.0.7", 39821),
                Does.Contain("netsh http add urlacl url=http://100.64.0.7:39821/").And.Contain("Tailscale is not connected"));
            Assert.That(ListenAddress.StartFailure(new HttpListenerException(5), "127.0.0.1", 39821),
                Does.Contain("netsh http add urlacl url=http://127.0.0.1:39821/ user="));
            Assert.That(ListenAddress.StartFailure(new HttpListenerException(183), "100.64.0.7", 39821),
                Does.StartWith("Windows reports a conflict on 100.64.0.7 port 39821.").And.Contain("url=http://127.0.0.1:39821/"));
            Assert.That(ListenAddress.StartFailure(new HttpListenerException(1214), "100.64.0.7", 39821),
                Does.StartWith("100.64.0.7 is not an address of this PC right now"));
            Assert.That(ListenAddress.StartFailure(new HttpListenerException(183), "127.0.0.1", 39821),
                Is.EqualTo("Port 39821 is already in use by another program. Choose another port in the extension settings."));
        }
    }

    public class ListenAddressServerTests
    {
        private static McpHandler Handler() => new McpHandler("1", "x", false, new IMcpTool[0]);

        private static HttpStatusCode Post(string url, string token) =>
            Http.Send(url, HttpMethod.Post, "{\"id\":1,\"method\":\"ping\"}", ("Authorization", "Bearer " + token)).StatusCode;

        [Test]
        public void ASecondAddress_AlsoServes()
        {
            // 127.0.0.2 can be registered without administrator rights, so it stands in for a Tailscale address here.
            var port = Http.FreePort();
            using (var server = new McpHttpServer(Handler(), port, "full", "ro", listenAddress: "127.0.0.1, 127.0.0.1", allowRemoteFullAccess: true))
            {
                server.Start();
                Assert.That(server.Status, Is.EqualTo($"Running at http://127.0.0.1:{port}/mcp."));
            }
        }

        [Test]
        public void AnAddressThatFails_LeavesThisPcRunning_AndIsRetried()
        {
            var port = Http.FreePort();
            var fail = true;
            var changed = new ManualResetEventSlim();
            using (var server = new McpHttpServer(Handler(), port, "full", "ro", listenAddress: "100.64.0.7", retryInterval: TimeSpan.FromMilliseconds(100)))
            {
                // The stand-in fails until "Tailscale connects", then binds 127.0.0.2 in its place.
                server.StartFault = a => a == "100.64.0.7" && Volatile.Read(ref fail) ? new HttpListenerException(5) : null;
                server.StateChanged += () => changed.Set();
                server.Start();

                Assert.That(Post($"http://127.0.0.1:{port}/mcp", "full"), Is.EqualTo(HttpStatusCode.OK));
                Assert.That(server.Failures.Keys, Is.EqualTo(new[] { "100.64.0.7" }));
                Assert.That(server.Status, Does.StartWith($"Running at http://127.0.0.1:{port}/mcp. Not listening on 100.64.0.7: Windows refused (access denied).")
                    .And.EndWith("Retrying every 0 seconds."));

                Volatile.Write(ref fail, false);
                // Without administrator rights the real bind is refused, so the retry keeps failing here; with them (CI) it binds.
                if (changed.Wait(2000))
                {
                    Assert.That(server.Failures, Is.Empty);
                    Assert.That(server.RemoteAddresses, Is.EqualTo(new[] { "100.64.0.7" }));
                }
                else
                {
                    Assert.That(server.Failures.Keys, Is.EqualTo(new[] { "100.64.0.7" }));
                }

                Assert.That(Post($"http://127.0.0.1:{port}/mcp", "full"), Is.EqualTo(HttpStatusCode.OK));
            }
        }

        [Test]
        public void TheWildcard_FallsBackToThisPc()
        {
            var port = Http.FreePort();
            using (var server = new McpHttpServer(Handler(), port, "full", "ro", listenAddress: "*"))
            {
                server.StartFault = a => a == "*" ? new HttpListenerException(5) : null;
                server.Start();
                Assert.That(Post($"http://127.0.0.1:{port}/mcp", "full"), Is.EqualTo(HttpStatusCode.OK));
                Assert.That(server.Status, Does.Contain("Not listening on every interface"));
            }
        }

        [Test]
        public void ThisPcFailing_StillThrows()
        {
            var port = Http.FreePort();
            using (var server = new McpHttpServer(Handler(), port, "full", "ro", listenAddress: "100.64.0.7"))
            {
                server.StartFault = a => a == "127.0.0.1" ? new HttpListenerException(183) : null;
                Assert.Throws<HttpListenerException>(() => server.Start());
            }
        }

        [Test]
        public void TheFullAccessToken_IsOnlyAcceptedFromThisPc_UnlessAllowed()
        {
            // A real remote client needs another machine; this checks the decision itself through a non-loopback
            // address of this PC when one exists. 127.0.0.2 is still loopback, so it is accepted.
            var port = Http.FreePort();
            using (var server = new McpHttpServer(Handler(), port, "full", "ro"))
            {
                server.Start();
                Assert.That(Post($"http://127.0.0.1:{port}/mcp", "full"), Is.EqualTo(HttpStatusCode.OK));
                Assert.That(Post($"http://127.0.0.1:{port}/mcp", "ro"), Is.EqualTo(HttpStatusCode.OK));
            }

            Assert.That(McpHttpServer.RemoteFullAccessRefused, Does.Contain("read-only token"));

            Assert.That(McpHttpServer.IsThisPc(IPAddress.Parse("127.0.0.1"), IPAddress.Parse("127.0.0.1")), Is.True);
            Assert.That(McpHttpServer.IsThisPc(IPAddress.Parse("127.0.0.2"), IPAddress.Parse("127.0.0.1")), Is.True);
            Assert.That(McpHttpServer.IsThisPc(IPAddress.Parse("100.64.0.9"), IPAddress.Parse("100.64.0.9")), Is.True);
            Assert.That(McpHttpServer.IsThisPc(IPAddress.Parse("192.0.2.44"), IPAddress.Parse("100.64.0.9")), Is.False);
            Assert.That(McpHttpServer.IsThisPc(null, IPAddress.Parse("127.0.0.1")), Is.False);
            var own = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(u => u.Address).FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
            if (own != null)
            {
                Assert.That(McpHttpServer.IsThisPc(own, IPAddress.Parse("192.0.2.1")), Is.True, "a connection from one of this PC's own addresses");
            }
        }
    }
}
