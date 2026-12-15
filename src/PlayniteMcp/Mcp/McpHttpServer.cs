using System;
using System.Collections.Generic;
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
    /// MCP Streamable HTTP transport (JSON responses only, no SSE) on 127.0.0.1, or the address chosen in the settings.
    /// </summary>
    public class McpHttpServer : IDisposable
    {
        private static readonly ILogger logger = LogManager.GetLogger();
        private static readonly Encoding utf8 = new UTF8Encoding(false);

        /// <summary>Largest request body accepted. Real MCP requests are a few kilobytes.</summary>
        public const int DefaultMaxBodyBytes = 256 * 1024;

        /// <summary>Requests handled at once; more are refused with 503 instead of queueing on the thread pool.</summary>
        public const int DefaultMaxConcurrentRequests = 8;

        /// <summary>Slots read-only clients can never take, so a full-access client always gets in.</summary>
        public const int ReservedFullAccessSlots = 2;

        /// <summary>How long a client may take to send its headers, and its whole body, before it is dropped.</summary>
        public static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(10);

        private readonly McpHandler handler;
        private readonly int port;
        private readonly string listenAddress;
        private readonly bool allowRemoteFullAccess;
        private readonly byte[] tokenBytes;
        private readonly byte[] readOnlyTokenBytes;
        private readonly int maxBodyBytes;
        private readonly SemaphoreSlim slots;
        private readonly SemaphoreSlim readOnlySlots;
        private readonly TimeSpan bodyDeadline;
        private readonly object sync = new object();
        private readonly List<string> addresses;
        private readonly Dictionary<string, HttpListener> listeners = new Dictionary<string, HttpListener>();
        private readonly Dictionary<string, string> failures = new Dictionary<string, string>();
        private readonly TimeSpan retryInterval;
        private Timer retry;
        private bool disposed;

        /// <summary>How often addresses that could not be bound (e.g. Tailscale not up yet at logon) are tried again.</summary>
        public static readonly TimeSpan DefaultRetryInterval = TimeSpan.FromMinutes(1);

        /// <summary>The URL clients on this PC use. 127.0.0.1 is always served, so this never depends on a VPN.</summary>
        public string Endpoint => ListenAddress.Endpoint(listenAddress, port);

        /// <summary>Raised (on a timer thread) when an address that failed to bind starts listening.</summary>
        public event Action StateChanged;

        /// <summary>For tests: returns an error to treat an address as failing to bind, or null to bind it for real.</summary>
        public Func<string, Exception> StartFault { get; set; }

        /// <summary>Addresses that are not listening, with why; retried every <see cref="DefaultRetryInterval"/>.</summary>
        public Dictionary<string, string> Failures
        {
            get
            {
                lock (sync)
                {
                    return new Dictionary<string, string>(failures);
                }
            }
        }

        /// <summary>Addresses other machines can use now (not 127.0.0.1).</summary>
        public List<string> RemoteAddresses
        {
            get
            {
                lock (sync)
                {
                    return listeners.Keys.Where(a => a != ListenAddress.Local).ToList();
                }
            }
        }

        /// <summary>One line for the settings view: where it runs, who else can reach it, and what is not listening.</summary>
        public string Status
        {
            get
            {
                var remote = RemoteAddresses;
                var failed = Failures;
                var text = $"Running at {Endpoint}.";
                if (remote.Count > 0)
                {
                    text += " Reachable from other machines at " + string.Join(", ", remote.Select(a => a == ListenAddress.All
                        ? $"every network address of this PC, port {port}"
                        : $"http://{a}:{port}/mcp")) + ".";
                }

                foreach (var failure in failed)
                {
                    text += $" Not listening on {(failure.Key == ListenAddress.All ? "every interface" : failure.Key)}: {failure.Value} " +
                        $"Retrying every {retryInterval.TotalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture)} seconds.";
                }

                return text;
            }
        }

        public McpHttpServer(McpHandler handler, int port, string token, string readOnlyToken = null,
            int maxBodyBytes = DefaultMaxBodyBytes, int maxConcurrentRequests = DefaultMaxConcurrentRequests, TimeSpan? bodyDeadline = null,
            string listenAddress = ListenAddress.Local, TimeSpan? retryInterval = null, bool allowRemoteFullAccess = false)
        {
            this.handler = handler;
            this.port = port;
            this.listenAddress = ListenAddress.NormalizeList(listenAddress) ?? throw new ArgumentException($"'{listenAddress}' is not a listen address.", nameof(listenAddress));
            addresses = ListenAddress.Split(this.listenAddress);
            this.retryInterval = retryInterval ?? DefaultRetryInterval;
            this.allowRemoteFullAccess = allowRemoteFullAccess;
            // The supplied token is trimmed in IsAuthorized, so trim the configured one the same way.
            tokenBytes = Encoding.UTF8.GetBytes((token ?? string.Empty).Trim());
            readOnlyTokenBytes = string.IsNullOrWhiteSpace(readOnlyToken) ? null : Encoding.UTF8.GetBytes(readOnlyToken.Trim());
            this.maxBodyBytes = maxBodyBytes;
            slots = new SemaphoreSlim(maxConcurrentRequests, maxConcurrentRequests);
            var readOnlyMax = Math.Max(1, maxConcurrentRequests - ReservedFullAccessSlots);
            readOnlySlots = new SemaphoreSlim(readOnlyMax, readOnlyMax);
            this.bodyDeadline = bodyDeadline ?? ClientTimeout;
        }

        /// <summary>
        /// Starts a listener per address. 127.0.0.1 always runs and its failure (e.g. the port is taken) is thrown. Other
        /// addresses that cannot be bound are recorded in <see cref="Failures"/> and retried, so a VPN address that is not up
        /// yet never takes local access down with it. With "*", 127.0.0.1 runs on its own until the wildcard binds.
        /// </summary>
        public void Start()
        {
            lock (sync)
            {
                var wildcard = addresses.Contains(ListenAddress.All);
                if (!wildcard || !TryStart(ListenAddress.All))
                {
                    var local = Bind(ListenAddress.Local);
                    listeners[ListenAddress.Local] = local;
                }

                foreach (var address in addresses.Where(a => a != ListenAddress.Local && a != ListenAddress.All))
                {
                    TryStart(address);
                }

                if (failures.Count > 0)
                {
                    retry = new Timer(_ => Retry(), null, retryInterval, retryInterval);
                }
            }
        }

        private bool TryStart(string address)
        {
            try
            {
                listeners[address] = Bind(address);
                failures.Remove(address);
                return true;
            }
            catch (Exception e)
            {
                failures[address] = ListenAddress.StartFailure(e, address, port);
                logger.Warn(e, $"Playnite MCP server could not listen on {address}:{port}.");
                return false;
            }
        }

        private HttpListener Bind(string address)
        {
            var fault = StartFault?.Invoke(address);
            if (fault != null)
            {
                throw fault;
            }

            var listener = new HttpListener();
            listener.Prefixes.Add(ListenAddress.Prefix(address, port));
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

            try
            {
                listener.Start();
            }
            catch
            {
                listener.Close();
                throw;
            }

            Task.Run(() => AcceptLoop(listener));
            return listener;
        }

        private void Retry()
        {
            var changed = false;
            lock (sync)
            {
                if (disposed)
                {
                    return;
                }

                foreach (var address in failures.Keys.ToList())
                {
                    if (TryStart(address))
                    {
                        changed = true;
                        logger.Info($"Playnite MCP server now also listens on {address}:{port}.");
                    }
                }

                if (failures.Count == 0)
                {
                    retry?.Dispose();
                    retry = null;
                }
            }

            if (changed)
            {
                try
                {
                    StateChanged?.Invoke();
                }
                catch (Exception e)
                {
                    logger.Error(e, "MCP server state change handler failed.");
                }
            }
        }

        public void Dispose()
        {
            List<HttpListener> current;
            lock (sync)
            {
                disposed = true;
                retry?.Dispose();
                retry = null;
                current = listeners.Values.ToList();
                listeners.Clear();
            }

            foreach (var listener in current)
            {
                try
                {
                    listener.Close();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        private async Task AcceptLoop(HttpListener listener)
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception) when (!listener.IsListening)
                {
                    return;
                }
                catch (ObjectDisposedException)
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

                // Other machines get read tools only, unless the user allowed full access from them: the token may have
                // crossed the network in plain HTTP, and changing the library or installing games is the risky part.
                if (access == Access.Full && !allowRemoteFullAccess && !IsThisPc(request.RemoteEndPoint?.Address, request.LocalEndPoint?.Address))
                {
                    WriteJson(response, 403, McpHandler.Error(null, -32001, RemoteFullAccessRefused));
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

                // Slots are only taken after the cheap checks above, so clients without a token cannot use them up.
                // Read-only clients may not take the last slots, so a full-access client can always get in.
                var readOnly = access == Access.ReadOnly;
                if (readOnly && !readOnlySlots.Wait(0))
                {
                    RefuseBusy(response);
                    return;
                }

                if (!slots.Wait(0))
                {
                    if (readOnly)
                    {
                        readOnlySlots.Release();
                    }

                    RefuseBusy(response);
                    return;
                }

                try
                {
                    HandleMessage(context, access);
                }
                finally
                {
                    slots.Release();
                    if (readOnly)
                    {
                        readOnlySlots.Release();
                    }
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

        private static void RefuseBusy(HttpListenerResponse response)
        {
            response.AddHeader("Retry-After", "1");
            WriteStatus(response, 503);
        }

        private void HandleMessage(HttpListenerContext context, Access access)
        {
            var response = context.Response;
            try
            {
                var body = ReadBody(context);
                if (body == null)
                {
                    // Too large (chunked bodies carry no Content-Length, so the cap is enforced while reading),
                    // or not sent in time, in which case the connection is already gone.
                    TryWriteStatus(response, 413);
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

        /// <summary>
        /// Reads the whole body. Returns null once it exceeds the size limit, or when it has not arrived completely
        /// within the deadline: HTTP.sys restarts its own body timeout whenever a byte arrives, so a client sending
        /// one byte every few seconds would otherwise hold a request slot forever.
        /// </summary>
        private byte[] ReadBody(HttpListenerContext context)
        {
            var timedOut = 0;
            using (new Timer(_ =>
            {
                Interlocked.Exchange(ref timedOut, 1);
                try
                {
                    context.Response.Abort();
                }
                catch (Exception)
                {
                }
            }, null, bodyDeadline, Timeout.InfiniteTimeSpan))
            using (var buffer = new MemoryStream())
            {
                try
                {
                    var input = context.Request.InputStream;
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
                }
                catch (Exception e) when (Volatile.Read(ref timedOut) == 1)
                {
                    logger.Debug(e, "MCP client did not send its request body in time.");
                    return null;
                }

                return Volatile.Read(ref timedOut) == 1 ? null : buffer.ToArray();
            }
        }

        private static void TryWriteStatus(HttpListenerResponse response, int status)
        {
            try
            {
                WriteStatus(response, status);
            }
            catch (Exception e) when (e is HttpListenerException || e is ObjectDisposedException || e is InvalidOperationException)
            {
                // The connection was already aborted.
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

        public const string RemoteFullAccessRefused =
            "The full-access token is only accepted from the PC running Playnite. Use the read-only token from other machines, " +
            "or enable 'Allow full access from other machines' in the Playnite MCP Server settings.";

        /// <summary>Loopback, or a connection from one of this PC's own addresses to another (e.g. to its Tailscale address).</summary>
        public static bool IsThisPc(IPAddress remote, IPAddress local)
        {
            if (remote == null)
            {
                return false;
            }

            if (IPAddress.IsLoopback(remote) || remote.Equals(local))
            {
                return true;
            }

            try
            {
                return System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                    .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                    .Any(u => u.Address.Equals(remote));
            }
            catch (System.Net.NetworkInformation.NetworkInformationException)
            {
                return false;
            }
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
