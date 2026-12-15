using System;
using System.Net;
using System.Text.RegularExpressions;

namespace PlayniteMcp.Tools
{
    /// <summary>Converts Playnite's HTML descriptions to compact plain text.</summary>
    public static class HtmlText
    {
        // Descriptions come from store metadata; the timeout bounds the cost of pathological input.
        private static readonly TimeSpan timeout = TimeSpan.FromSeconds(1);
        private const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.Compiled;

        // Markers for line breaks from tags, resolved before entities are decoded (so "&#1;" cannot fake one):
        // block elements, where adjacent ones (</p><p>) give one line break, and <br>, where each one counts.
        private const char blockBreak = '\u0001';
        private const char lineBreak = '\u0002';

        // One pass over all tags. Like a browser, only "<" followed by a letter (or "/" and a letter, "!" or "?")
        // starts a tag, so "1 < 2" stays text. The pattern stops at the next '<', so stray '<' keep it linear.
        private static readonly Regex tags = new Regex(@"<(?:(/)?\s*([a-z][a-z0-9]*)\b|[!?])[^<>]*>", options, timeout);

        private static readonly System.Collections.Generic.HashSet<string> blockElements = new System.Collections.Generic.HashSet<string>(
            new[] { "p", "div", "h1", "h2", "h3", "h4", "h5", "h6", "li", "tr", "td", "th", "ul", "ol", "dl", "dt", "dd", "table",
                "blockquote", "hr", "section", "article", "header", "footer", "pre" },
            StringComparer.OrdinalIgnoreCase);

        private static string ReplaceTag(Match tag)
        {
            var name = tag.Groups[2].Value;
            if (name.Equals("br", StringComparison.OrdinalIgnoreCase))
            {
                return lineBreak.ToString();
            }

            if (name.Equals("li", StringComparison.OrdinalIgnoreCase) && !tag.Groups[1].Success)
            {
                return blockBreak + "- ";
            }

            return blockElements.Contains(name) ? blockBreak.ToString() : "";
        }
        private static readonly Regex spaces = new Regex(@"[ \t\f\v]+", options, timeout);
        // Each newline is matched explicitly, so the pattern has no ambiguous (slow) backtracking.
        private static readonly Regex blankLines = new Regex(@"[ \t\f\v]*\n(?:[ \t\f\v]*\n)+[ \t\f\v]*", options, timeout);

        public static string ToPlainText(string html)
        {
            if (string.IsNullOrWhiteSpace(html))
            {
                return null;
            }

            try
            {
                var text = html.Replace(blockBreak.ToString(), "").Replace(lineBreak.ToString(), "");
                text = DropElement(DropElement(text, "script"), "style");
                text = tags.Replace(text, ReplaceTag);

                text = CollapseBreaks(text.Replace("\r", ""));
                text = WebUtility.HtmlDecode(text).Replace(blockBreak.ToString(), "").Replace(lineBreak.ToString(), "").Replace('\u00A0', ' ');
                text = spaces.Replace(text, " ");
                text = blankLines.Replace(text, "\n\n");
                return text.Trim();
            }
            catch (RegexMatchTimeoutException)
            {
                return "(The description could not be converted to plain text.)";
            }
        }
        /// <summary>
        /// Removes &lt;name ...&gt;...&lt;/name&gt; elements in one pass. An element that is never closed runs to the end of the
        /// text, as it does in a browser.
        /// </summary>
        private static string DropElement(string text, string name)
        {
            var result = new System.Text.StringBuilder(text.Length);
            var position = 0;
            while (position < text.Length)
            {
                var start = IndexOfTag(text, "<" + name, position);
                if (start < 0)
                {
                    result.Append(text, position, text.Length - position);
                    break;
                }

                result.Append(text, position, start - position);
                var close = IndexOfTag(text, "</" + name, start + 1);
                if (close < 0)
                {
                    break;
                }

                var end = text.IndexOf('>', close);
                position = end < 0 ? text.Length : end + 1;
            }

            return result.ToString();
        }

        /// <summary>Finds a tag name followed by '>', '/' or whitespace, so "&lt;scripts" is not "&lt;script".</summary>
        private static int IndexOfTag(string text, string tag, int from)
        {
            while (true)
            {
                var index = text.IndexOf(tag, from, StringComparison.OrdinalIgnoreCase);
                if (index < 0)
                {
                    return -1;
                }

                var next = index + tag.Length;
                if (next >= text.Length || text[next] == '>' || text[next] == '/' || char.IsWhiteSpace(text[next]))
                {
                    return index;
                }

                from = next;
            }
        }

        /// <summary>
        /// Resolves the break markers in one linear pass. A run of whitespace and markers becomes: with a block break,
        /// one line break, or a blank line if it also holds a &lt;br&gt;; with only &lt;br&gt;s, one line break per &lt;br&gt;.
        /// Whitespace around markers is dropped; runs without markers are kept as they are.
        /// </summary>
        private static string CollapseBreaks(string text)
        {
            var result = new System.Text.StringBuilder(text.Length);
            var i = 0;
            while (i < text.Length)
            {
                var c = text[i];
                if (!char.IsWhiteSpace(c) && c != blockBreak && c != lineBreak)
                {
                    result.Append(c);
                    i++;
                    continue;
                }

                var start = i;
                var blocks = 0;
                var brs = 0;
                while (i < text.Length && (char.IsWhiteSpace(text[i]) || text[i] == blockBreak || text[i] == lineBreak))
                {
                    blocks += text[i] == blockBreak ? 1 : 0;
                    brs += text[i] == lineBreak ? 1 : 0;
                    i++;
                }

                if (blocks > 0)
                {
                    result.Append(brs > 0 ? "\n\n" : "\n");
                }
                else if (brs > 0)
                {
                    result.Append('\n', brs);
                }
                else
                {
                    result.Append(text, start, i - start);
                }
            }

            return result.ToString();
        }
        public static string Truncate(string text, int maxChars)
        {
            if (text == null || text.Length <= maxChars)
            {
                return text;
            }

            // Don't cut between the two halves of a character outside the BMP (emoji, rare CJK).
            var cut = char.IsHighSurrogate(text[maxChars - 1]) ? maxChars - 1 : maxChars;
            return text.Substring(0, cut).TrimEnd() + "…";
        }
    }
}
