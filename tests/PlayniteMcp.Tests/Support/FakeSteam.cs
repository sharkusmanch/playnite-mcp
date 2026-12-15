using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PlayniteMcp.Tools;

namespace PlayniteMcp.Tests
{
    /// <summary>
    /// A Steam install in a temp folder: libraryfolders.vdf, app manifests and content_log.txt in Steam's own formats
    /// (copied from a real install). steam.exe is never run: started commands are recorded. Any path outside the temp
    /// folder throws, so a test can never read or change the real Steam folder.
    /// </summary>
    public sealed class FakeSteam : ISteamClient, IDisposable
    {
        private readonly object sync = new object();
        private readonly TempDir root = new TempDir();
        private DateTime now = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);

        public FakeSteam()
        {
            // Like "C:\Program Files (x86)\Steam": spaces and parentheses in the path.
            SteamDir = Path.Combine(root.Path, "Program Files (x86)", "Steam");
            LibraryDir = Path.Combine(root.Path, "SteamLibrary");
            Directory.CreateDirectory(Path.Combine(SteamDir, "steamapps"));
            Directory.CreateDirectory(Path.Combine(SteamDir, "logs"));
            Directory.CreateDirectory(Path.Combine(LibraryDir, "steamapps"));
            SteamPath = SteamDir;
            Free[SteamDir] = 100_000_000_000;
            Free[LibraryDir] = 812_300_000_000;
            WriteLibraryFolders(SteamDir, LibraryDir);
        }

        public string Root => root.Path;
        public string SteamDir { get; }
        public string LibraryDir { get; }

        public string SteamPath { get; set; }
        public string SteamExe => SteamPath == null ? null : Path.Combine(SteamPath, "steam.exe");
        public bool Running { get; set; } = true;
        public int RunningChecks { get; private set; }

        public List<string[]> Started { get; } = new List<string[]>();
        public Exception StartError { get; set; }
        public Dictionary<string, long> Free { get; } = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Called before each wait of a watcher loop, with the number of waits so far.</summary>
        public Action<int> BeforeWait { get; set; }
        public int Waits { get; private set; }

        public string LogPath => Path.Combine(SteamDir, "logs", "content_log.txt");

        public bool IsRunning()
        {
            RunningChecks++;
            var running = Running;
            AfterRunningCheck?.Invoke(RunningChecks);
            return running;
        }

        /// <summary>Called after each IsRunning check with the number of checks so far, e.g. to make Steam exit.</summary>
        public Action<int> AfterRunningCheck { get; set; }

        /// <summary>Apps Steam's registry says are running (RunningAppID / Apps\&lt;id&gt;\Running).</summary>
        public HashSet<long> RunningApps { get; } = new HashSet<long>();

        public bool IsAppRunning(long appId) => RunningApps.Contains(appId);

        public string PreviousLogPath => Path.Combine(SteamDir, "logs", "content_log.previous.txt");

        /// <summary>Holds a file open with no sharing, as Steam may while writing it; dispose to release.</summary>
        public IDisposable Lock(string path) => new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        public Stream OpenRead(string path)
        {
            Guard(path);
            return File.Exists(path) ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete) : null;
        }

        public bool DirectoryExists(string path)
        {
            Guard(path);
            return Directory.Exists(path);
        }

        public long? FreeBytes(string path)
        {
            Guard(path);
            return Free.TryGetValue(path.TrimEnd('\\'), out var bytes) ? bytes : (long?)null;
        }

        public void Start(string fileName, string arguments)
        {
            if (StartError != null)
            {
                throw StartError;
            }

            lock (sync)
            {
                Started.Add(new[] { fileName, arguments });
            }

            OnStart?.Invoke(arguments);
        }

        /// <summary>Runs when steam.exe is "started", e.g. to write what Steam logs right away.</summary>
        public Action<string> OnStart { get; set; }

        public DateTime UtcNow
        {
            get { lock (sync) { return now; } }
            set { lock (sync) { now = value; } }
        }

        public async Task<bool> Delay(TimeSpan delay, CancellationToken token)
        {
            if (token.IsCancellationRequested)
            {
                return false;
            }

            BeforeWait?.Invoke(++Waits);
            UtcNow += delay;
            try
            {
                await Task.Delay(1, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }

            return !token.IsCancellationRequested;
        }

        private void Guard(string path)
        {
            var full = Path.GetFullPath(path);
            if (!full.StartsWith(root.Path, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("A test touched a path outside the fake Steam folder: " + path);
            }
        }

        private static string Escape(string path) => path.Replace("\\", "\\\\");

        /// <summary>libraryfolders.vdf as Steam writes it; the first path gets index "0".</summary>
        public void WriteLibraryFolders(params string[] paths)
        {
            var text = new StringBuilder("\"libraryfolders\"\n{\n");
            for (var i = 0; i < paths.Length; i++)
            {
                text.Append($"\t\"{i}\"\n\t{{\n\t\t\"path\"\t\t\"{Escape(paths[i])}\"\n\t\t\"label\"\t\t\"\"\n\t\t\"contentid\"\t\t\"1849748819588511439\"\n" +
                    "\t\t\"totalsize\"\t\t\"0\"\n\t\t\"update_clean_bytes_tally\"\t\t\"2147711196\"\n\t\t\"time_last_update_verified\"\t\t\"1797154676\"\n" +
                    "\t\t\"apps\"\n\t\t{\n\t\t\t\"228980\"\t\t\"353198675\"\n\t\t}\n\t}\n");
            }

            text.Append("}\n");
            File.WriteAllText(Path.Combine(SteamDir, "steamapps", "libraryfolders.vdf"), text.ToString());
        }

        public string ManifestPath(string library, long appId) => Path.Combine(library, "steamapps", $"appmanifest_{appId}.acf");

        /// <summary>An appmanifest_&lt;appid&gt;.acf as Steam writes it.</summary>
        public void WriteManifest(string library, long appId, string name, long stateFlags, string installDir,
            long bytesToDownload = 11457697024, long bytesDownloaded = 11457697024, long sizeOnDisk = 13907199569,
            long bytesToStage = 0, long bytesStaged = 0, long updateResult = 0)
        {
            var text =
                "\"AppState\"\n{\n" +
                $"\t\"appid\"\t\t\"{appId}\"\n" +
                "\t\"universe\"\t\t\"1\"\n" +
                $"\t\"LauncherPath\"\t\t\"{Escape(SteamExe ?? "")}\"\n" +
                $"\t\"name\"\t\t\"{name}\"\n" +
                $"\t\"StateFlags\"\t\t\"{stateFlags}\"\n" +
                $"\t\"installdir\"\t\t\"{installDir}\"\n" +
                "\t\"LastUpdated\"\t\t\"1797154694\"\n\t\"LastPlayed\"\t\t\"0\"\n" +
                $"\t\"SizeOnDisk\"\t\t\"{sizeOnDisk}\"\n" +
                "\t\"StagingSize\"\t\t\"0\"\n\t\"buildid\"\t\t\"20313671\"\n\t\"LastOwner\"\t\t\"76561198046971326\"\n" +
                "\t\"DownloadType\"\t\t\"1\"\n" + $"\t\"UpdateResult\"\t\t\"{updateResult}\"\n" +
                $"\t\"BytesToDownload\"\t\t\"{bytesToDownload}\"\n" +
                $"\t\"BytesDownloaded\"\t\t\"{bytesDownloaded}\"\n" +
                $"\t\"BytesToStage\"\t\t\"{bytesToStage}\"\n\t\"BytesStaged\"\t\t\"{bytesStaged}\"\n" +
                "\t\"TargetBuildID\"\t\t\"20313671\"\n\t\"AutoUpdateBehavior\"\t\t\"0\"\n" +
                $"\t\"InstalledDepots\"\n\t{{\n\t\t\"{appId + 1}\"\n\t\t{{\n\t\t\t\"manifest\"\t\t\"2021123861969525270\"\n\t\t\t\"size\"\t\t\"{sizeOnDisk}\"\n\t\t}}\n\t}}\n" +
                "\t\"SharedDepots\"\n\t{\n\t\t\"228989\"\t\t\"228980\"\n\t}\n" +
                "\t\"UserConfig\"\n\t{\n\t\t\"language\"\t\t\"english\"\n\t}\n" +
                "\t\"MountedConfig\"\n\t{\n\t\t\"language\"\t\t\"english\"\n\t}\n" +
                "}\n";
            File.WriteAllText(ManifestPath(library, appId), text);
        }

        public void DeleteManifest(string library, long appId) => File.Delete(ManifestPath(library, appId));

        public string MakeGameFolder(string library, string installDir)
        {
            var path = Path.Combine(library, "steamapps", "common", installDir);
            Directory.CreateDirectory(path);
            return path;
        }

        /// <summary>Appends content_log.txt lines, each with Steam's "[yyyy-MM-dd HH:mm:ss] " prefix.</summary>
        public void Log(params string[] lines)
        {
            var stamp = UtcNow.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            File.AppendAllText(LogPath, string.Concat(lines.Select(l => $"[{stamp}] {l}\r\n")));
        }

        public void Dispose() => root.Dispose();
    }
}
