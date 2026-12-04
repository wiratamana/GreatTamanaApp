using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace GTA.Tools
{
    /// <summary>
    /// Builds the regex of the READ-ONLY search tools (search_in_dir, search_line). AI agents often write a regex that is
    /// almost right — typically code like "void Style(TextBox|void StyleButton" with an unescaped '(' — and before, the whole
    /// search failed with "Not enough )'s". Now such a pattern is repaired (or, as a last resort, searched as plain text) and
    /// the result starts with a NOTE that says what was done, so the agent learns and the search still gives an answer.
    ///
    /// NOT used by replace_in_file: a guessed pattern must never rewrite a file.
    /// </summary>
    internal static class SearchPattern
    {
        /// <summary>
        /// Compile the search pattern. <paramref name="note"/> is null when the pattern was fine, otherwise one NOTE line
        /// (to put at the top of the tool result). Never throws, never fails: the worst case is a plain-text search.
        /// </summary>
        public static Regex Build(string query, bool useRegex, bool matchCase, bool wholeWord, out string? note)
        {
            note = null;
            RegexOptions options = matchCase ? RegexOptions.None : RegexOptions.IgnoreCase;
            TimeSpan     timeout = TimeSpan.FromSeconds(5);

            string Wrap(string p) => wholeWord ? $@"\b(?:{p})\b" : p;

            if (!useRegex)
                return new Regex(Wrap(Regex.Escape(query)), options, timeout);

            // 1. As written.
            string firstError;
            try { return new Regex(Wrap(query), options, timeout); }
            catch (ArgumentException ex) { firstError = ex.Message; }

            // 2. Repaired: unbalanced ( ) [ and quantifiers with nothing before them become literal characters.
            string repaired = Repair(query);
            if (!string.Equals(repaired, query, StringComparison.Ordinal))
            {
                try
                {
                    var rx = new Regex(Wrap(repaired), options, timeout);
                    note = $"NOTE: use_regex pattern '{query}' is not a valid regex ({ShortError(firstError)}). " +
                           $"It was repaired to '{repaired}' (unbalanced ( ) [ were taken as literal characters) and the search ran with that. " +
                           "Next time escape special characters yourself, e.g. \\( \\) \\[ .";
                    return rx;
                }
                catch (ArgumentException) { /* fall through to plain text */ }
            }

            // 3. Plain text.
            note = $"NOTE: use_regex pattern '{query}' is not a valid regex ({ShortError(firstError)}) and could not be repaired, " +
                   "so it was searched as PLAIN TEXT (alternatives with '|' are NOT split). Escape special characters with a backslash, e.g. \\( \\) \\[ .";
            return new Regex(Wrap(Regex.Escape(query)), options, timeout);
        }

        /// <summary>
        /// Text to add to a "no matches" answer when use_regex was off but the query looks like a regex: the most common
        /// reason for an empty result. null when there is nothing to say.
        /// </summary>
        public static string? NoMatchHint(string query, bool useRegex)
        {
            if (useRegex) return null;

            bool looksRegex =
                query.Contains('|') ||
                Regex.IsMatch(query, @"\\[wdsbWDSB]|\.\*|\.\+|\[[^\]]+\]|\^|\$$");
            if (!looksRegex) return null;

            return "HINT: use_regex is false, so the query was searched as LITERAL text (including characters like | \\ [ ] * . ^ $). " +
                   "To use alternatives or a pattern, set use_regex=true.";
        }

        // ── Repair ──────────────────────────────────────────────────────────────

        private static string Repair(string p)
        {
            var sb        = new StringBuilder();
            var openStack = new List<int>();   // positions in sb of '(' that are still open

            for (int i = 0; i < p.Length; i++)
            {
                char c = p[i];

                // Escaped character: copy both.
                if (c == '\\')
                {
                    sb.Append(c);
                    if (i + 1 < p.Length) sb.Append(p[++i]);
                    continue;
                }

                // Character class: copy as it is when it has a closing ']', else the '[' is a literal.
                if (c == '[')
                {
                    int from = i + 1;
                    if (from < p.Length && p[from] == '^') from++;
                    if (from < p.Length && p[from] == ']') from++;

                    int close = -1;
                    for (int k = from; k < p.Length; k++)
                    {
                        if (p[k] == '\\') { k++; continue; }
                        if (p[k] == ']')  { close = k; break; }
                    }

                    if (close < 0) { sb.Append("\\["); continue; }

                    sb.Append(p, i, close - i + 1);
                    i = close;
                    continue;
                }

                if (c == '(')
                {
                    openStack.Add(sb.Length);
                    sb.Append(c);
                    continue;
                }

                if (c == ')')
                {
                    if (openStack.Count == 0) sb.Append("\\)");
                    else { openStack.RemoveAt(openStack.Count - 1); sb.Append(c); }
                    continue;
                }

                // A quantifier with nothing to repeat ('*foo', 'a|*b', '(+x)') is a literal.
                if (c == '*' || c == '+' || c == '?')
                {
                    char prev = sb.Length > 0 ? sb[^1] : '\0';
                    bool nothingBefore = sb.Length == 0 || prev == '|' || (prev == '(' && c != '?');
                    if (nothingBefore) { sb.Append('\\').Append(c); continue; }
                }

                sb.Append(c);
            }

            // '(' that never closed: make them literal (insert from the back so earlier positions stay valid).
            for (int k = openStack.Count - 1; k >= 0; k--)
                sb.Insert(openStack[k], '\\');

            return sb.ToString();
        }

        private static string ShortError(string message)
        {
            // .NET: "Invalid pattern 'xxx' at offset 63. Not enough )'s."  → keep only the reason.
            Match om = Regex.Match(message, @"at offset \d+\.\s*(.+)$", RegexOptions.Singleline);
            string m = om.Success ? om.Groups[1].Value.Trim() : message.Trim();
            return m.Length > 120 ? m.Substring(0, 120) + "…" : m;
        }
    }
}
