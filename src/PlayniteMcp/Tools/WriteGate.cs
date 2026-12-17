using System;
using System.Collections.Generic;
using System.Globalization;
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

        public void Record(int count) => Record(count, clock());

        /// <summary>
        /// Takes <paramref name="count"/> changes if that many are left, in one step, so concurrent calls can't both take
        /// the last one. Returns the reservation (for <see cref="Release"/>), or null when too few are left.
        /// </summary>
        public object Reserve(int count)
        {
            lock (sync)
            {
                if (Remaining < count)
                {
                    return null;
                }

                var entry = new Entry { Time = clock(), Count = count };
                recent.Enqueue(entry);
                return entry;
            }
        }

        /// <summary>Gives back a reservation whose change did not happen.</summary>
        public void Release(object reservation)
        {
            if (reservation is Entry entry)
            {
                lock (sync)
                {
                    entry.Count = 0;
                }
            }
        }

        private void Record(int count, DateTime time)
        {
            if (count <= 0)
            {
                return;
            }

            lock (sync)
            {
                recent.Enqueue(new Entry { Time = time, Count = count });
            }
        }

        /// <summary>
        /// Counts the changes of the last hour recorded in a change journal, so restarting Playnite does not give a
        /// fresh allowance. Each journal line is one change. Unreadable files and lines are ignored.
        /// </summary>
        public void RestoreFrom(string journalPath)
        {
            try
            {
                if (journalPath == null || !File.Exists(journalPath))
                {
                    return;
                }

                var since = clock() - window;
                var times = new List<DateTime>();
                foreach (var line in File.ReadLines(journalPath))
                {
                    try
                    {
                        var entry = JObject.Parse(line);
                        var value = (string)entry["time"];
                        if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time) && time > since)
                        {
                            // A line stands for one change unless it says otherwise (a removal with an import exclusion, or
                            // 0 for the end of a Steam install that was counted when it started).
                            var changes = entry["changes"]?.Type == JTokenType.Integer ? Math.Max(0, (int)entry["changes"]) : 1;
                            times.AddRange(Enumerable.Repeat(time, changes));
                        }
                    }
                    catch (JsonException)
                    {
                    }
                }

                foreach (var time in times.OrderBy(t => t))
                {
                    Record(1, time);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                LogManager.GetLogger().Warn(e, "Could not read the MCP change journal to restore the hourly limit.");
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

        /// <summary>Folder for copies of files a change replaces or deletes, next to the journal; null without a journal.</summary>
        public string BackupDirectory => journalPath == null ? null : Path.Combine(Path.GetDirectoryName(journalPath), "backups");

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
