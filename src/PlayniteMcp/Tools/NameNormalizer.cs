using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace PlayniteMcp.Tools
{
    /// <summary>How far find_duplicates goes in treating two names as the same game.</summary>
    public enum NameMatch
    {
        /// <summary>Same name apart from case, accents, ™/®/© symbols, punctuation and spacing.</summary>
        ExactName,

        /// <summary>
        /// Also ignores platform tags ("(PC)", "for Windows 10"), edition suffixes ("Definitive Edition", "GOTY",
        /// "Director's Cut"), a year in brackets ("(2016)"), a leading "The", "&amp;" for "and", and Roman numerals II-XX
        /// (except X, as "Mega Man X" is not "Mega Man 10").
        /// </summary>
        Normalized,

        /// <summary>Also ignores remaster and remake words ("Remastered", "Remake", "HD", "Redux", "Anniversary").</summary>
        Loose
    }

    /// <summary>A name reduced to a key for grouping, with what was removed on the way.</summary>
    public class NormalizedName
    {
        /// <summary>The grouping key: lower case letters and digits separated by single spaces.</summary>
        public string Key;

        /// <summary>The lower-cased name after the rules, before accents and punctuation are folded.</summary>
        public string Reduced;

        /// <summary>Per rule that changed the name (platform, edition, ...), the text it removed or replaced.</summary>
        public readonly Dictionary<string, string> Removed = new Dictionary<string, string>();

        /// <summary>A year removed from brackets ("Prey (2017)"): stores add it to tell reboots apart.</summary>
        public int? Year;
    }

    /// <summary>
    /// Reduces game names to keys so copies of one game from different stores group together. Deliberately
    /// conservative: only text at the end of a name is removed, edition words count only with "Edition"
    /// ("Pokémon Gold" stays apart from "Pokémon Platinum"), and bare trailing years stay ("Madden NFL 2005").
    /// </summary>
    public static class NameNormalizer
    {
        /// <summary>Rules in the order find_duplicates reports them.</summary>
        public static readonly string[] Rules = { "the", "and", "numeral", "platform", "platform_name", "edition", "year_in_name", "remaster" };

        private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.Compiled;
        private const string Separators = @"[\s:\-–—,|/~]";
        private const string Apostrophe = "['’]?";

        private static readonly string edition =
            $@"(?:the )?(?:(?:digital |super )?(?:definitive|complete|ultimate|deluxe|gold|premium|standard|enhanced|special|extended|legendary|" +
            $@"collector{Apostrophe}s|limited|day one|launch|royal|platinum|game of the year|goty|director{Apostrophe}s|expanded) edition|" +
            $@"goty|game of the year|director{Apostrophe}s cut)";

        private static readonly string platformTag =
            @"(?:pc|windows(?: ?(?:7|10|11))?|win ?10|steam|epic(?: games(?: store)?)?|gog(?:\.com)?|" +
            @"xbox(?: one| series x\|s| series x| series)?|microsoft store|ms store|uwp|game preview|mac(?:os)?|linux)";

        private static readonly string platformPhrase =
            @"(?:for windows(?: ?(?:10|11))?|(?:windows(?: ?(?:10|11))?|pc|win ?10) edition|windows ?(?:10|11)|game preview)";

        private static readonly string remaster =
            @"(?:(?:hd |definitive )?remaster(?:ed)?(?: edition)?|remake|redux|reforged|anniversary(?: edition)?|hd(?: edition)?)";

        private static readonly Regex bracket = new Regex(@"^(?<base>.*?\S)\s*(?:\((?<inner>[^()]*)\)|\[(?<inner>[^\[\]]*)\])\s*$", Options);
        private static readonly Regex year = new Regex(@"^(?:19|20)\d\d$", Options);
        private static readonly Regex editionOnly = Whole(edition);
        private static readonly Regex platformOnly = Whole(platformTag);
        private static readonly Regex platformPhraseOnly = Whole(platformPhrase);
        private static readonly Regex remasterOnly = Whole(remaster);
        private static readonly Regex editionTail = Tail(edition);
        private static readonly Regex platformTail = Tail(platformPhrase);
        private static readonly Regex remasterTail = Tail(remaster);
        private static readonly Regex leadingThe = new Regex(@"^the\s+", Options);
        private static readonly Regex numeral = new Regex(
            @"(?<![\p{L}\p{N}'’\-])(xviii|xvii|xiii|viii|xvi|xiv|xix|xii|vii|iii|xv|xi|xx|ix|iv|vi|ii|v)(?![\p{L}\p{N}'’\-])", Options);
        private static readonly Regex spaces = new Regex(@"\s+", Options);

        private static readonly Dictionary<string, string> numerals = new Dictionary<string, string>
        {
            ["ii"] = "2", ["iii"] = "3", ["iv"] = "4", ["v"] = "5", ["vi"] = "6", ["vii"] = "7", ["viii"] = "8", ["ix"] = "9",
            ["xi"] = "11", ["xii"] = "12", ["xiii"] = "13", ["xiv"] = "14", ["xv"] = "15", ["xvi"] = "16", ["xvii"] = "17",
            ["xviii"] = "18", ["xix"] = "19", ["xx"] = "20"
        };

        private static Regex Whole(string pattern) => new Regex($"^(?:{pattern})$", Options);

        private static Regex Tail(string pattern) => new Regex($@"^(?<base>.*?\S){Separators}+(?<tail>{pattern})$", Options);

        public static NormalizedName Normalize(string name, NameMatch match)
        {
            var result = new NormalizedName();
            var text = spaces.Replace((name ?? "").Replace("™", "").Replace("®", "").Replace("©", "").ToLowerInvariant(), " ").Trim();

            if (match != NameMatch.ExactName)
            {
                var loose = match == NameMatch.Loose;
                bool changed;
                do
                {
                    changed = false;
                    var m = bracket.Match(text);
                    if (m.Success)
                    {
                        var inner = m.Groups["inner"].Value.Trim();
                        var rule = year.IsMatch(inner) ? "year_in_name"
                            : platformOnly.IsMatch(inner) ? "platform"
                            : platformPhraseOnly.IsMatch(inner) ? "platform_name"
                            : editionOnly.IsMatch(inner) ? "edition"
                            : loose && remasterOnly.IsMatch(inner) ? "remaster"
                            : null;
                        if (rule != null && TryRemove(result, rule, inner, m.Groups["base"].Value, ref text))
                        {
                            if (rule == "year_in_name")
                            {
                                result.Year = int.Parse(inner, CultureInfo.InvariantCulture);
                            }

                            changed = true;
                            continue;
                        }
                    }

                    changed = TryTail(result, "edition", editionTail, ref text) ||
                        TryTail(result, "platform_name", platformTail, ref text) ||
                        (loose && TryTail(result, "remaster", remasterTail, ref text));
                }
                while (changed);

                if (text.Contains("&"))
                {
                    Add(result, "and", "&");
                    text = spaces.Replace(text.Replace("&", " and "), " ").Trim();
                }

                var the = leadingThe.Match(text);
                if (the.Success && HasWord(text.Substring(the.Length)))
                {
                    Add(result, "the", "the");
                    text = text.Substring(the.Length);
                }

                text = numeral.Replace(text, n =>
                {
                    Add(result, "numeral", n.Value);
                    return numerals[n.Value];
                });
            }

            result.Reduced = text;
            result.Key = Fold(text);
            return result;
        }

        private static bool TryTail(NormalizedName result, string rule, Regex tail, ref string text)
        {
            var m = tail.Match(text);
            return m.Success && TryRemove(result, rule, m.Groups["tail"].Value, m.Groups["base"].Value, ref text);
        }

        /// <summary>Removes a part of the name, unless nothing but punctuation would be left of it.</summary>
        private static bool TryRemove(NormalizedName result, string rule, string removed, string rest, ref string text)
        {
            rest = rest.TrimEnd(' ', ':', '-', '–', '—', ',', '|', '/', '~');
            if (!HasWord(rest))
            {
                return false;
            }

            Add(result, rule, removed);
            text = rest;
            return true;
        }

        private static void Add(NormalizedName result, string rule, string text)
        {
            result.Removed[rule] = result.Removed.TryGetValue(rule, out var earlier) ? text + "|" + earlier : text;
        }

        private static bool HasWord(string text) => text.Any(char.IsLetterOrDigit);

        /// <summary>Drops accents and apostrophes and turns everything else but letters and digits into single spaces.</summary>
        public static string Fold(string text)
        {
            var builder = new StringBuilder(text.Length);
            var space = false;
            foreach (var c in text.Normalize(NormalizationForm.FormKD))
            {
                // Apostrophes join words: "Clancy's" and "Clancys" are one spelling.
                if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark || c == '\'' || c == '’' || c == 'ʼ' || c == '`')
                {
                    continue;
                }

                if (char.IsLetterOrDigit(c))
                {
                    if (space && builder.Length > 0)
                    {
                        builder.Append(' ');
                    }

                    builder.Append(char.ToLowerInvariant(c));
                    space = false;
                }
                else
                {
                    space = true;
                }
            }

            return builder.ToString();
        }
    }
}
