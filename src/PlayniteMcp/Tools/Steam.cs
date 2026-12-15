using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace PlayniteMcp.Tools
{
    /// <summary>
    /// Everything the game control tools need from the PC: Steam's registry values, its files, starting steam.exe,
    /// free disk space and the clock. Tests replace it so they never touch the real Steam folder or run steam.exe.
    /// </summary>
    public interface ISteamClient
    {
        /// <summary>Steam's folder (HKCU\Software\Valve\Steam SteamPath) with backslashes, or null when Steam is not installed.</summary>
        string SteamPath { get; }

        /// <summary>Full path of steam.exe (SteamExe, else SteamPath\steam.exe), or null.</summary>
        string SteamExe { get; }

        bool IsRunning();

        /// <summary>
        /// Whether Steam says the app is running (HKCU\Software\Valve\Steam RunningAppID, or Apps\&lt;appid&gt; Running), which
        /// also covers games started outside Playnite.
        /// </summary>
        bool IsAppRunning(long appId);

        /// <summary>Opens a file for reading while Steam may write it; null when it does not exist.</summary>
        Stream OpenRead(string path);

        bool DirectoryExists(string path);

        /// <summary>Free bytes on the drive of the path, or null when unknown.</summary>
        long? FreeBytes(string path);

        void Start(string fileName, string arguments);

        DateTime UtcNow { get; }

        /// <summary>Waits without holding a thread; false when the token was canceled first.</summary>
        Task<bool> Delay(TimeSpan delay, CancellationToken token);
    }

    /// <summary>The real PC.</summary>
    public class SteamClient : ISteamClient
    {
        private const string SteamKey = @"Software\Valve\Steam";

        public string SteamPath => Normalize(ReadValue("SteamPath"));

        public string SteamExe
        {
            get
            {
                var exe = Normalize(ReadValue("SteamExe"));
                if (exe != null)
                {
                    return exe;
                }

                var path = SteamPath;
                return path == null ? null : Path.Combine(path, "steam.exe");
            }
        }

        private static string ReadValue(string name)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(SteamKey))
            {
                return key?.GetValue(name) as string;
            }
        }

        private static string Normalize(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            try
            {
                return Path.GetFullPath(path.Trim().Replace('/', '\\'));
            }
            catch (Exception e) when (e is ArgumentException || e is NotSupportedException || e is PathTooLongException)
            {
                return null;
            }
        }

        public bool IsRunning()
        {
            var processes = Process.GetProcessesByName("steam");
            foreach (var process in processes)
            {
                process.Dispose();
            }

            return processes.Length > 0;
        }

        public bool IsAppRunning(long appId)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(SteamKey))
                {
                    if (key?.GetValue("RunningAppID") is int running && running != 0 && running == appId)
                    {
                        return true;
                    }

                    using (var app = key?.OpenSubKey(@"Apps\" + appId.ToString(CultureInfo.InvariantCulture)))
                    {
                        return app?.GetValue("Running") is int flag && flag != 0;
                    }
                }
            }
            catch (Exception e) when (e is System.Security.SecurityException || e is UnauthorizedAccessException || e is IOException)
            {
                return false;
            }
        }

        public Stream OpenRead(string path)
        {
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
            {
                return null;
            }
        }

        public bool DirectoryExists(string path) => Directory.Exists(path);

        public long? FreeBytes(string path)
        {
            try
            {
                var drive = new DriveInfo(Path.GetPathRoot(path));
                return drive.IsReady ? drive.AvailableFreeSpace : (long?)null;
            }
            catch (Exception e) when (e is ArgumentException || e is IOException || e is UnauthorizedAccessException)
            {
                return null;
            }
        }

        public void Start(string fileName, string arguments)
        {
            var info = new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(fileName)
            };
            using (Process.Start(info))
            {
            }
        }

        public DateTime UtcNow => DateTime.UtcNow;

        public async Task<bool> Delay(TimeSpan delay, CancellationToken token)
        {
            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
    }

    /// <summary>A node of Valve's KeyValues text format (libraryfolders.vdf, appmanifest_*.acf).</summary>
    public class VdfNode
    {
        public string Name { get; set; }

        /// <summary>The value of a key; null for a section.</summary>
        public string Value { get; set; }

        public List<VdfNode> Children { get; } = new List<VdfNode>();

        /// <summary>The first child with this name, ignoring case like Steam does; null when there is none.</summary>
        public VdfNode this[string name] => Children.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

        public string Get(string name) => this[name]?.Value;

        public long? GetLong(string name) =>
            long.TryParse(Get(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : (long?)null;
    }

    public static class Vdf
    {
        /// <summary>Parses KeyValues text into a root node whose children are the top-level keys.</summary>
        public static VdfNode Parse(string text)
        {
            var position = 0;
            var root = new VdfNode();
            ParseInto(root, text, ref position, topLevel: true);
            return root;
        }

        private static void ParseInto(VdfNode parent, string text, ref int position, bool topLevel)
        {
            while (true)
            {
                var key = Next(text, ref position, out var keyKind);
                if (keyKind == Token.End)
                {
                    if (!topLevel)
                    {
                        throw new FormatException("Unexpected end of file: a section is not closed.");
                    }

                    return;
                }

                if (keyKind == Token.Close)
                {
                    if (topLevel)
                    {
                        throw new FormatException("Unexpected '}'.");
                    }

                    return;
                }

                if (keyKind != Token.Text)
                {
                    throw new FormatException("Expected a key.");
                }

                var node = new VdfNode { Name = key };
                var value = Next(text, ref position, out var valueKind);
                if (valueKind == Token.Open)
                {
                    ParseInto(node, text, ref position, topLevel: false);
                }
                else if (valueKind == Token.Text)
                {
                    node.Value = value;
                }
                else
                {
                    throw new FormatException($"Expected a value or section for '{key}'.");
                }

                parent.Children.Add(node);
            }
        }

        private enum Token { Text, Open, Close, End }

        private static string Next(string text, ref int position, out Token kind)
        {
            while (position < text.Length)
            {
                var c = text[position];
                if (char.IsWhiteSpace(c))
                {
                    position++;
                }
                else if (c == '/' && position + 1 < text.Length && text[position + 1] == '/')
                {
                    while (position < text.Length && text[position] != '\n')
                    {
                        position++;
                    }
                }
                else if (c == '[')
                {
                    // Platform conditionals such as [$WIN32] after a value.
                    while (position < text.Length && text[position] != ']')
                    {
                        position++;
                    }

                    position++;
                }
                else
                {
                    break;
                }
            }

            if (position >= text.Length)
            {
                kind = Token.End;
                return null;
            }

            var first = text[position];
            if (first == '{' || first == '}')
            {
                position++;
                kind = first == '{' ? Token.Open : Token.Close;
                return null;
            }

            kind = Token.Text;
            var value = new StringBuilder();
            if (first == '"')
            {
                position++;
                while (position < text.Length && text[position] != '"')
                {
                    var c = text[position++];
                    if (c == '\\' && position < text.Length)
                    {
                        var escaped = text[position++];
                        value.Append(escaped == 'n' ? '\n' : escaped == 't' ? '\t' : escaped);
                    }
                    else
                    {
                        value.Append(c);
                    }
                }

                if (position >= text.Length)
                {
                    throw new FormatException("A quoted string is not closed.");
                }

                position++;
                return value.ToString();
            }

            while (position < text.Length && !char.IsWhiteSpace(text[position]) && "{}\"".IndexOf(text[position]) < 0)
            {
                value.Append(text[position++]);
            }

            return value.ToString();
        }
    }

    public class SteamLibraryFolder
    {
        /// <summary>The library's key in libraryfolders.vdf; +app_install takes it.</summary>
        public string Index { get; set; }

        public string Path { get; set; }

        public long? FreeBytes { get; set; }
    }

    /// <summary>What a steamapps\appmanifest_&lt;appid&gt;.acf says about an app.</summary>
    public class AppManifest
    {
        public const long FullyInstalledFlag = 4;

        /// <summary>UpdateRunning, UpdatePaused, UpdateStarted: an install or update is under way.</summary>
        public const long UpdateFlags = 256 | 512 | 1024;

        // The names Steam's AppStateFlags use, as in the Steam library add-on's SteamLocalService.
        private static readonly string[] flagNames =
        {
            "Uninstalled", "UpdateRequired", "FullyInstalled", "Encrypted", "Locked", "FilesMissing", "AppRunning", "FilesCorrupt",
            "UpdateRunning", "UpdatePaused", "UpdateStarted", "Uninstalling", "BackupRunning", null, null, null, "Reconfiguring",
            "Validating", "AddingFiles", "Preallocating", "Downloading", "Staging", "Committing", "UpdateStopping"
        };

        public long AppId { get; set; }
        public string Name { get; set; }
        public long StateFlags { get; set; }
        public string InstallDir { get; set; }
        public long? SizeOnDisk { get; set; }
        public long? BytesToDownload { get; set; }
        public long? BytesDownloaded { get; set; }
        public long? BytesToStage { get; set; }
        public long? BytesStaged { get; set; }

        /// <summary>Steam's result code for the last update; 0 is success. Its other values are not documented.</summary>
        public long? UpdateResult { get; set; }

        public SteamLibraryFolder Library { get; set; }
        public string ManifestPath { get; set; }

        /// <summary>Has the FullyInstalled flag, which is what the Steam library add-on treats as installed.</summary>
        public bool HasInstalledFlag => (StateFlags & FullyInstalledFlag) != 0;

        /// <summary>Installed and no install or update running: an install started by install_game has finished.</summary>
        public bool IsFullyInstalled => HasInstalledFlag && (StateFlags & UpdateFlags) == 0;

        public bool IsUpdating => (StateFlags & UpdateFlags) != 0;

        /// <summary>The UpdatePaused flag: queued behind another download or paused by the user. Only trusted with no bytes moving.</summary>
        public bool IsPaused => (StateFlags & 512) != 0;

        /// <summary>Downloaded plus written to disk: grows while an install makes progress in either phase.</summary>
        public long WorkDone => (BytesDownloaded ?? 0) + (BytesStaged ?? 0);

        /// <summary>Names of the set flags, bit 0 first; unknown bits as numbers.</summary>
        public List<string> StateNames => Enumerable.Range(0, 40)
            .Where(bit => (StateFlags & (1L << bit)) != 0)
            .Select(bit => bit < flagNames.Length && flagNames[bit] != null ? flagNames[bit] : (1L << bit).ToString(CultureInfo.InvariantCulture))
            .ToList();

        public static AppManifest Parse(string text)
        {
            var root = Vdf.Parse(text);
            var state = root["AppState"] ?? throw new FormatException("No AppState section.");
            return new AppManifest
            {
                AppId = state.GetLong("appid") ?? 0,
                Name = state.Get("name"),
                StateFlags = state.GetLong("StateFlags") ?? 0,
                InstallDir = state.Get("installdir"),
                SizeOnDisk = state.GetLong("SizeOnDisk"),
                BytesToDownload = state.GetLong("BytesToDownload"),
                BytesDownloaded = state.GetLong("BytesDownloaded"),
                BytesToStage = state.GetLong("BytesToStage"),
                BytesStaged = state.GetLong("BytesStaged"),
                UpdateResult = state.GetLong("UpdateResult")
            };
        }
    }

    /// <summary>Reads Steam's library folders, app manifests and content log through an <see cref="ISteamClient"/>.</summary>
    public class SteamLocal
    {
        /// <summary>The Steam library add-on's plugin id (SteamLibrary.cs); its games' GameId is the app id.</summary>
        public static readonly Guid PluginId = Guid.Parse("cb91dfc9-b977-43bf-8e70-55f46e410fab");

        /// <summary>How much of the end of content_log.txt is read; the file grows to several MB.</summary>
        public const int LogTailBytes = 256 * 1024;

        private static readonly Regex logTime = new Regex(@"^\[(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\]\s*");

        public SteamLocal(ISteamClient client)
        {
            Client = client;
        }

        public ISteamClient Client { get; }

        public string LogPath => Client.SteamPath == null ? null : Path.Combine(Client.SteamPath, "logs", "content_log.txt");

        /// <summary>The Steam app id of a game from the Steam library add-on; null for other games and for Steam mods and shortcuts.</summary>
        public static long? AppIdOf(Playnite.SDK.Models.Game game)
        {
            if (game.PluginId != PluginId)
            {
                return null;
            }

            return uint.TryParse(game.GameId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : (long?)null;
        }

        public static bool IsSteamGame(Playnite.SDK.Models.Game game) => game.PluginId == PluginId;

        public string ReadText(string path)
        {
            using (var stream = path == null ? null : Client.OpenRead(path))
            {
                if (stream == null)
                {
                    return null;
                }

                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    return reader.ReadToEnd();
                }
            }
        }

        /// <summary>
        /// Steam's libraries from steamapps\libraryfolders.vdf, like the Steam library add-on: Steam's own folder is always
        /// one, and folders that don't exist are left out. Free space is filled in when asked.
        /// </summary>
        public List<SteamLibraryFolder> Libraries(bool withFreeSpace = false)
        {
            var steamPath = Client.SteamPath;
            var libraries = new List<SteamLibraryFolder>();
            if (steamPath == null)
            {
                return libraries;
            }

            var text = ReadText(Path.Combine(steamPath, "steamapps", "libraryfolders.vdf"));
            if (text != null)
            {
                var root = Vdf.Parse(text);
                var folders = root["libraryfolders"] ?? root.Children.FirstOrDefault();
                foreach (var child in folders?.Children ?? new List<VdfNode>())
                {
                    if (!int.TryParse(child.Name, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                    {
                        continue;
                    }

                    // Older files give the path as the value, newer ones as a "path" key.
                    var path = child.Value ?? child.Get("path");
                    if (!string.IsNullOrWhiteSpace(path) && libraries.All(l => !SamePath(l.Path, path)))
                    {
                        libraries.Add(new SteamLibraryFolder { Index = child.Name, Path = path.Replace('/', '\\') });
                    }
                }
            }

            // The index is the file's key, which +app_install takes; Steam's own folder is "0" when the file doesn't list it,
            // unless "0" is taken, as there would then be no index to install into it with.
            if (libraries.All(l => !SamePath(l.Path, steamPath)) && libraries.All(l => l.Index != "0"))
            {
                libraries.Insert(0, new SteamLibraryFolder { Index = "0", Path = steamPath });
            }

            libraries = libraries.Where(l => Client.DirectoryExists(l.Path)).ToList();
            if (withFreeSpace)
            {
                foreach (var library in libraries)
                {
                    library.FreeBytes = Client.FreeBytes(library.Path);
                }
            }

            return libraries;
        }

        public static bool SamePath(string a, string b) =>
            string.Equals(Trim(a), Trim(b), StringComparison.OrdinalIgnoreCase);

        private static string Trim(string path)
        {
            if (path == null)
            {
                return null;
            }

            path = path.Trim().Replace('/', '\\');
            try
            {
                path = Path.GetFullPath(path);
            }
            catch (Exception e) when (e is ArgumentException || e is NotSupportedException || e is PathTooLongException)
            {
            }

            return path.TrimEnd('\\');
        }

        /// <summary>The app's manifest in any library, preferring one with the installed flag; null when no library has one.</summary>
        public AppManifest FindManifest(long appId, List<SteamLibraryFolder> libraries) => FindManifest(appId, libraries, out _);

        /// <summary>
        /// Like <see cref="FindManifest(long, List{SteamLibraryFolder})"/>; <paramref name="unreadable"/> is true when a manifest
        /// exists but could not be read or parsed (Steam writes it in place and may hold it open), so a null result does not
        /// mean the app has no manifest.
        /// </summary>
        public AppManifest FindManifest(long appId, List<SteamLibraryFolder> libraries, out bool unreadable)
        {
            AppManifest found = null;
            unreadable = false;
            foreach (var library in libraries)
            {
                var path = Path.Combine(library.Path, "steamapps", $"appmanifest_{appId.ToString(CultureInfo.InvariantCulture)}.acf");
                string text;
                try
                {
                    text = ReadText(path);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    unreadable = true;
                    continue;
                }

                if (text == null)
                {
                    continue;
                }

                AppManifest manifest;
                try
                {
                    manifest = AppManifest.Parse(text);
                }
                catch (FormatException)
                {
                    // Steam writes the file in place; a half-written one is read again on the next check.
                    unreadable = true;
                    continue;
                }

                manifest.Library = library;
                manifest.ManifestPath = path;
                if (found == null || (!found.HasInstalledFlag && manifest.HasInstalledFlag))
                {
                    found = manifest;
                }
            }

            return found;
        }

        /// <summary>
        /// The installed game's folder the way the Steam library add-on finds it: steamapps\common\&lt;installdir&gt;, else
        /// steamapps\music\&lt;installdir&gt;, else empty.
        /// </summary>
        public string InstallDirectory(AppManifest manifest)
        {
            if (manifest?.Library == null || string.IsNullOrEmpty(manifest.InstallDir))
            {
                return string.Empty;
            }

            foreach (var folder in new[] { "common", "music" })
            {
                var path = Path.Combine(manifest.Library.Path, "steamapps", folder, manifest.InstallDir);
                if (Client.DirectoryExists(path))
                {
                    return path;
                }
            }

            return string.Empty;
        }

        /// <summary>The current length of content_log.txt, so later reads only see what Steam writes afterwards.</summary>
        public long LogLength()
        {
            using (var stream = LogPath == null ? null : Client.OpenRead(LogPath))
            {
                return stream?.Length ?? 0;
            }
        }

        /// <summary>Where Steam moves content_log.txt when it starts a new one (at about 4 MB).</summary>
        public string PreviousLogPath => Client.SteamPath == null ? null : Path.Combine(Client.SteamPath, "logs", "content_log.previous.txt");

        /// <summary>
        /// Whole lines of content_log.txt from <paramref name="offset"/> on (at most the last <see cref="LogTailBytes"/>), and
        /// the offset to continue from. When the log is shorter than the offset, Steam has moved it to
        /// content_log.previous.txt: the rest of that file is read first, then the new log from its beginning.
        /// </summary>
        public List<string> ReadLog(ref long offset)
        {
            using (var stream = LogPath == null ? null : Client.OpenRead(LogPath))
            {
                if (stream == null)
                {
                    return new List<string>();
                }

                var lines = new List<string>();
                var next = offset;
                if (stream.Length < next)
                {
                    using (var previous = PreviousLogPath == null ? null : Client.OpenRead(PreviousLogPath))
                    {
                        if (previous != null && previous.Length >= next)
                        {
                            var previousOffset = next;
                            lines.AddRange(ReadWholeLines(previous, ref previousOffset));
                        }
                    }

                    next = 0;
                }

                lines.AddRange(ReadWholeLines(stream, ref next));
                offset = next;
                return lines;
            }
        }

        private static List<string> ReadWholeLines(Stream stream, ref long offset)
        {
            {
                var length = stream.Length;
                var start = offset;
                var cut = length - start > LogTailBytes;
                if (cut)
                {
                    start = length - LogTailBytes;
                }

                var buffer = new byte[length - start];
                stream.Seek(start, SeekOrigin.Begin);
                var read = 0;
                while (read < buffer.Length)
                {
                    var n = stream.Read(buffer, read, buffer.Length - read);
                    if (n == 0)
                    {
                        break;
                    }

                    read += n;
                }

                // Only whole lines: a last line Steam is still writing is read next time.
                var end = read == 0 ? -1 : Array.LastIndexOf(buffer, (byte)'\n', read - 1);
                if (end < 0)
                {
                    return new List<string>();
                }

                offset = start + end + 1;
                var lines = Encoding.UTF8.GetString(buffer, 0, end + 1).Split('\n').Select(l => l.TrimEnd('\r')).ToList();
                if (cut)
                {
                    // Reading started inside a line because of the size limit.
                    lines.RemoveAt(0);
                }

                return lines.Where(l => l.Length > 0).ToList();
            }
        }

        /// <summary>The last lines of content_log.txt about the app, newest last.</summary>
        public static List<string> LinesAbout(IEnumerable<string> lines, long appId, int count)
        {
            var pattern = new Regex(@"\bAppID " + appId.ToString(CultureInfo.InvariantCulture) + @"\b");
            var matching = lines.Where(l => pattern.IsMatch(l)).ToList();
            return matching.Skip(Math.Max(0, matching.Count - count)).ToList();
        }

        /// <summary>Content-log lines that end an install started by install_game without installing it.</summary>
        public static string InstallFailure(IEnumerable<string> lines, long appId)
        {
            var id = appId.ToString(CultureInfo.InvariantCulture);
            var failed = new Regex(@"\bFailed installing AppID " + id + @"\b|\bAppID " + id + @" finished uninstall\b");
            return lines.LastOrDefault(l => failed.IsMatch(l));
        }

        /// <summary>The timestamp a content-log line starts with, in local time, or null.</summary>
        public static DateTime? LineTime(string line)
        {
            var match = logTime.Match(line ?? "");
            return match.Success && DateTime.TryParseExact(match.Groups[1].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var time)
                ? time
                : (DateTime?)null;
        }
    }
}
