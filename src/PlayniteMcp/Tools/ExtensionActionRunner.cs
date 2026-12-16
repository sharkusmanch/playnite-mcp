using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Newtonsoft.Json.Linq;
using Playnite.SDK;
using Playnite.SDK.Plugins;
using PlayniteMcp.Mcp;

namespace PlayniteMcp.Tools
{
    /// <summary>Playnite's open windows. Every member is called on Playnite's UI thread.</summary>
    public interface IPlayniteWindows
    {
        IList<object> Open();

        /// <summary>Whether the window has loaded, so its bound texts are filled in.</summary>
        bool IsReady(object window);

        /// <summary>
        /// Whether the window is Playnite's progress window (IDialogsFactory.ActivateGlobalProgress). It shows work in
        /// progress, not a question; Playnite removes its close button so nobody closes it early.
        /// </summary>
        bool IsProgress(object window);

        /// <summary>The window's title, texts and buttons, for the assistant to read.</summary>
        JObject Describe(object window);

        void Close(object window);
    }

    /// <summary>The WPF windows of Playnite's application.</summary>
    public class WpfWindows : IPlayniteWindows
    {
        private const int MaxTexts = 20;
        private const int MaxTextLength = 300;

        public IList<object> Open() => Application.Current?.Windows.Cast<object>().ToList() ?? new List<object>();

        public bool IsReady(object window) => !(window is Window w) || w.IsLoaded;

        // Playnite.DesktopApp.Windows.ProgressWindow and Playnite.FullscreenApp.Windows.ProgressWindow.
        public bool IsProgress(object window) =>
            window?.GetType().Name == "ProgressWindow" && window.GetType().Namespace?.StartsWith("Playnite.", StringComparison.Ordinal) == true;

        public JObject Describe(object window)
        {
            var result = new JObject();
            if (!(window is Window w))
            {
                return result;
            }

            LibraryIndex.AddIfSet(result, "title", Clip(w.Title));
            var buttons = new List<string>();
            var texts = new List<string>();
            Walk(w, buttons, texts, 0);
            var shownTexts = texts.Where(t => !buttons.Contains(t)).Distinct().Take(MaxTexts).ToList();
            if (shownTexts.Count > 0)
            {
                result["text"] = new JArray(shownTexts);
            }

            // Single characters are title bar glyphs (Marlett "0", "1", "r" for minimize, maximize, close).
            var labels = buttons.Where(b => b.Length > 1).Distinct().Take(MaxTexts).ToList();
            if (labels.Count > 0)
            {
                result["buttons"] = new JArray(labels);
            }

            return result;
        }

        public void Close(object window) => (window as Window)?.Close();

        private static string Clip(string text)
        {
            text = text?.Trim();
            return string.IsNullOrEmpty(text) ? null : text.Length > MaxTextLength ? text.Substring(0, MaxTextLength) + "…" : text;
        }

        /// <summary>Texts in the visual tree (templates included) or, before the window rendered, the logical tree.</summary>
        private static void Walk(DependencyObject node, List<string> buttons, List<string> texts, int depth)
        {
            if (node == null || depth > 60 || texts.Count > MaxTexts * 3 || buttons.Count > MaxTexts * 3)
            {
                return;
            }

            if (node is UIElement element && element.Visibility != Visibility.Visible)
            {
                return;
            }

            switch (node)
            {
                case Button button when button.Content is string label:
                    AddText(buttons, label.Replace("_", ""));
                    break;
                case Button button when button.Content is TextBlock block:
                    AddText(buttons, block.Text.Replace("_", ""));
                    break;
                case TextBlock block:
                    AddText(texts, block.Text);
                    break;
                case TextBox box:
                    AddText(texts, box.Text);
                    break;
            }

            var children = node is Visual || node is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetChildrenCount(node) : 0;
            if (children > 0)
            {
                for (var i = 0; i < children; i++)
                {
                    Walk(VisualTreeHelper.GetChild(node, i), buttons, texts, depth + 1);
                }
            }
            else
            {
                foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
                {
                    Walk(child, buttons, texts, depth + 1);
                }
            }
        }

        private static void AddText(List<string> list, string text)
        {
            var clipped = Clip(text);
            if (clipped != null)
            {
                list.Add(clipped);
            }
        }
    }

    /// <summary>
    /// Runs one menu item another extension offers, as a click would: on Playnite's UI thread, with the same arguments
    /// Playnite passes. Items were written for someone at the PC, so the tool watches what the item does for a while:
    /// windows it opens (closed unanswered by default, which cancels a confirmation) and notifications it posts (how
    /// most extensions report a result).
    /// </summary>
    public class RunExtensionActionTool : IMcpExtensionActionTool
    {
        public const int MaxGames = ListExtensionActionsTool.MaxGames;
        public const int DefaultWaitSeconds = 10;
        public const int MaxWaitSeconds = 120;
        public const string Nothing = "Nothing was run.";

        private static readonly ILogger logger = LogManager.GetLogger();

        /// <summary>One item at a time: two items' dialogs would be told apart only by timing.</summary>
        private static readonly SemaphoreSlim running = new SemaphoreSlim(1, 1);

        private readonly IPlayniteAPI api;
        private readonly WriteGate gate;
        private readonly IPlayniteWindows windows;
        private readonly TimeSpan pollInterval;
        private readonly TimeSpan quiet;

        public RunExtensionActionTool(IPlayniteAPI api, WriteGate gate = null, IPlayniteWindows windows = null, TimeSpan? pollInterval = null, TimeSpan? quiet = null)
        {
            this.api = api;
            this.gate = gate ?? WriteGate.Unrestricted();
            this.windows = windows ?? new WpfWindows();
            this.pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(250);
            this.quiet = quiet ?? TimeSpan.FromSeconds(1.5);
        }

        public string Name => "run_extension_action";

        public string Description =>
            "Run a menu item of another Playnite extension, as if the user clicked it: an 'action' id from list_extension_actions, " +
            "with the same 'ids' it was listed with for game menu items. Only when the user asks for it: items do whatever their " +
            "extension does, and the journal cannot undo them. List again first: items change with the games and the extension's " +
            "state. The call watches the item for up to wait_seconds and returns the windows it opened and the notifications it " +
            "posted (most extensions report results as notifications). Windows the item opens are closed unanswered (which " +
            "cancels a confirmation) unless dialogs is 'leave', which leaves them for someone at the PC. Playnite's progress " +
            "windows are never closed: the call waits for them, and reports the item as still working if one outlasts the wait. A result without " +
            "notifications does not mean the item failed: some work on in the background or report nothing.";

        public JObject InputSchema => new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["action"] = new JObject { ["type"] = "string", ["description"] = "The item's 'action' id from list_extension_actions." },
                ["ids"] = new JObject
                {
                    ["type"] = "array",
                    ["items"] = new JObject { ["type"] = "string" },
                    ["description"] = $"For game menu items: the game ids the item was listed with, up to {MaxGames}."
                },
                ["dialogs"] = new JObject
                {
                    ["type"] = "string",
                    ["enum"] = new JArray("close", "leave"),
                    ["description"] = "'close' (default): close windows the item opens without answering them. 'leave': leave them open for someone at the PC."
                },
                ["wait_seconds"] = new JObject
                {
                    ["type"] = "integer",
                    ["description"] = $"How long to watch the item (default {DefaultWaitSeconds}, max {MaxWaitSeconds}). Returns sooner once it finished and posted a notification."
                }
            },
            ["required"] = new JArray("action")
        };

        private class Run
        {
            public ExtensionMenus.Entry Entry;
            public string ExtensionName;
            public HashSet<object> WindowsBefore;
            public HashSet<string> NotificationsBefore;

            /// <summary>When the item returned or a progress window it opened finished; UI thread only.</summary>
            public DateTime? LastOwnActivity;

            /// <summary>New notifications beyond <see cref="MaxNotifications"/>.</summary>
            public int MoreNotifications;
        }

        public const int MaxNotifications = 20;

        /// <summary>A window that opens this long after the item last did something is not taken for the item's.</summary>
        public static readonly TimeSpan OwnWindowGrace = TimeSpan.FromSeconds(3);

        public object Execute(JObject arguments)
        {
            var actionId = Args.String(arguments, "action")?.Trim() ?? throw new McpToolException("'action' is required.");
            var games = ExtensionMenus.Games(api, arguments, MaxGames);
            var leave = Args.Enum(arguments, "dialogs", new[] { "close", "leave" }, "close") == "leave";
            var wait = TimeSpan.FromSeconds(Args.Int(arguments, "wait_seconds", DefaultWaitSeconds, 1, MaxWaitSeconds));

            if (!running.Wait(0))
            {
                throw new McpToolException($"Another extension action is still being watched. Try again when it has returned. {Nothing}");
            }

            try
            {
                return Execute(actionId, games, leave, wait);
            }
            finally
            {
                running.Release();
            }
        }

        private JObject Execute(string actionId, List<Playnite.SDK.Models.Game> games, bool leave, TimeSpan wait)
        {
            var dispatcher = api.MainView.UIDispatcher;
            var call = Guid.NewGuid().ToString("N").Substring(0, 12);
            var run = PresetFormat.OnUiThread(api, () =>
            {
                if (!gate.IsOpen)
                {
                    throw new McpToolException(WriteTool.GateClosedMessage);
                }

                if (gate.Budget.Remaining < 1)
                {
                    throw new McpToolException(
                        $"No more changes are allowed in the next hour (limit {gate.Budget.MaxChangesPerHour} per hour, set in the Playnite MCP Server settings). {Nothing}");
                }

                var extensions = ExtensionMenus.Collect(api, games, mainMenu: true);
                var found = extensions.SelectMany(e => e.Entries.Select(entry => Tuple.Create(e, entry))).FirstOrDefault(t => t.Item2.ActionId == actionId);
                if (found == null)
                {
                    var where = games.Count == 0
                        ? "among the app-wide items (main menu, global search, top panel, sidebar). Game menu items need the 'ids' they were listed with"
                        : "among the app-wide items or in the game menu for these games";
                    throw new McpToolException($"No item has action '{actionId}' {where}. Items change with the games and each extension's state: " +
                        $"list them again with list_extension_actions. {Nothing}");
                }

                var chosen = found.Item2;

                // Charged and journaled with the checks, before it runs: an item may never return (a dialog left for the user).
                gate.Budget.Record(1);
                gate.Journal(new[]
                {
                    new JObject
                    {
                        ["time"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                        ["tool"] = Name,
                        ["call"] = call,
                        ["extension"] = found.Item1.Name,
                        ["menu"] = chosen.Kind.Replace('_', ' ') + (string.IsNullOrEmpty(chosen.Menu) ? "" : " | " + chosen.Menu),
                        ["label"] = chosen.Label,
                        ["ids"] = new JArray(chosen.Kind == ExtensionMenus.GameMenu ? games.Select(g => g.Id.ToString()) : Enumerable.Empty<string>())
                    }
                });

                return new Run
                {
                    Entry = chosen,
                    ExtensionName = found.Item1.Name,
                    WindowsBefore = new HashSet<object>(windows.Open()),
                    NotificationsBefore = new HashSet<string>(Notifications().Select(Key))
                };
            });

            var entry = run.Entry;
            var result = new JObject { ["extension"] = run.ExtensionName, ["kind"] = entry.Kind };
            LibraryIndex.AddIfSet(result, "menu", entry.Menu);
            result["label"] = entry.Label;
            if (entry.Kind == ExtensionMenus.GameMenu)
            {
                result["games"] = new JArray(games.Select(g => g.Name));
            }

            result["call"] = call;

            var returned = new ManualResetEventSlim();
            Exception error = null;
            var cancelled = false;
            dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    // The user may have turned writes off since the checks.
                    if (!gate.IsOpen)
                    {
                        cancelled = true;
                        return;
                    }

                    entry.Invoke(games);
                }
                catch (Exception e)
                {
                    error = e;
                    logger.Error(e, $"MCP run_extension_action: '{entry.Label}' of {run.ExtensionName} failed.");
                }
                finally
                {
                    // Set on the UI thread, where Poll reads it.
                    run.LastOwnActivity = DateTime.UtcNow;
                    returned.Set();
                }
            }));

            var seen = new Dictionary<object, JObject>();
            var notifications = new JArray();
            var seenNotifications = new HashSet<string>(run.NotificationsBefore);
            var start = DateTime.UtcNow;
            var lastEvent = start;
            var busy = false;
            var open = 0;
            var working = 0;
            while (true)
            {
                var now = DateTime.UtcNow;
                busy = !Poll(dispatcher, run, returned, seen, seenNotifications, notifications, leave, out open, out working, out var changed);
                if (changed)
                {
                    lastEvent = now;
                }

                // Done once the item returned, nothing it opened is still open, and it reported something a while ago.
                if (returned.IsSet && open == 0 && working == 0 && notifications.Count > 0 && now - lastEvent >= quiet)
                {
                    break;
                }

                if (now - start >= wait)
                {
                    break;
                }

                Thread.Sleep(pollInterval);
            }

            if (cancelled)
            {
                result["error"] = "Not run: writes or extension actions were turned off before the item started.";
            }
            else if (error != null)
            {
                result["error"] = $"{error.GetType().Name}: {error.Message}";
            }

            result["returned"] = returned.IsSet && !cancelled;

            // A poll the UI thread never finished may still be running: copy under its lock.
            JArray windowRows;
            lock (seen)
            {
                windowRows = new JArray(seen.Values.Select(w => w.DeepClone()));
                if (notifications.Count > 0)
                {
                    result["notifications"] = notifications.DeepClone();
                }

                if (run.MoreNotifications > 0)
                {
                    result["more_notifications"] = run.MoreNotifications;
                }
            }

            if (windowRows.Count > 0)
            {
                result["windows"] = windowRows;
            }

            var notes = new List<string>();
            var closed = windowRows.Count(w => (bool?)w["closed"] == true);
            var unrelated = windowRows.Count(w => w["not_closed"] != null);
            if (unrelated > 0)
            {
                notes.Add($"{unrelated} window(s) opened well after the item returned were left open: they may be someone's at the PC, not the item's.");
            }

            if (closed > 0)
            {
                notes.Add($"The item opened {closed} window(s), closed unanswered: what it asked or showed is under 'windows'. " +
                    "If it asked for a confirmation, the item was cancelled; it needs someone at the PC (or dialogs 'leave').");
            }

            if (open > 0)
            {
                notes.Add($"{open} window(s) the item opened are still open on the PC, waiting for someone there.");
            }

            if (working > 0)
            {
                notes.Add($"The item is still working: its progress window is open after {wait.TotalSeconds:0} s. " +
                    "Check its effect later, or run with a longer wait_seconds.");
            }

            if (busy)
            {
                notes.Add("Playnite's window did not respond at the end of the wait: the item may still be working on the UI thread.");
            }

            if (!returned.IsSet && open == 0 && working == 0 && !busy)
            {
                notes.Add($"The item had not returned after {wait.TotalSeconds:0} s.");
            }

            if (returned.IsSet && error == null && !cancelled && windowRows.Count == 0 && result["notifications"] == null)
            {
                notes.Add("The item returned without opening a window or posting a notification. It may still be working in the background, " +
                    "or it reports nothing; check its effect with the other tools.");
            }

            if (notes.Count > 0)
            {
                result["note"] = string.Join(" ", notes);
            }

            gate.Journal(new[]
            {
                new JObject
                {
                    ["time"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                    ["tool"] = Name,
                    ["call"] = call,
                    // Not a change of its own: the run was counted when it started.
                    ["changes"] = 0,
                    ["outcome"] = new JObject
                    {
                        ["returned"] = returned.IsSet,
                        ["error"] = result["error"],
                        ["windows"] = result["windows"],
                        ["notifications"] = result["notifications"]
                    }
                }
            });

            return result;
        }

        /// <summary>
        /// Looks at Playnite's windows and notifications on the UI thread. A modal dialog's message loop still runs this,
        /// so it works while an item waits for an answer. False when the UI thread did not answer in time.
        /// </summary>
        private bool Poll(Dispatcher dispatcher, Run run, ManualResetEventSlim returned, Dictionary<object, JObject> seen, HashSet<string> seenNotifications,
            JArray notifications, bool leave, out int open, out int working, out bool changed)
        {
            var stillOpen = 0;
            var progressOpen = 0;
            var anyNew = false;
            var operation = dispatcher.BeginInvoke(new Action(() =>
            {
                lock (seen)
                {
                    var current = windows.Open();
                    foreach (var window in current.Where(w => !run.WindowsBefore.Contains(w)))
                    {
                        if (!seen.TryGetValue(window, out var info))
                        {
                            // Read once loaded: bound texts are empty before that. Counted as open meanwhile.
                            if (!windows.IsReady(window))
                            {
                                stillOpen++;
                                anyNew = true;
                                continue;
                            }

                            info = SafeDescribe(window);
                            if (windows.IsProgress(window))
                            {
                                info["progress"] = true;
                            }
                            else if (returned.IsSet && run.LastOwnActivity.HasValue && DateTime.UtcNow - run.LastOwnActivity.Value > OwnWindowGrace)
                            {
                                // Opened well after the item finished: perhaps someone at the PC, so it is not closed.
                                info["not_closed"] = "opened after the item had finished";
                            }

                            seen[window] = info;
                            anyNew = true;
                        }

                        // Progress windows close themselves when the work ends; closing one early leaves the work running.
                        if (!leave && (bool?)info["closed"] != true && info["progress"] == null && info["not_closed"] == null && info["close_error"] == null)
                        {
                            try
                            {
                                windows.Close(window);
                                if (windows.Open().Contains(window))
                                {
                                    // Its Closing handler refused (unsaved changes, a question of its own).
                                    info["close_error"] = "the window did not close";
                                }
                                else
                                {
                                    info["closed"] = true;
                                }
                            }
                            catch (Exception e)
                            {
                                info["close_error"] = e.Message;
                            }
                        }
                    }

                    var openNow = new HashSet<object>(windows.Open());
                    foreach (var pair in seen)
                    {
                        if (!openNow.Contains(pair.Key) && (bool?)pair.Value["closed"] != true && pair.Value["gone"] == null && pair.Value["finished"] == null)
                        {
                            pair.Value[pair.Value["progress"] != null ? "finished" : "gone"] = true;
                            if (pair.Value["progress"] != null)
                            {
                                run.LastOwnActivity = DateTime.UtcNow;
                            }

                            anyNew = true;
                        }
                    }

                    progressOpen = seen.Count(p => p.Value["progress"] != null && openNow.Contains(p.Key));
                    stillOpen += seen.Count(p => p.Value["progress"] == null && p.Value["not_closed"] == null && openNow.Contains(p.Key));
                    foreach (var message in Notifications())
                    {
                        if (seenNotifications.Add(Key(message)))
                        {
                            if (notifications.Count < MaxNotifications)
                            {
                                notifications.Add(NotificationFormat.ToJson(message));
                            }
                            else
                            {
                                run.MoreNotifications++;
                            }

                            anyNew = true;
                        }
                    }
                }
            }));

            var answered = operation.Wait(TimeSpan.FromSeconds(2)) == DispatcherOperationStatus.Completed;
            // An aborted poll never ran; one that already started is short, so wait for it rather than share the lists.
            if (!answered && !operation.Abort())
            {
                answered = operation.Wait(TimeSpan.FromSeconds(10)) == DispatcherOperationStatus.Completed;
            }

            open = stillOpen;
            working = progressOpen;
            changed = anyNew;
            return answered;
        }

        private JObject SafeDescribe(object window)
        {
            try
            {
                return windows.Describe(window) ?? new JObject();
            }
            catch (Exception e)
            {
                return new JObject { ["describe_error"] = e.Message };
            }
        }

        private List<NotificationMessage> Notifications()
        {
            try
            {
                return api.Notifications?.Messages?.Where(m => m != null).ToList() ?? new List<NotificationMessage>();
            }
            catch (Exception e)
            {
                logger.Warn(e, "MCP could not read Playnite's notifications.");
                return new List<NotificationMessage>();
            }
        }

        private static string Key(NotificationMessage message) => message.Id + "\n" + message.Text;
    }
}
