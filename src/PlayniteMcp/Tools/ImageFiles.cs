using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using Playnite.SDK;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tools
{
    /// <summary>An image ready to be added to Playnite's database: a local file, possibly a downloaded temporary one.</summary>
    public class ImageFile
    {
        public string Path;
        public bool IsTemporary;
    }

    /// <summary>Checks images by their content, not their name, and finds them on disk or downloads them.</summary>
    public static class ImageFiles
    {
        public const long MaxBytes = 20 * 1024 * 1024;

        /// <summary>The file extension for a supported image format, from the first bytes of the file; null otherwise.</summary>
        public static string DetectExtension(byte[] head, int length)
        {
            bool Starts(params byte[] magic) => length >= magic.Length && magic.Select((b, i) => head[i] == b).All(x => x);

            if (Starts(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A)) return ".png";
            if (Starts(0xFF, 0xD8, 0xFF)) return ".jpg";
            if (Starts(0x47, 0x49, 0x46, 0x38)) return ".gif";
            if (Starts(0x42, 0x4D)) return ".bmp";
            if (Starts(0x00, 0x00, 0x01, 0x00)) return ".ico";
            if (length >= 12 && Starts(0x52, 0x49, 0x46, 0x46) && head[8] == 0x57 && head[9] == 0x45 && head[10] == 0x42 && head[11] == 0x50) return ".webp";
            return null;
        }

        /// <summary>
        /// Copies a local image to a temporary file. Copying means Playnite never reuses the source itself, which it does
        /// for files already in the game's own folder, and which would let two images share one file. Network (UNC) paths
        /// are refused: opening one sends Windows credentials.
        /// </summary>
        public static ImageFile Local(string path)
        {
            FileInfo file;
            try
            {
                var isFullDrivePath = path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/');
                if (!isFullDrivePath || path.IndexOf(':', 2) >= 0)
                {
                    throw new ArgumentException();
                }

                file = new FileInfo(path);
            }
            catch (Exception e) when (e is ArgumentException || e is NotSupportedException || e is PathTooLongException)
            {
                throw new McpToolException("'source' must be an http(s) URL or a full local path such as C:\\Images\\cover.png. Network paths are not supported.");
            }

            if (!file.Exists)
            {
                throw new McpToolException($"No file at '{path}'.");
            }

            if (file.Length > MaxBytes)
            {
                throw new McpToolException($"The image is larger than {MaxBytes / (1024 * 1024)} MB.");
            }

            var head = new byte[16];
            int read;
            using (var stream = file.OpenRead())
            {
                read = stream.Read(head, 0, head.Length);
            }

            var extension = DetectExtension(head, read) ?? throw new McpToolException("The file is not a PNG, JPEG, GIF, BMP, WebP or ICO image.");
            var temp = TempPath(extension);
            try
            {
                File.Copy(file.FullName, temp);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                throw new McpToolException($"Could not read '{path}': {e.Message}");
            }

            return new ImageFile { Path = temp, IsTemporary = true };
        }

        /// <summary>Folder for downloaded and copied images until Playnite has added them.</summary>
        public static string TempFolder => System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PlayniteMcp");

        public static string TempPath(string extension)
        {
            Directory.CreateDirectory(TempFolder);
            return System.IO.Path.Combine(TempFolder, Guid.NewGuid().ToString("N") + extension);
        }
    }

    /// <summary>
    /// Downloads an image over http(s) into a temporary file. Addresses of this PC (loopback and every address of its
    /// network interfaces, such as LAN and tailnet ones), link-local, unique-local and multicast addresses are refused,
    /// also after a redirect, so a URL cannot reach services that listen only on or next to this PC. Plain http
    /// connects to the address that was checked, so a DNS answer that changes in between cannot redirect it; https
    /// would fail its certificate check on a local service anyway.
    /// </summary>
    public class ImageDownloader
    {
        private const int MaxRedirects = 5;

        /// <summary>Whether an address must not be contacted; the host name is given for tests.</summary>
        public Func<string, IPAddress, bool> Refuse { get; set; } = (host, address) => IsLocal(address) || IsThisPc(address);

        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

        public long MaxBytes { get; set; } = ImageFiles.MaxBytes;

        public ImageFile Download(string url)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var uri = ParseUrl(url);
            var deadline = DateTime.UtcNow + Timeout;
            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                var address = CheckHost(uri);
                HttpWebRequest request;
                if (uri.Scheme == Uri.UriSchemeHttp)
                {
                    var pinned = new UriBuilder(uri) { Host = address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString() }.Uri;
                    request = (HttpWebRequest)WebRequest.Create(pinned);
                    request.Host = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
                }
                else
                {
                    request = (HttpWebRequest)WebRequest.Create(uri);
                }

                request.AllowAutoRedirect = false;
                request.Proxy = null;
                request.UserAgent = "PlayniteMcp";
                request.Accept = "image/*";
                request.Timeout = request.ReadWriteTimeout = (int)Math.Max(1000, (deadline - DateTime.UtcNow).TotalMilliseconds);

                HttpWebResponse response;
                try
                {
                    response = (HttpWebResponse)request.GetResponse();
                }
                catch (WebException e) when (e.Response is HttpWebResponse error)
                {
                    response = error;
                }
                catch (WebException e)
                {
                    throw new McpToolException($"Could not download the image: {e.Message}");
                }

                using (response)
                {
                    var status = (int)response.StatusCode;
                    if (status >= 300 && status < 400 && response.Headers["Location"] != null)
                    {
                        uri = ParseUrl(new Uri(uri, response.Headers["Location"]).AbsoluteUri);
                        continue;
                    }

                    if (status != 200)
                    {
                        throw new McpToolException($"Could not download the image: the server answered {status}.");
                    }

                    if (response.ContentLength > MaxBytes)
                    {
                        throw TooLarge();
                    }

                    return Save(response.GetResponseStream(), deadline);
                }
            }

            throw new McpToolException("Could not download the image: too many redirects.");
        }

        private McpToolException TooLarge() => new McpToolException($"The image is larger than {MaxBytes / (1024 * 1024)} MB.");

        private static Uri ParseUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new McpToolException("Image URLs must be absolute http or https URLs.");
            }

            return uri;
        }

        /// <summary>Resolves the host, refuses it if any of its addresses is refused, and returns the address to use.</summary>
        private IPAddress CheckHost(Uri uri)
        {
            IPAddress[] addresses;
            try
            {
                addresses = IPAddress.TryParse(uri.Host.Trim('[', ']'), out var literal) ? new[] { literal } : Dns.GetHostAddresses(uri.DnsSafeHost);
            }
            catch (SocketException)
            {
                throw new McpToolException($"Could not download the image: the host '{uri.Host}' was not found.");
            }

            if (addresses.Length == 0 || addresses.Any(a => Refuse(uri.Host, a)))
            {
                throw new McpToolException("Images cannot be downloaded from this PC's own addresses or from link-local or unique-local addresses.");
            }

            return addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses[0];
        }

        public static bool IsLocal(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6Multicast || address.IsIPv6SiteLocal ||
                address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.Broadcast))
            {
                return true;
            }

            var bytes = address.GetAddressBytes();
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                // Unique local addresses, fc00::/7.
                return (bytes[0] & 0xFE) == 0xFC;
            }

            return bytes[0] == 0 || bytes[0] == 127 || (bytes[0] == 169 && bytes[1] == 254) || bytes[0] >= 224;
        }

        /// <summary>Whether the address belongs to one of this PC's network interfaces (LAN, VPN, tailnet, ...).</summary>
        public static bool IsThisPc(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            try
            {
                return System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                    .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                    .Any(u => u.Address.Equals(address));
            }
            catch (System.Net.NetworkInformation.NetworkInformationException)
            {
                return true;
            }
        }

        private ImageFile Save(Stream body, DateTime deadline)
        {
            var temp = ImageFiles.TempPath(".part");
            try
            {
                var head = new byte[16];
                var headLength = 0;
                long total = 0;
                using (var file = File.Create(temp))
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = body.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        if (headLength < head.Length)
                        {
                            var take = Math.Min(read, head.Length - headLength);
                            Array.Copy(buffer, 0, head, headLength, take);
                            headLength += take;
                        }

                        total += read;
                        if (total > MaxBytes)
                        {
                            throw TooLarge();
                        }

                        if (DateTime.UtcNow > deadline)
                        {
                            throw new McpToolException("Could not download the image: it took too long.");
                        }

                        file.Write(buffer, 0, read);
                    }
                }

                var extension = ImageFiles.DetectExtension(head, headLength)
                    ?? throw new McpToolException("The URL did not return a PNG, JPEG, GIF, BMP, WebP or ICO image.");
                var final = Path.ChangeExtension(temp, extension);
                File.Move(temp, final);
                return new ImageFile { Path = final, IsTemporary = true };
            }
            catch (IOException e)
            {
                File.Delete(temp);
                throw new McpToolException($"Could not download the image: {e.Message}");
            }
            catch
            {
                File.Delete(temp);
                throw;
            }
        }
    }
    /// <summary>Copies of game files and records, kept before a change replaces or deletes them.</summary>
    public static class Backups
    {
        private static readonly ILogger logger = LogManager.GetLogger();

        private static string Folder(string root, Guid gameId) => System.IO.Path.Combine(root, gameId.ToString());

        private static string Stamp() => DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>
        /// Copies a game's database file (cover, background, icon) and returns the copy's path, or null when there is
        /// nothing to copy (no backup folder, a web URL, or no file). Throws when the copy fails, so the change is not made.
        /// </summary>
        public static string CopyFile(IGameDatabaseAPI db, string root, Guid gameId, string label, string databasePath)
        {
            if (root == null || string.IsNullOrEmpty(databasePath) || databasePath.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var source = db.GetFullFilePath(databasePath);
            if (string.IsNullOrEmpty(source) || !File.Exists(source))
            {
                return null;
            }

            try
            {
                var folder = Folder(root, gameId);
                Directory.CreateDirectory(folder);
                var target = System.IO.Path.Combine(folder, $"{Stamp()}-{label}{System.IO.Path.GetExtension(source)}");
                File.Copy(source, target);
                return target;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                logger.Error(e, $"Could not back up {source}.");
                throw new McpToolException($"Could not back up the current {label} ({e.Message}), so nothing was changed.");
            }
        }

        /// <summary>Saves a game's stored fields as JSON and returns the file's path, or null without a backup folder.</summary>
        public static string SaveRecord(string root, Playnite.SDK.Models.Game game)
        {
            if (root == null)
            {
                return null;
            }

            try
            {
                var folder = Folder(root, game.Id);
                Directory.CreateDirectory(folder);
                var target = System.IO.Path.Combine(folder, $"{Stamp()}-game.json");
                File.WriteAllText(target, JsonConvert.SerializeObject(game, Formatting.Indented, recordSettings), new System.Text.UTF8Encoding(false));
                return target;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                logger.Error(e, $"Could not back up game {game.Id}.");
                throw new McpToolException($"Could not back up '{game.Name}' ({e.Message}), so nothing was removed.");
            }
        }

        private static readonly JsonSerializerSettings recordSettings = new JsonSerializerSettings
        {
            ContractResolver = new StoredFieldsResolver(),
            NullValueHandling = NullValueHandling.Ignore
        };

        /// <summary>Only properties with a public setter: what Playnite stores, without the values it computes on the fly.</summary>
        private class StoredFieldsResolver : DefaultContractResolver
        {
            protected override System.Collections.Generic.IList<JsonProperty> CreateProperties(Type type, MemberSerialization memberSerialization) =>
                base.CreateProperties(type, memberSerialization).Where(p => p.Writable).ToList();
        }
    }
}
