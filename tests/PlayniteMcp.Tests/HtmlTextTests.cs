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
        [KnownBug("HtmlText.cs:10 breaks lines only at closing tags, so text before an opening block tag runs into it")]
        public void ToPlainText_OpeningParagraphStartsANewLine() =>
            Assert.That(HtmlText.ToPlainText("Intro<p>Details</p>"), Is.EqualTo("Intro\nDetails"));

        [TestCase(null, 5, null)]
        [TestCase("12345", 5, "12345")]
        [TestCase("123456", 5, "12345…")]
        [TestCase("1234 678", 5, "1234…")]
        public void Truncate(string text, int max, string expected) =>
            Assert.That(HtmlText.Truncate(text, max), Is.EqualTo(expected));

        [Test]
        [KnownBug("HtmlText.cs:40 can cut a surrogate pair in half, which is sent as U+FFFD")]
        public void Truncate_DoesNotSplitASurrogatePair() =>
            Assert.That(char.IsHighSurrogate(HtmlText.Truncate("ab🎮cd", 3)[2]), Is.False);
    }
}
