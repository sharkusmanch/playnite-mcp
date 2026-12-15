using System;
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

        /// <summary>Full access: read tools, and write tools when <see cref="AllowModifications"/> is on.</summary>
        public string Token { get; set; }

        /// <summary>Read tools only, whatever <see cref="AllowModifications"/> says.</summary>
        public string ReadOnlyToken { get; set; }

        public bool AllowModifications { get; set; } = false;

        /// <summary>Lets the game control tools install, uninstall and start games; they also need <see cref="AllowModifications"/>.</summary>
        public bool AllowGameControl { get; set; } = false;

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
    /// Where the server listens. "127.0.0.1" (the default) is this PC only. An IPv4 address of this PC (such as its
    /// Tailscale address) or "*" for every interface makes it reachable from other machines; Windows (HTTP.sys) then
    /// needs a URL reservation made once as administrator, and the firewall must let the port in.
    /// </summary>
    public static class ListenAddress
    {
        public const string Local = "127.0.0.1";
        public const string All = "*";

        /// <summary>The canonical form of an accepted address, or null when it is not one.</summary>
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
            return parts.Length == 4 && parts.All(p => p.Length > 0 && p.Length <= 3 && p.All(char.IsDigit) && (p.Length == 1 || p[0] != '0')) &&
                System.Net.IPAddress.TryParse(text, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                ? ip.ToString()
                : null;
        }

        public static bool IsLocal(string address) => (Normalize(address) ?? Local) == Local;

        /// <summary>The HTTP.sys prefix to register.</summary>
        public static string Prefix(string address, int port) => $"http://{(Normalize(address) == All ? "+" : Normalize(address) ?? Local)}:{port}/";

        /// <summary>The URL a client on this PC uses; for every interface that is still 127.0.0.1.</summary>
        public static string Endpoint(string address, int port) =>
            $"http://{(Normalize(address) == All ? Local : Normalize(address) ?? Local)}:{port}/mcp";

        /// <summary>The URL reservation that lets Playnite (not running as administrator) listen on a non-local address.</summary>
        public static string UrlAclCommand(int port) =>
            $"netsh http add urlacl url=http://+:{port}/ user=\"{Environment.UserDomainName}\\{Environment.UserName}\"";

        /// <summary>A firewall rule letting other machines reach the port (TCP, this port only).</summary>
        public static string FirewallCommand(int port) =>
            $"New-NetFirewallRule -DisplayName \"Playnite MCP Server\" -Direction Inbound -Protocol TCP -LocalPort {port} -Action Allow";

        /// <summary>What to tell the user when the server could not start.</summary>
        public static string StartFailure(Exception error, string address, int port)
        {
            var listener = error as System.Net.HttpListenerException;
            if (listener?.ErrorCode == 5 && !IsLocal(address))
            {
                return $"Windows refused to let Playnite listen on {Normalize(address)} port {port} (access denied). Run this once in an " +
                    $"administrator terminal, then save the settings again: {UrlAclCommand(port)}";
            }

            if (listener?.ErrorCode == 1214 || listener?.ErrorCode == 87)
            {
                return $"{Normalize(address)} is not an address of this PC right now (it may have changed, e.g. after a VPN renumbered it). " +
                    "Check the listen address in the extension settings.";
            }

            if (listener?.ErrorCode == 32 || listener?.ErrorCode == 183)
            {
                return $"Port {port} is already in use by another program. Choose another port in the extension settings.";
            }

            return $"Failed to start on {Normalize(address) ?? address} port {port}: {error.Message} Choose another port or listen address in the extension settings.";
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
        public bool AllowModifications { get; set; } = false;
        public bool AllowGameControl { get; set; } = false;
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
