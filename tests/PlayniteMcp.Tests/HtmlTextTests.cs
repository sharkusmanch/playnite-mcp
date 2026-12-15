using NUnit.Framework;
using PlayniteMcp.Tools;

namespace PlayniteMcp.Tests
{
    public class HtmlTextTests
    {
        [TestCase(null, null)]
        [TestCase("  \n ", null)]
        [TestCase("Plain", "Plain")]
        [TestCase("a<br>b<BR/>c<br />d", "a\nb\nc\nd")]
        [TestCase("<p>One</p><p>Two</p>", "One\nTwo")]
        [TestCase("<h1>Title</h1>Body", "Title\nBody")]
        [TestCase("<ul><li>A</li><li class=\"x\">B</li></ul>", "- A\n- B")]
        [TestCase("<b>Bold</b> and <a href=\"http://x\">link</a>", "Bold and link")]
        [TestCase("Tom &amp; Jerry &lt;3&nbsp;&eacute;", "Tom & Jerry <3 é")]
        [TestCase("a  \t b", "a b")]
        [TestCase("a\r\n\r\n\r\n \r\nb", "a\n\nb")]
        [TestCase("a<script type='x'>if (1 < 2) {}\n</script>b<STYLE>p{}</STYLE>c", "abc")]
        public void ToPlainText(string html, string expected) =>
            Assert.That(HtmlText.ToPlainText(html), Is.EqualTo(expected));

        [Test]
        public void ToPlainText_OpeningParagraphStartsANewLine() =>
            Assert.That(HtmlText.ToPlainText("Intro<p>Details</p>"), Is.EqualTo("Intro\nDetails"));

        [TestCase("<table><tr><td>a</td><td>b</td></tr></table>", "a\nb")]
        [TestCase("A<hr>B", "A\nB")]
        [TestCase("<p>a</p><br><p>b</p>", "a\n\nb")]
        [TestCase("a<br>\n<br>b", "a\n\nb")]
        [TestCase("a&#1;b&#2;c", "abc")]
        [TestCase("a\u0001b", "ab")]
        [TestCase("<scriptx>a</scriptx>b", "ab")]
        [TestCase("keep<script>dropped", "keep")]
        [TestCase("1 < 2 and 3 > 2", "1 < 2 and 3 > 2")]
        public void ToPlainText_EdgeCases(string html, string expected) =>
            Assert.That(HtmlText.ToPlainText(html), Is.EqualTo(expected));

        [Test]
        public void ToPlainText_StrayAngleBracketsStayFastAndKeepTheText()
        {
            foreach (var unit in new[] { "a < b ", "<", "<p", "<li", "< /", "<\t\t" })
            {
                var input = string.Concat(System.Linq.Enumerable.Repeat(unit, 1000000 / unit.Length));
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var text = HtmlText.ToPlainText(input) ?? "";
                // Linear: about a second per MB at most. The quadratic patterns took minutes.
                Assert.That(watch.Elapsed.TotalSeconds, Is.LessThan(5), unit);
                Assert.That(text, Does.Not.Contain("could not be converted"), unit);
            }
        }

        [Test]
        public void ToPlainText_NestedBlocksGiveOneLineBreak() =>
            Assert.That(HtmlText.ToPlainText("<div><p>One</p></div>\n<div><p>Two</p></div>"), Is.EqualTo("One\nTwo"));

        [Test]
        public void ToPlainText_PathologicalInputFinishesQuickly()
        {
            var inputs = new[]
            {
                string.Concat(System.Linq.Enumerable.Repeat("<script>", 20000)),
                "a\n" + new string(' ', 200000) + "b",
                string.Concat(System.Linq.Enumerable.Repeat("\n \t", 100000))
            };
            foreach (var input in inputs)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                Assert.That(HtmlText.ToPlainText(input) ?? "", Does.Not.Contain("could not be converted"));
                Assert.That(watch.Elapsed.TotalSeconds, Is.LessThan(5));
            }
        }

        [TestCase(null, 5, null)]
        [TestCase("12345", 5, "12345")]
        [TestCase("123456", 5, "12345…")]
        [TestCase("1234 678", 5, "1234…")]
        public void Truncate(string text, int max, string expected) =>
            Assert.That(HtmlText.Truncate(text, max), Is.EqualTo(expected));

        [Test]
        public void Truncate_DoesNotSplitASurrogatePair() =>
            Assert.That(char.IsHighSurrogate(HtmlText.Truncate("ab🎮cd", 3)[2]), Is.False);
    }
}
