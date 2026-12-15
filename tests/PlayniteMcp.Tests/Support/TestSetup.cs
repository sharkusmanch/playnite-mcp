using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

[assembly: NonParallelizable]

namespace PlayniteMcp.Tests
{
    [SetUpFixture]
    public class TestSetup
    {
        [OneTimeSetUp]
        public void Start()
        {
            // Run the whole suite under another culture: TEST_CULTURE=th-TH dotnet test
            var culture = Environment.GetEnvironmentVariable("TEST_CULTURE");
            if (!string.IsNullOrEmpty(culture))
            {
                var info = CultureInfo.GetCultureInfo(culture);
                CultureInfo.DefaultThreadCurrentCulture = info;
                CultureInfo.DefaultThreadCurrentUICulture = info;
                Thread.CurrentThread.CurrentCulture = info;
                Thread.CurrentThread.CurrentUICulture = info;
            }

            AddonApiStub.Install();
        }

        [OneTimeTearDown]
        public void Stop()
        {
            AddonApiStub.Uninstall();
            UiThread.Shutdown();
        }
    }

    /// <summary>
    /// Redirects the add-on database host to a loopback server for the whole test process,
    /// so no test can reach the network and the product's real request code still runs.
    /// </summary>
    public static class AddonApiStub
    {
        private static readonly object sync = new object();
        private static readonly Dictionary<string, string> replies = new Dictionary<string, string>();
        private static readonly List<string> requests = new List<string>();
        private static HttpListener listener;
        private static int port;

        public static void Install()
        {
            port = Http.FreePort();
            listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();
            Task.Run(Serve);
            Assert.That(WebRequest.RegisterPrefix("https://api.playnite.link", new Redirect()), Is.True);
        }

        public static void Uninstall() => listener?.Close();

        /// <summary>Sets the reply for an add-on id. Ids without one get HTTP 500.</summary>
        public static void Reply(string addonId, string json)
        {
            lock (sync)
            {
                replies[addonId] = json;
            }
        }

        public static int RequestCount(string addonId)
        {
            lock (sync)
            {
                return requests.FindAll(r => r == addonId).Count;
            }
        }

        private static async Task Serve()
        {
            while (true)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    return;
                }

                var id = context.Request.QueryString["addonId"];
                string body;
                lock (sync)
                {
                    requests.Add(id);
                    replies.TryGetValue(id ?? "", out body);
                }

                context.Response.StatusCode = body == null ? 500 : 200;
                var bytes = Encoding.UTF8.GetBytes(body ?? "");
                context.Response.OutputStream.Write(bytes, 0, bytes.Length);
                context.Response.Close();
            }
        }

        private class Redirect : IWebRequestCreate
        {
            public WebRequest Create(Uri uri)
            {
                var request = WebRequest.CreateHttp($"http://127.0.0.1:{port}{uri.PathAndQuery}");
                request.Proxy = null;
                return request;
            }
        }
    }

    public sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PlayniteMcpTests", Guid.NewGuid().ToString("N"));

        public TempDir() => Directory.CreateDirectory(Path);

        public string Write(string relative, string text)
        {
            var file = System.IO.Path.Combine(Path, relative);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file));
            File.WriteAllText(file, text, new UTF8Encoding(false));
            return file;
        }

        public void Dispose() => Directory.Delete(Path, true);
    }
}
