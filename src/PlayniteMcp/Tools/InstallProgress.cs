using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace PlayniteMcp.Tools
{
    /// <summary>
    /// Remembers, per Steam app, how far an install had got and when it last moved, so get_install_status can say whether it
    /// is progressing between calls (agents poll; one reading of the manifest cannot tell a stall from a slow phase).
    /// </summary>
    public class InstallProgress
    {
        /// <summary>No growth in downloaded + staged bytes for this long while Steam says it is running counts as stalled.</summary>
        public static readonly TimeSpan StallAfter = TimeSpan.FromMinutes(3);

        private class Reading
        {
            public long Work;
            public DateTime Seen;
            public DateTime LastChange;
        }

        private readonly object sync = new object();
        private readonly Dictionary<long, Reading> readings = new Dictionary<long, Reading>();
        private readonly Func<DateTime> now;

        public InstallProgress(Func<DateTime> now = null)
        {
            this.now = now ?? (() => DateTime.UtcNow);
        }

        /// <summary>
        /// Records this reading and describes progress: 'done', 'progressing' (true, false, or null before there are two
        /// readings), the rate since the previous reading, and how long the bytes have not moved.
        /// </summary>
        public JObject Observe(AppManifest manifest)
        {
            var at = now();
            var result = new JObject();
            var done = manifest.IsFullyInstalled;
            result["done"] = done;

            Reading previous;
            lock (sync)
            {
                readings.TryGetValue(manifest.AppId, out previous);
                if (done)
                {
                    readings.Remove(manifest.AppId);
                }
                else
                {
                    readings[manifest.AppId] = new Reading
                    {
                        Work = manifest.WorkDone,
                        Seen = at,
                        // A first reading, or bytes that went back (a new update started), restarts the clock.
                        LastChange = previous == null || manifest.WorkDone != previous.Work ? at : previous.LastChange
                    };
                }
            }

            if (done)
            {
                result["summary"] = "done: installed and no download or update running";
                return result;
            }

            if (manifest.BytesToDownload > 0)
            {
                result["download_percent"] = Percent(manifest.BytesDownloaded, manifest.BytesToDownload.Value);
            }

            if (manifest.BytesToStage > 0)
            {
                result["install_percent"] = Percent(manifest.BytesStaged, manifest.BytesToStage.Value);
            }

            if (manifest.UpdateResult != null && manifest.UpdateResult != 0)
            {
                result["update_result"] = manifest.UpdateResult;
            }

            var bytes = previous == null ? 0 : manifest.WorkDone - previous.Work;
            var seconds = previous == null ? 0 : (at - previous.Seen).TotalSeconds;
            if (previous != null && seconds > 0 && bytes >= 0)
            {
                result["since_last_check"] = new JObject
                {
                    ["seconds"] = Math.Round(seconds, 1),
                    ["bytes"] = bytes,
                    ["mb_per_second"] = Math.Round(bytes / seconds / 1e6, 1)
                };
            }

            // Bytes moving is the evidence; the flags only explain why they are not.
            if (bytes > 0)
            {
                result["progressing"] = true;
                result["summary"] = "progressing";
                return result;
            }

            if (manifest.IsPaused)
            {
                result["progressing"] = false;
                result["summary"] = "paused (queued behind another download, or paused in Steam)";
                return result;
            }

            if (!manifest.IsUpdating)
            {
                result["progressing"] = false;
                result["summary"] = manifest.HasInstalledFlag
                    ? "not running: Steam has an update pending but is not downloading it"
                    : "not running: not installed and no download under way";
                return result;
            }

            if (previous == null)
            {
                result["progressing"] = null;
                result["summary"] = "running; call again (or pass wait_seconds) to see whether it is progressing";
                return result;
            }

            var still = at - previous.LastChange;
            result["no_progress_for_seconds"] = (long)still.TotalSeconds;
            if (still >= StallAfter)
            {
                result["progressing"] = false;
                result["summary"] = $"stalled: no bytes downloaded or installed for {(long)still.TotalMinutes} minutes while Steam says it is running";
            }
            else
            {
                // Steam writes the manifest every few seconds, and some phases (allocating, verifying) move no bytes.
                result["progressing"] = null;
                result["summary"] = "running, no new bytes since the last check yet; check again in a minute";
            }
            return result;
        }

        private static double Percent(long? done, long total) => Math.Round(100.0 * (done ?? 0) / total, 1);
    }
}
