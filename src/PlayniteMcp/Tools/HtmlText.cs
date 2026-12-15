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

        // Marks a line break that came from a block element, so adjacent ones (</p><p>) give one line break.
        private const char blockBreak = '\u0001';

        private static readonly Regex lineBreaks = new Regex(@"<\s*br\s*/?>", options, timeout);
        private static readonly Regex blockTags = new Regex(@"<\s*/?\s*(p|div|h[1-6]|li|tr|ul|ol|table|blockquote)\b[^>]*>", options, timeout);
        private static readonly Regex listItems = new Regex(@"<\s*li\b[^>]*>", options, timeout);
        private static readonly Regex tags = new Regex(@"<[^>]+>", options, timeout);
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
                var text = html.Replace(blockBreak.ToString(), "");
                text = DropElement(DropElement(text, "script"), "style");
                text = lineBreaks.Replace(text, "\n");
                text = listItems.Replace(text, blockBreak + "- ");
                text = blockTags.Replace(text, blockBreak.ToString());
                text = tags.Replace(text, "");
                text = WebUtility.HtmlDecode(text).Replace("\r", "").Replace(' ', ' ');
                text = spaces.Replace(text, " ");
                text = CollapseBlockBreaks(text);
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
        /// Replaces each run of whitespace that contains a block break with a single line break, in one linear pass.
        /// Runs without a block break are kept as they are.
        /// </summary>
        private static string CollapseBlockBreaks(string text)
        {
            var result = new System.Text.StringBuilder(text.Length);
            var i = 0;
            while (i < text.Length)
            {
                if (!char.IsWhiteSpace(text[i]) && text[i] != blockBreak)
                {
                    result.Append(text[i++]);
                    continue;
                }

                var start = i;
                var hasBreak = false;
                while (i < text.Length && (char.IsWhiteSpace(text[i]) || text[i] == blockBreak))
                {
                    hasBreak |= text[i] == blockBreak;
                    i++;
                }

                if (hasBreak)
                {
                    result.Append('\n');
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
