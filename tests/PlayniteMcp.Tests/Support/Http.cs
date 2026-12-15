using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;

namespace PlayniteMcp.Tests
{
    public static class Http
    {
        private static readonly HttpClient client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(15)
        };

        public static int FreePort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }

        public static HttpResponseMessage Send(string url, HttpMethod method, string body, params (string Name, string Value)[] headers)
        {
            var request = new HttpRequestMessage(method, url);
            if (body != null)
            {
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            }

            foreach (var (name, value) in headers)
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }

            return client.SendAsync(request).GetAwaiter().GetResult();
        }

        public static string Text(this HttpResponseMessage response) => response.Content.ReadAsStringAsync().GetAwaiter().GetResult();

        /// <summary>Sends raw bytes and returns everything received until the server closes the connection.</summary>
        public static string Raw(int port, string request)
        {
            using (var tcp = new TcpClient("127.0.0.1", port) { ReceiveTimeout = 15000 })
            using (var stream = tcp.GetStream())
            {
                var bytes = Encoding.ASCII.GetBytes(request);
                stream.Write(bytes, 0, bytes.Length);
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    return reader.ReadToEnd();
                }
            }
        }
    }
}
