using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NUnit.Framework;
using Playnite.SDK;
using PlayniteMcp.Mcp;
using PlayniteMcp.Tools;

namespace PlayniteMcp.Tests
{
    public class NotificationToolTests
    {
        private FakePlaynite playnite;
        private TempDir dir;
        private WriteGate gate;
        private ListNotificationsTool list;
        private DismissNotificationsTool dismiss;

        [SetUp]
        public void SetUp()
        {
            playnite = new FakePlaynite();
            dir = new TempDir();
            gate = new WriteGate(new ChangeBudget(0), Path.Combine(dir.Path, "changes.jsonl"));
            // Like Playnite: Remove takes the notification with that id off the panel; an unknown id does nothing.
            playnite.Api.Notifications.When(n => n.Remove(Arg.Any<string>())).Do(call =>
            {
                var message = playnite.Messages.FirstOrDefault(m => m.Id == call.Arg<string>());
                if (message != null)
                {
                    playnite.Messages.Remove(message);
                }
            });
            list = new ListNotificationsTool(playnite.Api);
            dismiss = new DismissNotificationsTool(playnite.Api, gate);
        }

        [TearDown]
        public void TearDown()
        {
            playnite.Dispose();
            dir.Dispose();
        }

        private void Add(string id, string text, NotificationType type = NotificationType.Info, Action click = null) =>
            playnite.Messages.Add(click == null ? new NotificationMessage(id, text, type) : new NotificationMessage(id, text, type, click));

        private string[] Ids() => playnite.Messages.Select(m => m.Id).ToArray();

        private JObject[] Journal() =>
            File.Exists(Path.Combine(dir.Path, "changes.jsonl"))
                ? File.ReadAllLines(Path.Combine(dir.Path, "changes.jsonl")).Select(JObject.Parse).ToArray()
                : new JObject[0];

        [Test]
        public void List_ShowsEveryNotification_AndFilters()
        {
            Add("steam", "Steam: failed to import games. Login expired.", NotificationType.Error, () => { });
            Add("sun", "No hosts configured. Add a host in plugin settings.");
            Add("long", new string('x', NotificationFormat.MaxText + 5));

            var all = list.Run();
            Assert.That((int)all["count"], Is.EqualTo(3));
            Assert.That(all["total"], Is.Null);
            Assert.That(all["notifications"][0].Compact(), Is.EqualTo(Json.Parse(
                "{'id':'steam','type':'error','text':'Steam: failed to import games. Login expired.','clickable':true}").Compact()));
            Assert.That(all["notifications"][1]["clickable"], Is.Null);
            Assert.That(((string)all["notifications"][2]["text"]).Length, Is.EqualTo(NotificationFormat.MaxText + 1), "cut, with an ellipsis");

            var errors = list.Run("{'type':'error'}");
            Assert.That(errors["notifications"].Select(n => (string)n["id"]), Is.EqualTo(new[] { "steam" }));
            Assert.That((int)errors["total"], Is.EqualTo(3));
            Assert.That(list.Run("{'text':'HOSTS'}")["notifications"].Select(n => (string)n["id"]), Is.EqualTo(new[] { "sun" }));
            Assert.That(() => list.Run("{'type':'warning'}"), Throws.TypeOf<McpToolException>());
        }

        [Test]
        public void Dismiss_ByIds_RemovesThose_AndJournalsTheirText()
        {
            Add("a", "first");
            Add("b", "second", NotificationType.Error);
            Add("c", "third");

            var result = dismiss.Run("{'ids':['b','gone','a','b']}");
            Assert.That(Ids(), Is.EqualTo(new[] { "c" }));
            Assert.That(result["dismissed"].Select(n => (string)n["id"]), Is.EqualTo(new[] { "b", "a" }));
            Assert.That(result["not_found"].ToObject<string[]>(), Is.EqualTo(new[] { "gone" }));
            Assert.That((int)result["remaining"], Is.EqualTo(1));

            var journal = Journal();
            Assert.That(journal.Select(j => (string)j["text"]), Is.EqualTo(new[] { "second", "first" }));
            Assert.That(journal.Select(j => (string)j["call"]).Distinct().Count(), Is.EqualTo(1));
            Assert.That((string)journal[0]["type"], Is.EqualTo("error"));
            Assert.That((string)journal[0]["tool"], Is.EqualTo("dismiss_notifications"));
        }

        [Test]
        public void Dismiss_All_WithAndWithoutFilters()
        {
            Add("e1", "Import failed", NotificationType.Error);
            Add("i1", "Backed up 3 games");
            Add("i2", "Import finished");

            var result = dismiss.Run("{'all':true,'type':'info','text':'import'}");
            Assert.That(result["dismissed"].Select(n => (string)n["id"]), Is.EqualTo(new[] { "i2" }));
            Assert.That(Ids(), Is.EqualTo(new[] { "e1", "i1" }));

            Assert.That((string)dismiss.Run("{'all':true,'text':'zzz'}")["note"], Is.EqualTo("No notification matches."));
            dismiss.Run("{'all':true}");
            Assert.That(Ids(), Is.Empty);
            Assert.That((string)dismiss.Run("{'all':true}")["note"], Is.EqualTo("There are no notifications."));
        }

        [Test]
        public void Dismiss_RefusesUnclearRequests()
        {
            Add("a", "first");
            Assert.That(() => dismiss.Run("{}"), Throws.TypeOf<McpToolException>().With.Message.StartsWith("Give either 'ids' or all: true."));
            Assert.That(() => dismiss.Run("{'all':true,'ids':['a']}"), Throws.TypeOf<McpToolException>().With.Message.StartsWith("Give either"));
            Assert.That(() => dismiss.Run("{'ids':['a'],'type':'info'}"), Throws.TypeOf<McpToolException>().With.Message.Contains("only apply with all: true"));
            Assert.That(Ids(), Is.EqualTo(new[] { "a" }));
        }

        [Test]
        public void Dismiss_KeepsToTheChangeLimit_AndAClosedGate()
        {
            Add("a", "first");
            Add("b", "second");
            var budget = new ChangeBudget(1);
            var limited = new DismissNotificationsTool(playnite.Api, new WriteGate(budget, null));
            Assert.That(() => limited.Run("{'all':true}"), Throws.TypeOf<McpToolException>().With.Message.Contains("would dismiss 2 notifications, but only 1 more"));
            Assert.That(Ids(), Is.EqualTo(new[] { "a", "b" }));
            limited.Run("{'ids':['a']}");
            Assert.That(budget.Remaining, Is.EqualTo(0));

            gate.Close();
            Assert.That(() => dismiss.Run("{'ids':['b']}"), Throws.TypeOf<McpToolException>());
            Assert.That(Ids(), Is.EqualTo(new[] { "b" }));
        }
    }
}
