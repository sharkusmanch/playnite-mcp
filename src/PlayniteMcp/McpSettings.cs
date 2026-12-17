using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace PlayniteMcp
{
    /// <summary>Plugin settings as used at runtime, with tokens in plain text.</summary>
    public class McpSettings
    {
        public const int DefaultPort = 39821;

        public bool Enabled { get; set; } = true;
        public int Port { get; set; } = DefaultPort;

        /// <summary>See <see cref="PlayniteMcp.ListenAddress"/>; 127.0.0.1 unless the user chose otherwise.</summary>
        public string ListenAddress { get; set; } = PlayniteMcp.ListenAddress.Local;

        /// <summary>Accept the full-access token from other machines; off by default, so they only get read tools.</summary>
        public bool AllowRemoteFullAccess { get; set; } = false;

        /// <summary>Full access: read tools, and write tools when <see cref="AllowModifications"/> is on.</summary>
        public string Token { get; set; }

        /// <summary>Read tools only, whatever <see cref="AllowModifications"/> says.</summary>
        public string ReadOnlyToken { get; set; }

        public bool AllowModifications { get; set; } = false;

        /// <summary>Lets the game control tools install, uninstall and start games; they also need <see cref="AllowModifications"/>.</summary>
        public bool AllowGameControl { get; set; } = false;

        /// <summary>Lets run_extension_action run other extensions' menu items; it also needs <see cref="AllowModifications"/>.</summary>
        public bool AllowExtensionActions { get; set; } = false;

        /// <summary>Lets other extensions' integration write tools run; they also need <see cref="AllowModifications"/>. Read tools always run.</summary>
        public bool AllowExtensionIntegrations { get; set; } = false;

        /// <summary>Steam library install_game uses when none is given: a path or drive letter; empty means the one with the most free space.</summary>
        public string DefaultSteamLibrary { get; set; }

        /// <summary>Game changes the write tools may make per rolling hour; 0 means no limit.</summary>
        public int MaxChangesPerHour { get; set; } = DefaultMaxChangesPerHour;

        public const int DefaultMaxChangesPerHour = 500;

        public McpSettings Clone()
        {
            return (McpSettings)MemberwiseClone();
        }

        public static string GenerateToken()
        {
            var bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }

            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
    }

    /// <summary>
    /// Where the server listens: a list of addresses. 127.0.0.1 (this PC) is always part of it, so local clients never
    /// depend on a VPN. IPv4 addresses of this PC (such as its Tailscale address) or "*" for every interface make it
    /// reachable from other machines; Windows (HTTP.sys) then needs a URL reservation per address, made once as
    /// administrator, and the firewall must let the port in.
    /// </summary>
    public static class ListenAddress
    {
        public const string Local = "127.0.0.1";
        public const string All = "*";

        /// <summary>The canonical form of one accepted address, or null when it is not one.</summary>
        public static string Normalize(string text)
        {
            text = text?.Trim();
            if (string.IsNullOrEmpty(text) || string.Equals(text, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                return Local;
            }

            if (text == "*" || text == "+" || text == "0.0.0.0" || string.Equals(text, "all", StringComparison.OrdinalIgnoreCase))
            {
                return All;
            }

            // Four dotted decimal numbers only: IPAddress.TryParse also takes "1" or "1.2", and may read "010" as octal.
            var parts = text.Split('.');
            if (parts.Length != 4 || !parts.All(p => p.Length > 0 && p.Length <= 3 && p.All(c => c >= '0' && c <= '9') && (p.Length == 1 || p[0] != '0')) ||
                !System.Net.IPAddress.TryParse(text, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            {
                return null;
            }

            var bytes = ip.GetAddressBytes();
            // Other loopback addresses are this PC too; multicast and broadcast can never be listened on.
            return bytes[0] == 127 ? Local : bytes[0] >= 224 ? null : ip.ToString();
        }

        /// <summary>
        /// The canonical form of a list (comma, semicolon or space separated): 127.0.0.1 first, then the other addresses,
        /// or "*" alone. Null when any entry is not an address.
        /// </summary>
        public static string NormalizeList(string text)
        {
            var entries = (text ?? "").Split(new[] { ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            var addresses = new List<string> { Local };
            foreach (var entry in entries)
            {
                var address = Normalize(entry);
                if (address == null)
                {
                    return null;
                }

                if (!addresses.Contains(address))
                {
                    addresses.Add(address);
                }
            }

            return addresses.Contains(All) ? All : string.Join(", ", addresses);
        }

        /// <summary>The addresses of a normalized list.</summary>
        public static List<string> Split(string list) =>
            (NormalizeList(list) ?? Local).Split(new[] { ", " }, StringSplitOptions.None).ToList();

        public static bool IsLocal(string list) => (NormalizeList(list) ?? Local) == Local;

        /// <summary>The addresses other machines can use (all but 127.0.0.1).</summary>
        public static List<string> Remote(string list) => Split(list).Where(a => a != Local).ToList();

        /// <summary>The HTTP.sys prefix to register for one address.</summary>
        public static string Prefix(string address, int port) => $"http://{(Normalize(address) == All ? "+" : Normalize(address) ?? Local)}:{port}/";

        /// <summary>The URL clients on this PC use: always 127.0.0.1.</summary>
        public static string Endpoint(string list, int port) => $"http://{Local}:{port}/mcp";

        /// <summary>
        /// The URL reservations that let Playnite (not running as administrator) listen on the list's other addresses.
        /// HTTP.sys keeps each kind of host apart: a reservation for http://+:port/ does not cover http://100.64.0.1:port/.
        /// Once a port has any reservation, every address on it needs one, 127.0.0.1 included (verified on Windows 11):
        /// without it 127.0.0.1 is refused, or, if it was registered first, the other address conflicts with it.
        /// With "*" only the wildcard is registered, and it serves 127.0.0.1 too.
        /// </summary>
        public static List<string> UrlAclCommands(string list, int port)
        {
            var remote = Remote(list);
            var addresses = remote.Count == 0 || remote.Contains(All) ? remote : new[] { Local }.Concat(remote).ToList();
            return addresses.Select(a => UrlAclCommand(a, port)).ToList();
        }

        public static string UrlAclCommand(string address, int port) =>
            $"netsh http add urlacl url={Prefix(address, port)} user=\"{Environment.UserDomainName}\\{Environment.UserName}\"";

        /// <summary>
        /// A firewall rule letting other machines reach the port. For Tailscale addresses (100.64.0.0/10) it only admits the
        /// tailnet; otherwise only private networks.
        /// </summary>
        public static string FirewallCommand(string list, int port)
        {
            var remote = Remote(list);
            var tailnetOnly = remote.Count > 0 && remote.All(IsTailnet);
            return $"New-NetFirewallRule -DisplayName \"Playnite MCP Server\" -Direction Inbound -Protocol TCP -LocalPort {port} -Action Allow " +
                (tailnetOnly ? "-RemoteAddress 100.64.0.0/10" : "-Profile Private");
        }

        /// <summary>Tailscale's address range, 100.64.0.0/10 (carrier-grade NAT space).</summary>
        public static bool IsTailnet(string address)
        {
            var normalized = Normalize(address);
            if (normalized == null || normalized == All || normalized == Local)
            {
                return false;
            }

            var bytes = System.Net.IPAddress.Parse(normalized).GetAddressBytes();
            return bytes[0] == 100 && (bytes[1] & 0xC0) == 64;
        }

        /// <summary>What to tell the user when the server could not listen on <paramref name="address"/>.</summary>
        public static string StartFailure(Exception error, string address, int port)
        {
            var listener = error as System.Net.HttpListenerException;
            var normalized = Normalize(address) ?? address;
            if (listener?.ErrorCode == 5 && normalized == Local)
            {
                // Without administrator rights 127.0.0.1 is allowed until the port has any reservation; then it needs its own.
                return $"Windows refused to let Playnite listen on 127.0.0.1 port {port} (access denied). This port has a URL reservation " +
                    $"(see: netsh http show urlacl), and then 127.0.0.1 needs one too. Run once in an administrator terminal: {UrlAclCommand(Local, port)} " +
                    "Or remove the port's other reservations, or choose another port.";
            }

            if (listener?.ErrorCode == 5)
            {
                return $"Windows refused (access denied). Either its URL reservation is missing (run once in an administrator terminal: " +
                    $"{UrlAclCommand(normalized, port)}), " +
                    $"or {normalized} is not an address of this PC right now (e.g. Tailscale is not connected or its address changed).";
            }

            if (listener?.ErrorCode == 1214 || listener?.ErrorCode == 87)
            {
                return $"{normalized} is not an address of this PC right now (e.g. Tailscale is not connected or its address changed).";
            }

            if (listener?.ErrorCode == 183 && normalized != Local && normalized != All)
            {
                // Seen when 127.0.0.1 was registered before the port had reservations: it then needs one, and a fresh start.
                return $"Windows reports a conflict on {normalized} port {port}. Once the port has a URL reservation, 127.0.0.1 needs one too " +
                    $"(administrator terminal: {UrlAclCommand(Local, port)}); then restart Playnite.";
            }

            if (listener?.ErrorCode == 32 || listener?.ErrorCode == 183)
            {
                return $"Port {port} is already in use by another program. Choose another port in the extension settings.";
            }

            return $"Failed to start on {normalized} port {port}: {error.Message} Choose another port or listen address in the extension settings.";
        }
    }
    /// <summary>
    /// Settings as written to config.json. Tokens are encrypted with DPAPI for the current Windows user, so
    /// other accounts that can read the ExtensionsData folder (such as sandbox accounts) cannot use them.
    /// Processes running as the same user can still decrypt them.
    /// </summary>
    public class StoredSettings
    {
        public bool Enabled { get; set; } = true;
        public int Port { get; set; } = McpSettings.DefaultPort;
        public string ListenAddress { get; set; } = PlayniteMcp.ListenAddress.Local;
        public bool AllowRemoteFullAccess { get; set; } = false;
        public bool AllowModifications { get; set; } = false;
        public bool AllowGameControl { get; set; } = false;
        public bool AllowExtensionActions { get; set; } = false;
        public bool AllowExtensionIntegrations { get; set; } = false;
        public string DefaultSteamLibrary { get; set; }
        public int MaxChangesPerHour { get; set; } = McpSettings.DefaultMaxChangesPerHour;

        /// <summary>Plain-text token written by earlier versions. Read once, then replaced by <see cref="ProtectedToken"/>.</summary>
        public string Token { get; set; }

        public string ProtectedToken { get; set; }
        public string ProtectedReadOnlyToken { get; set; }
    }

    public static class TokenProtection
    {
        private static readonly byte[] entropy = Encoding.UTF8.GetBytes("PlayniteMcpFork access token v1");

        public static string Protect(string token)
        {
            if (string.IsNullOrEmpty(token))
            {
                return null;
            }

            var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(token), entropy, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(data);
        }

        /// <summary>Returns null when there is nothing to decrypt or it was encrypted by another user or machine.</summary>
        public static string Unprotect(string protectedToken)
        {
            if (string.IsNullOrEmpty(protectedToken))
            {
                return null;
            }

            try
            {
                var data = ProtectedData.Unprotect(Convert.FromBase64String(protectedToken), entropy, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(data);
            }
            catch (Exception e) when (e is CryptographicException || e is FormatException)
            {
                return null;
            }
        }
    }
}
