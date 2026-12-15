using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Playnite.SDK;

namespace PlayniteMcp.Tools
{
    /// <summary>
    /// Limits how many games the write tools may change per rolling hour. Lives as long as the plugin, so
    /// restarting the server (saving settings) does not reset it.
    /// </summary>
    public class ChangeBudget
    {
        private static readonly TimeSpan window = TimeSpan.FromHours(1);

        private readonly object sync = new object();
        private readonly Queue<Entry> recent = new Queue<Entry>();
        private readonly Func<DateTime> clock;

        public ChangeBudget(int maxChangesPerHour, Func<DateTime> clock = null)
        {
            MaxChangesPerHour = maxChangesPerHour;
            this.clock = clock ?? (() => DateTime.UtcNow);
        }

        /// <summary>Game changes allowed per rolling hour; 0 means no limit.</summary>
        public int MaxChangesPerHour { get; set; }

        public int Remaining
        {
            get
            {
                lock (sync)
                {
                    if (MaxChangesPerHour <= 0)
                    {
                        return int.MaxValue;
                    }

                    var since = clock() - window;
                    while (recent.Count > 0 && recent.Peek().Time <= since)
                    {
                        recent.Dequeue();
                    }

                    return Math.Max(0, MaxChangesPerHour - recent.Sum(r => r.Count));
                }
            }
        }

        private class Entry
        {
            public DateTime Time;
            public int Count;
        }

        public void Record(int count)
        {
            if (count <= 0)
            {
                return;
            }

            lock (sync)
            {
                recent.Enqueue(new Entry { Time = clock(), Count = count });
            }
        }
    }

    /// <summary>
    /// What the write tools of one running server may do. The plugin closes the gate on Playnite's UI thread
    /// before restarting the server, and writes check it on the UI thread too, so a write that was queued before
    /// the user turned modifications off can no longer run.
    /// Also keeps a journal of every change with the old and new value, for undoing changes by hand.
    /// </summary>
    public class WriteGate
    {
        /// <summary>Journal files above this size are moved to changes.1.jsonl, replacing the previous one.</summary>
        public const long MaxJournalBytes = 5 * 1024 * 1024;

        private static readonly ILogger logger = LogManager.GetLogger();
        private static readonly object journalLock = new object();

        private readonly string journalPath;
        private volatile bool open = true;

        public WriteGate(ChangeBudget budget, string journalPath)
        {
            Budget = budget;
            this.journalPath = journalPath;
        }

        /// <summary>No limit and no journal; for tools created without a plugin.</summary>
        public static WriteGate Unrestricted() => new WriteGate(new ChangeBudget(0), null);

        public ChangeBudget Budget { get; }

        public bool IsOpen => open;

        public void Close() => open = false;

        public void Journal(IEnumerable<JObject> entries)
        {
            if (journalPath == null)
            {
                return;
            }

            var lines = entries.Select(e => e.ToString(Formatting.None)).ToList();
            if (lines.Count == 0)
            {
                return;
            }

            try
            {
                lock (journalLock)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(journalPath));
                    var file = new FileInfo(journalPath);
                    if (file.Exists && file.Length > MaxJournalBytes)
                    {
                        var previous = Path.Combine(file.DirectoryName, Path.GetFileNameWithoutExtension(journalPath) + ".1.jsonl");
                        File.Delete(previous);
                        File.Move(journalPath, previous);
                    }

                    File.AppendAllText(journalPath, string.Join("\n", lines) + "\n", new UTF8Encoding(false));
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                // The change itself succeeded; losing the journal entry must not turn it into an error.
                logger.Error(e, $"Could not write the MCP change journal {journalPath}.");
            }
        }
    }
}
