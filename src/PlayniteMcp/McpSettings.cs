using System;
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
    /// Settings as written to config.json. Tokens are encrypted with DPAPI for the current Windows user, so
    /// other accounts that can read the ExtensionsData folder (such as sandbox accounts) cannot use them.
    /// Processes running as the same user can still decrypt them.
    /// </summary>
    public class StoredSettings
    {
        public bool Enabled { get; set; } = true;
        public int Port { get; set; } = McpSettings.DefaultPort;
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
