using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Playnite.SDK;

namespace PlayniteMcp.Mcp
{
    /// <summary>
    /// MCP Streamable HTTP transport (JSON responses only, no SSE) on 127.0.0.1.
    /// </summary>
    public class McpHttpServer : IDisposable
    {
        private static readonly ILogger logger = LogManager.GetLogger();
        private static readonly Encoding utf8 = new UTF8Encoding(false);

        /// <summary>Largest request body accepted. Real MCP requests are a few kilobytes.</summary>
        public const int DefaultMaxBodyBytes = 256 * 1024;

        /// <summary>Requests handled at once; more are refused with 503 instead of queueing on the thread pool.</summary>
        public const int DefaultMaxConcurrentRequests = 8;

        /// <summary>How long a client may take to send its headers or its body before HTTP.sys drops it.</summary>
        public static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(10);

        private readonly McpHandler handler;
        private readonly int port;
        private readonly byte[] tokenBytes;
        private readonly byte[] readOnlyTokenBytes;
        private readonly int maxBodyBytes;
        private readonly SemaphoreSlim slots;
        private HttpListener listener;

        public string Endpoint => $"http://127.0.0.1:{port}/mcp";

        public McpHttpServer(McpHandler handler, int port, string token, string readOnlyToken = null,
            int maxBodyBytes = DefaultMaxBodyBytes, int maxConcurrentRequests = DefaultMaxConcurrentRequests)
        {
            this.handler = handler;
            this.port = port;
            // The supplied token is trimmed in IsAuthorized, so trim the configured one the same way.
            tokenBytes = Encoding.UTF8.GetBytes((token ?? string.Empty).Trim());
            readOnlyTokenBytes = string.IsNullOrWhiteSpace(readOnlyToken) ? null : Encoding.UTF8.GetBytes(readOnlyToken.Trim());
            this.maxBodyBytes = maxBodyBytes;
            slots = new SemaphoreSlim(maxConcurrentRequests, maxConcurrentRequests);
        }

        public void Start()
        {
            listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                // Without these a client that sends its body slowly holds a request slot indefinitely.
                listener.TimeoutManager.HeaderWait = ClientTimeout;
                listener.TimeoutManager.EntityBody = ClientTimeout;
                listener.TimeoutManager.IdleConnection = TimeSpan.FromSeconds(30);
            }
            catch (Exception e) when (e is PlatformNotSupportedException || e is HttpListenerException)
            {
                logger.Warn(e, "Could not set MCP listener timeouts.");
            }

            listener.Start();
            Task.Run(AcceptLoop);
        }

        public void Dispose()
        {
            var current = listener;
            listener = null;
            try
            {
                current?.Close();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private async Task AcceptLoop()
        {
            while (listener?.IsListening == true)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception) when (listener == null || !listener.IsListening)
                {
                    return;
                }
                catch (Exception e)
                {
                    logger.Error(e, "MCP listener failed to accept a request.");
                    continue;
                }

                _ = Task.Run(() => HandleContext(context));
            }
        }

        private void HandleContext(HttpListenerContext context)
        {
            var response = context.Response;
            if (!slots.Wait(0))
            {
                try
                {
                    response.AddHeader("Retry-After", "1");
                    WriteStatus(response, 503);
                }
                catch (Exception e)
                {
                    logger.Debug(e, "Could not refuse an MCP request over the concurrency limit.");
                }

                return;
            }

            try
            {
                HandleRequest(context);
            }
            finally
            {
                slots.Release();
            }
        }

        private void HandleRequest(HttpListenerContext context)
        {
            var request = context.Request;
            var response = context.Response;
            try
            {
                if (request.Url.AbsolutePath.TrimEnd('/') != "/mcp")
                {
                    WriteStatus(response, 404);
                    return;
                }

                // DNS rebinding protection: browsers send Origin; only allow local pages.
                if (!IsAllowedOrigin(request.Headers["Origin"]))
                {
                    WriteStatus(response, 403);
                    return;
                }

                var access = Authorize(request.Headers["Authorization"]);
                if (access == Access.None)
                {
                    response.AddHeader("WWW-Authenticate", "Bearer");
                    WriteStatus(response, 401);
                    return;
                }

                if (request.HttpMethod != "POST")
                {
                    // No server-initiated SSE stream and no sessions to delete.
                    response.AddHeader("Allow", "POST");
                    WriteStatus(response, 405);
                    return;
                }

                if (request.ContentLength64 > maxBodyBytes)
                {
                    WriteStatus(response, 413);
                    return;
                }

                var body = ReadBody(request.InputStream);
                if (body == null)
                {
                    // Chunked bodies carry no Content-Length, so the cap is enforced while reading.
                    WriteStatus(response, 413);
                    return;
                }

                JToken message;
                try
                {
                    message = Parse(body);
                }
                catch (JsonReaderException)
                {
                    WriteJson(response, 400, McpHandler.Error(null, -32700, "Parse error"));
                    return;
                }

                if (message is JArray)
                {
                    // MCP removed JSON-RPC batching in protocol 2025-06-18. Refusing batches also keeps one
                    // request from carrying an unbounded number of tool calls.
                    WriteJson(response, 400, McpHandler.Error(null, -32600, "Invalid request: batches are not supported"));
                    return;
                }

                if (!(message is JObject single))
                {
                    WriteJson(response, 400, McpHandler.Error(null, -32600, "Invalid request"));
                    return;
                }

                var reply = handler.Handle(single, canWrite: access == Access.Full);

                if (reply == null)
                {
                    // Only notifications/responses were received.
                    WriteStatus(response, 202);
                }
                else
                {
                    WriteJson(response, 200, reply);
                }
            }
            catch (Exception e)
            {
                logger.Error(e, "MCP request handling failed.");
                try
                {
                    WriteStatus(response, 500);
                }
                catch
                {
                }
            }
        }

        /// <summary>Reads the whole body, or returns null once it exceeds the size limit.</summary>
        private byte[] ReadBody(Stream input)
        {
            using (var buffer = new MemoryStream())
            {
                var chunk = new byte[8192];
                int read;
                while ((read = input.Read(chunk, 0, chunk.Length)) > 0)
                {
                    if (buffer.Length + read > maxBodyBytes)
                    {
                        return null;
                    }

                    buffer.Write(chunk, 0, read);
                }

                return buffer.ToArray();
            }
        }

        private static JToken Parse(byte[] body)
        {
            // Playnite's Newtonsoft 10 has no default depth limit (GHSA-5crp-9r3c-p9vr).
            // DateParseHandling.None keeps ISO-looking text as strings for the tools.
            using (var reader = new JsonTextReader(new StreamReader(new MemoryStream(body), utf8))
            {
                MaxDepth = 64,
                DateParseHandling = DateParseHandling.None
            })
            {
                var message = JToken.ReadFrom(reader);
                if (reader.Read())
                {
                    throw new JsonReaderException("Unexpected content after the JSON message.");
                }

                return message;
            }
        }

        private enum Access
        {
            None,
            ReadOnly,
            Full
        }

        private Access Authorize(string header)
        {
            const string prefix = "Bearer ";
            if (header == null || !header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return Access.None;
            }

            var supplied = Encoding.UTF8.GetBytes(header.Substring(prefix.Length).Trim());
            // Compare against both tokens every time so timing doesn't reveal which one nearly matched.
            var full = tokenBytes.Length > 0 && FixedTimeEquals(supplied, tokenBytes);
            var readOnly = readOnlyTokenBytes != null && FixedTimeEquals(supplied, readOnlyTokenBytes);
            return full ? Access.Full : readOnly ? Access.ReadOnly : Access.None;
        }

        private static bool FixedTimeEquals(byte[] a, byte[] b)
        {
            if (a.Length != b.Length)
            {
                return false;
            }

            var diff = 0;
            for (var i = 0; i < a.Length; i++)
            {
                diff |= a[i] ^ b[i];
            }

            return diff == 0;
        }

        private static bool IsAllowedOrigin(string origin)
        {
            if (string.IsNullOrEmpty(origin))
            {
                return true;
            }

            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
            {
                return false;
            }

            return uri.IsLoopback;
        }

        private static void WriteJson(HttpListenerResponse response, int status, JToken json)
        {
            var bytes = utf8.GetBytes(json.ToString(Formatting.None));
            response.StatusCode = status;
            response.ContentType = "application/json; charset=utf-8";
            response.ContentLength64 = bytes.Length;
            response.OutputStream.Write(bytes, 0, bytes.Length);
            response.Close();
        }

        private static void WriteStatus(HttpListenerResponse response, int status)
        {
            response.StatusCode = status;
            response.ContentLength64 = 0;
            response.Close();
        }
    }
}
