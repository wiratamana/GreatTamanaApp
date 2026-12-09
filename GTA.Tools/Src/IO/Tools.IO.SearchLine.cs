using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace GTA.Tools
{
    internal static partial class ToolsIO
    {
        [ToolTag("essential")]
        [ToolInfo(
            name: "search_line",
            description: "Search for text in ONE file and return every matching line with its 0-based index. " +
                         "Similar to the VS Code search function. " +
                         "Returns all matches or 'No matches found' when nothing is found. " +
                         "Line numbers are 0-based (the first line of the file is index 0). " +
                         "The search is forgiving: grep-style parameter names ('pattern', 'query', 'regex', ...) are accepted " +
                         "instead of 'content'; if the literal text finds nothing but it looks like a regex (e.g. 'a|b|foo.*bar') " +
                         "it is retried as a regex; if a case-sensitive search finds nothing it is retried case-insensitive; " +
                         "if 'path' is a directory the search is passed on to search_in_dir. Every such automatic step is " +
                         "reported in a NOTE at the top of the result. Use 'context_lines' to also see the lines around each match.")]
        [Parameter(index: 0, name: "path",
            type: "string",
            description: "Full absolute Windows path of the file to search.",
            required: true)]
        [Parameter(index: 1, name: "content",
            type: "string",
            description: "The text or pattern to search for. Matching is done line by line, so it cannot contain a line break.",
            required: true)]
        [Parameter(index: 2, name: "match_case",
            type: "boolean",
            description: "If true, matching is case-sensitive. Defaults to false (case-insensitive).",
            required: false)]
        [Parameter(index: 3, name: "match_whole_word",
            type: "boolean",
            description: "If true, only match the whole word (surrounded by word boundaries). Defaults to false.",
            required: false)]
        [Parameter(index: 4, name: "use_regex",
            type: "boolean",
            description: "If true, 'content' is treated as a regular expression pattern (escape ( ) [ ] . * + ? | with a backslash " +
                         "to match them literally). Defaults to false = literal text, '|' does NOT mean 'or'. " +
                         "When use_regex is not set and the literal text finds nothing, but the text looks like a regex, " +
                         "it is retried as a regex automatically. " +
                         "A regex with unbalanced brackets is repaired automatically and the result starts with a NOTE.",
            required: false)]
        [Parameter(index: 5, name: "context_lines",
            type: "integer",
            description: "Number of lines to show before and after each match (0-10). Defaults to 0. With context, a match is shown as " +
                         "'[012]: text', a context line as '[011]- text', and separate blocks are divided by '--'.",
            required: false)]
        [Parameter(index: 6, name: "max_matches",
            type: "integer",
            description: "Maximum number of matching lines to show. Extra matches are only counted. Defaults to 200.",
            required: false)]
        [Parameter(index: 7, name: "max_line_length",
            type: "integer",
            description: "Lines longer than this are cut with '…' (useful for minified files). Defaults to 1000 characters.",
            required: false)]
        public static object SearchLine(JsonObject input)
        {
            // The model sometimes uses grep-style parameter names ('pattern', 'query', ...). Accept them instead of failing.
            input = NormalizeSearchAliases(input, out bool patternAliasUsed);

            // 'path' is a directory: the caller wants a search over many files — hand over to search_in_dir.
            string? rawPath = IsStringNode(input["path"]) ? input["path"]!.GetValue<string>() : null;
            if (!string.IsNullOrWhiteSpace(rawPath) && Directory.Exists(ToolsIOHelpers.CleanPath(rawPath)))
            {
                object dirResult = SearchInDir(input);
                return "NOTE: 'path' is a directory, so search_in_dir was used. search_line searches only ONE file.\n" + dirResult;
            }

            string? err = ToolsIOHelpers.ResolvePath(input, out string path);
            if (err != null) return err;

            string? query = IsStringNode(input["content"]) ? input["content"]!.GetValue<string>() : null;
            if (string.IsNullOrEmpty(query))
                return "Error: 'content' parameter is missing or empty. Pass the text to search for in 'content' " +
                       "(aliases such as 'pattern' or 'query' are accepted too).";

            bool matchCase      = ToolsIOHelpers.GetOptionalBool(input, "match_case", false);
            bool matchWholeWord = ToolsIOHelpers.GetOptionalBool(input, "match_whole_word", false);
            bool useRegex       = ToolsIOHelpers.GetOptionalBool(input, "use_regex", false);
            bool regexWasSet    = input["use_regex"] != null;

            int context = ToolsIOHelpers.TryGetInt(input["context_lines"], out int cl) ? cl : 0;
            context = Math.Clamp(context, 0, 10);

            int maxMatches = ToolsIOHelpers.TryGetInt(input["max_matches"], out int mm) && mm > 0 ? mm : 200;
            int maxLineLen = ToolsIOHelpers.TryGetInt(input["max_line_length"], out int mll) && mll > 0 ? mll : 1000;

            err = ToolsIOHelpers.ReadLines(path, out List<string> lines, out _);
            if (err != null) return err;

            // One search run. A broken regex (e.g. an unescaped '(') is repaired or searched as plain text — see SearchPattern.
            List<int> Run(bool rx, bool mc, out string? runNote, out int runTimeoutLine)
            {
                Regex regex = SearchPattern.Build(query!, rx, mc, matchWholeWord, out runNote);
                var found = new List<int>();
                runTimeoutLine = -1;
                for (int i = 0; i < lines.Count; i++)
                {
                    try
                    {
                        if (regex.IsMatch(lines[i])) found.Add(i);
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        runTimeoutLine = i;
                        return found;
                    }
                }
                return found;
            }

            var notes = new List<string>();
            if (patternAliasUsed)
                notes.Add("NOTE: the parameter for the search text is called 'content' (you used an alias). Use 'content' next time.");

            List<int> matches = Run(useRegex, matchCase, out string? patternNote, out int timeoutLine);

            // 1. Literal text with no hit, but it looks like a regex (e.g. "a|b|foo.*bar"): retry once as a regex.
            //    Only when the caller did not set use_regex at all — a literal search for such text is almost never intended.
            if (matches.Count == 0 && timeoutLine < 0 && !regexWasSet && !useRegex && LooksLikeRegex(query, patternAliasUsed))
            {
                List<int> second = Run(true, matchCase, out string? secondNote, out int secondTimeout);
                if (second.Count > 0 && secondTimeout < 0)
                {
                    matches = second;
                    useRegex = true;
                    patternNote = secondNote;
                    notes.Add("NOTE: 'use_regex' was not set and the literal text had no match, so it was searched as a regular " +
                              "expression (use_regex=true). Set use_regex=true yourself next time.");
                }
            }

            // 2. Case-sensitive search with no hit: retry case-insensitive.
            if (matches.Count == 0 && timeoutLine < 0 && matchCase)
            {
                List<int> second = Run(useRegex, false, out string? secondNote, out int secondTimeout);
                if (second.Count > 0 && secondTimeout < 0)
                {
                    matches = second;
                    patternNote = secondNote;
                    notes.Add("NOTE: match_case=true found nothing, so the search was repeated case-INSENSITIVE. " +
                              "The lines below differ in upper/lower case from your text.");
                }
            }

            if (patternNote != null) notes.Add(patternNote);
            string noteLine = notes.Count == 0 ? string.Empty : string.Join("\n", notes) + "\n";

            if (timeoutLine >= 0)
                return noteLine + $"Error: Regex match timed out on line {timeoutLine}. " +
                       "The pattern may be too complex for this file.";

            if (matches.Count == 0)
            {
                var hints = new List<string>();
                string? hint = SearchPattern.NoMatchHint(query, useRegex);
                if (hint != null) hints.Add(hint);
                if (query.Contains('\n') || query.Contains('\r'))
                    hints.Add("HINT: 'content' contains a line break. search_line works line by line, so text over several lines " +
                              "never matches. Search for ONE line of it, or use read_file / read_line.");
                if (query != query.Trim() && !useRegex)
                    hints.Add("HINT: 'content' starts or ends with a space/tab. Try without it.");
                if (lines.Count == 0)
                    hints.Add("HINT: the file is empty.");

                return noteLine + $"No matches found for \"{query}\" in {lines.Count} line(s)." +
                       (hints.Count > 0 ? "\n" + string.Join("\n", hints) : string.Empty);
            }

            int idxPad = Math.Max(lines.Count >= 1000 ? 4 : 3, (lines.Count - 1).ToString().Length);

            string Cut(string s) => s.Length > maxLineLen ? s.Substring(0, maxLineLen) + "…" : s;

            var sb = new StringBuilder();
            sb.Append(noteLine);

            int shown = Math.Min(matches.Count, maxMatches);
            sb.AppendLine(shown < matches.Count
                ? $"Found {matches.Count} match(es) for \"{query}\" — showing the first {shown}:"
                : $"Found {matches.Count} match(es) for \"{query}\":");

            if (context == 0)
            {
                for (int m = 0; m < shown; m++)
                {
                    int idx = matches[m];
                    sb.Append("  [").Append(idx.ToString().PadLeft(idxPad, '0')).Append("] ").AppendLine(Cut(lines[idx]));
                }
            }
            else
            {
                var isMatch = new HashSet<int>();
                for (int m = 0; m < shown; m++) isMatch.Add(matches[m]);

                int lastPrinted = -1;
                for (int m = 0; m < shown; m++)
                {
                    int from = Math.Max(0, matches[m] - context);
                    int to   = Math.Min(lines.Count - 1, matches[m] + context);
                    if (from <= lastPrinted) from = lastPrinted + 1;   // overlapping blocks are merged
                    else if (lastPrinted >= 0) sb.AppendLine("  --");
                    if (from > to) continue;

                    for (int i = from; i <= to; i++)
                    {
                        sb.Append("  [").Append(i.ToString().PadLeft(idxPad, '0')).Append(']')
                          .Append(isMatch.Contains(i) ? ": " : "- ").AppendLine(Cut(lines[i]));
                    }
                    lastPrinted = to;
                }
            }

            if (shown < matches.Count)
                sb.AppendLine($"  ... {matches.Count - shown} more match(es) not shown (raise max_matches or make the search more specific).");

            return sb.ToString();
        }
    }
}
