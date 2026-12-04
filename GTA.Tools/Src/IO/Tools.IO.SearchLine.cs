using System;
using System.Collections.Generic;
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
            description: "Search for text in a file and return every matching line with its 0-based index. " +
                         "Similar to the VS Code search function. " +
                         "Returns all matches or 'No matches found' when nothing is found. " +
                         "Line numbers are 0-based (the first line of the file is index 0).")]
        [Parameter(index: 0, name: "path",
            type: "string",
            description: "Full absolute Windows path of the file to search.",
            required: true)]
        [Parameter(index: 1, name: "content",
            type: "string",
            description: "The text or pattern to search for.",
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
                         "A regex with unbalanced brackets is repaired automatically and the result starts with a NOTE.",
            required: false)]
        public static object SearchLine(JsonObject input)
        {
            string? err = ToolsIOHelpers.ResolvePath(input, out string path);
            if (err != null) return err;

            string? query = input["content"]?.GetValue<string>();
            if (string.IsNullOrEmpty(query))
                return "Error: 'content' parameter is missing or empty.";

            bool matchCase      = ToolsIOHelpers.GetOptionalBool(input, "match_case", false);
            bool matchWholeWord = ToolsIOHelpers.GetOptionalBool(input, "match_whole_word", false);
            bool useRegex       = ToolsIOHelpers.GetOptionalBool(input, "use_regex", false);

            // A broken regex (e.g. an unescaped '(') is repaired or searched as plain text, with a NOTE — see SearchPattern.
            Regex regex = SearchPattern.Build(query, useRegex, matchCase, matchWholeWord, out string? patternNote);
            string noteLine = patternNote == null ? string.Empty : patternNote + "\n";

            err = ToolsIOHelpers.ReadLines(path, out List<string> lines, out _);
            if (err != null) return err;

            var matches = new List<(int index, string text)>();
            for (int i = 0; i < lines.Count; i++)
            {
                try
                {
                    if (regex.IsMatch(lines[i]))
                        matches.Add((i, lines[i]));
                }
                catch (RegexMatchTimeoutException)
                {
                    return noteLine + $"Error: Regex match timed out on line {i}. " +
                           $"The pattern may be too complex for this file.";
                }
            }

            if (matches.Count == 0)
            {
                string? hint = SearchPattern.NoMatchHint(query, useRegex);
                return noteLine + $"No matches found for \"{query}\"." + (hint != null ? "\n" + hint : string.Empty);
            }

            int idxPad = Math.Max(lines.Count >= 1000 ? 4 : 3, (lines.Count - 1).ToString().Length);

            var sb = new StringBuilder();
            sb.Append(noteLine);
            sb.AppendLine($"Found {matches.Count} match(es) for \"{query}\":");
            foreach (var (idx, text) in matches)
            {
                sb.Append("  [");
                sb.Append(idx.ToString().PadLeft(idxPad, '0'));
                sb.Append("] ");
                sb.AppendLine(text);
            }

            return sb.ToString();
        }
    }
}
