using System.Net;
using NUnit.Framework;

namespace PlayniteMcp.Tests
{
    public class ListenAddressTests
    {
        [TestCase(null, "127.0.0.1")]
        [TestCase("", "127.0.0.1")]
        [TestCase(" localhost ", "127.0.0.1")]
        [TestCase("127.0.0.1", "127.0.0.1")]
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
        [TestCase("::1", null)]
        [TestCase("apollo", null)]
        [TestCase("http://127.0.0.1", null)]
        public void Normalize_AcceptsLocalAnIPv4AddressOrEveryInterface(string text, string expected)
        {
            Assert.That(ListenAddress.Normalize(text), Is.EqualTo(expected));
        }

        [Test]
        public void PrefixesAndEndpoints()
        {
            Assert.That(ListenAddress.Prefix("127.0.0.1", 39821), Is.EqualTo("http://127.0.0.1:39821/"));
            Assert.That(ListenAddress.Prefix("*", 39821), Is.EqualTo("http://+:39821/"));
            Assert.That(ListenAddress.Prefix("100.64.0.7", 39821), Is.EqualTo("http://100.64.0.7:39821/"));

            // Clients on this PC still use 127.0.0.1 when every interface is open.
            Assert.That(ListenAddress.Endpoint("*", 39821), Is.EqualTo("http://127.0.0.1:39821/mcp"));
            Assert.That(ListenAddress.Endpoint("100.64.0.7", 39821), Is.EqualTo("http://100.64.0.7:39821/mcp"));
            Assert.That(ListenAddress.IsLocal("localhost"), Is.True);
            Assert.That(ListenAddress.IsLocal("*"), Is.False);
        }

        [Test]
        public void StartFailures_SayWhatToDo()
        {
            Assert.That(ListenAddress.StartFailure(new HttpListenerException(5), "*", 39821),
                Does.Contain("access denied").And.Contain(ListenAddress.UrlAclCommand(39821)));
            Assert.That(ListenAddress.StartFailure(new HttpListenerException(1214), "100.64.0.7", 39821),
                Does.StartWith("100.64.0.7 is not an address of this PC right now"));
            Assert.That(ListenAddress.StartFailure(new HttpListenerException(183), "127.0.0.1", 39821),
                Is.EqualTo("Port 39821 is already in use by another program. Choose another port in the extension settings."));
            Assert.That(ListenAddress.UrlAclCommand(39821), Does.StartWith("netsh http add urlacl url=http://+:39821/ user="));
            Assert.That(ListenAddress.FirewallCommand(39821), Does.Contain("-LocalPort 39821").And.Contain("-Protocol TCP"));
        }
    }
}
