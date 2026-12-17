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
        [ToolTag("directory")]
        [ToolInfo(
            name: "search_in_dir",
            description: "Search for a text pattern across all files (or files matching a glob filter) " +
                         "inside a directory. Returns a clean, compact listing grouped by file: " +
                         "the file's relative path on its own line, followed by '[line_number] line text' " +
                         "for each match. Long lines are truncated and results are capped " +
                         "(per-file and total) to keep the response small and easy to read for an LLM. " +
                         "Line numbers are 0-based (the first line of each file is index 0). " +
                         "'path' can also be a single FILE: then only that file is searched ('filter' and " +
                         "'recursive' are ignored). Text encodings: UTF-8 (with/without BOM), UTF-16/UTF-32 LE " +
                         "with BOM, and Shift-JIS (CP932) — a file that is not valid UTF-8 but is valid " +
                         "Shift-JIS is decoded as Shift-JIS automatically, so Japanese search text works; " +
                         "such files are marked '[Shift-JIS (CP932)]' in the result. In single-file mode a " +
                         "binary file, a file with NUL bytes, a file that is too large (>50 MB) or a file in " +
                         "an unsupported encoding returns a clear error instead of being silently skipped.")]
        [Parameter(index: 0, name: "path",
            type: "string",
            description: "Full absolute Windows path of the directory to search, or of a single file to " +
                         "search inside.",
            required: true)]
        [Parameter(index: 1, name: "content",
            type: "string",
            description: "The text or pattern to search for.",
            required: true)]
        [Parameter(index: 2, name: "filter",
            type: "string",
            description: "Glob file filter. Supports * ? [abc] [a-z] [!abc] {cs,md} ** and several patterns " +
                         "separated by ';'. A pattern without '/' matches the file NAME (e.g. '*.cs', " +
                         "'Tools.IO.[ACD]*.cs', '*.{cs,xaml}'); a pattern with '/' matches the path relative " +
                         "to 'path' (e.g. 'Src/**/*.cs'). Case-insensitive. Defaults to '*' (all files).",
            required: false)]
        [Parameter(index: 3, name: "recursive",
            type: "boolean",
            description: "If true (default), search all sub-directories as well.",
            required: false)]
        [Parameter(index: 4, name: "use_regex",
            type: "boolean",
            description: "If true, 'content' is a .NET regular expression, e.g. 'void (Style|Apply)\\w*\\(' — special characters " +
                         "( ) [ ] { } . * + ? | ^ $ must be escaped with a backslash to match literally. Without use_regex " +
                         "(default false) the text is searched literally, so '|' does NOT mean 'or'. A regex with unbalanced " +
                         "brackets is repaired automatically (or searched as plain text) and the result starts with a NOTE.",
            required: false)]
        [Parameter(index: 5, name: "match_case",
            type: "boolean",
            description: "If true, matching is case-sensitive. Defaults to false (case-insensitive).",
            required: false)]
        [Parameter(index: 6, name: "max_matches_per_file",
            type: "integer",
            description: "Maximum number of matching lines to show per file. Extra matches are summarized " +
                         "as '... N more match(es) in this file'. Defaults to 20 in directory mode. In " +
                         "single-file mode it defaults to max_total_matches (200).",
            required: false)]
        [Parameter(index: 7, name: "max_total_matches",
            type: "integer",
            description: "Maximum total matching lines to show across all files before stopping the search " +
                         "early. Defaults to 200.",
            required: false)]
        [Parameter(index: 8, name: "max_line_length",
            type: "integer",
            description: "Matching lines longer than this are truncated with '…'. Defaults to 300 characters.",
            required: false)]
        [Parameter(index: 9, name: "exclude_hidden_dirs",
            type: "boolean",
            description: "If true (default), skip every sub-folder whose name starts with a dot (e.g. '.git', '.vs', " +
                         "'.idea') and everything inside them. Set false to include them. Ignored in single-file mode.",
            required: false)]
        public static object SearchInDir(JsonObject input)
        {
            // The model sometimes uses grep-style parameter names. Accept them instead of failing.
            input = NormalizeSearchAliases(input, out bool patternAliasUsed);

            object first = SearchInDirCore(input);

            // Regex-looking text searched literally with no hit (e.g. "a|b|c\.js" without use_regex): retry once as a regex.
            // Only when the caller did not set use_regex at all. A literal search for such text is almost never intended.
            if (first is string firstText &&
                input["use_regex"] == null &&
                firstText.StartsWith("No matches", StringComparison.OrdinalIgnoreCase) &&
                input["content"]?.GetValue<string>() is string q && LooksLikeRegex(q, patternAliasUsed))
            {
                JsonObject retry = (JsonObject)input.DeepClone();
                retry["use_regex"] = true;
                object second = SearchInDirCore(retry);
                if (second is string secondText &&
                    !secondText.StartsWith("No matches", StringComparison.OrdinalIgnoreCase) &&
                    !secondText.StartsWith("Error", StringComparison.OrdinalIgnoreCase))
                {
                    return "NOTE: 'use_regex' was not set and the literal text had no match, so it was searched as a regular " +
                           "expression (use_regex=true). Set use_regex=true yourself next time.\n" + secondText;
                }
            }

            return first;
        }

        // alias -> real parameter name. A string alias is only used for a string parameter, a bool alias only for a bool one.
        private static readonly (string Alias, string Real)[] SearchAliases =
        {
            ("pattern", "content"), ("regex", "content"), ("query", "content"), ("search", "content"),
            ("text", "content"), ("search_text", "content"), ("search_term", "content"), ("keyword", "content"),
            ("file_pattern", "filter"), ("glob", "filter"), ("include", "filter"), ("file_filter", "filter"),
            ("file_glob", "filter"), ("files", "filter"), ("file_type", "filter"),
            ("directory", "path"), ("dir", "path"), ("folder", "path"),
            ("regex", "use_regex"), ("regexp", "use_regex"), ("is_regex", "use_regex"),
            ("case_sensitive", "match_case"), ("ignore_case", "match_case"),
        };

        private static bool IsStringNode(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? _);
        private static bool IsBoolNode(JsonNode? n)   => n is JsonValue v && v.TryGetValue(out bool _);

        private static JsonObject NormalizeSearchAliases(JsonObject input, out bool patternAliasUsed)
        {
            patternAliasUsed = false;
            JsonObject? copy = null;
            foreach (var (alias, real) in SearchAliases)
            {
                JsonNode? src = (copy ?? input)[alias];
                if (src == null) continue;

                bool realIsBool = real == "use_regex" || real == "match_case";
                if (realIsBool ? !IsBoolNode(src) : !IsStringNode(src)) continue;

                // A real parameter that is already given (non-empty) wins over an alias.
                JsonNode? existing = (copy ?? input)[real];
                if (existing != null && !(existing is JsonValue ev && ev.TryGetValue(out string? es) && string.IsNullOrEmpty(es)))
                    continue;

                copy ??= (JsonObject)input.DeepClone();
                JsonNode value = copy[alias]!.DeepClone();
                if (alias == "ignore_case") value = JsonValue.Create(!value.GetValue<bool>())!;   // inverse meaning
                copy.Remove(real);
                copy[real] = value;

                if (real == "content" && (alias == "pattern" || alias == "regex")) patternAliasUsed = true;
                // 'regex': "<text>" means: this text IS a regular expression.
                if (real == "content" && alias == "regex" && copy["use_regex"] == null) copy["use_regex"] = true;
            }
            return copy ?? input;
        }

        private static bool LooksLikeRegex(string q, bool patternAliasUsed)
        {
            if (q.Contains('|') || q.Contains('\\') || q.Contains(".*") || q.Contains(".+")) return true;
            return patternAliasUsed && (q.StartsWith('^') || q.EndsWith('$'));
        }

        /// <summary>Walks up from a non-existing path to the nearest existing directory. Null if none (e.g. bad drive).</summary>
        private static string? FindExistingParentDir(string path)
        {
            try
            {
                string? current = Path.GetDirectoryName(path.TrimEnd('\\', '/'));
                while (!string.IsNullOrEmpty(current))
                {
                    if (Directory.Exists(current)) return current;
                    current = Path.GetDirectoryName(current);
                }
            }
            catch (Exception) { /* invalid path chars etc. */ }
            return null;
        }

        private static object SearchInDirCore(JsonObject input)
        {
            // 'path' may be a directory (search all files in it) or a single file (search just that file).
            // 1) existing file  -> search just that file
            // 2) existing dir   -> search that dir
            // 3) neither exists -> walk UP to the nearest existing parent folder and search there (with a NOTE).
            string? rawPath = input["path"]?.GetValue<string>();
            string? filePath = null;
            string dirPath = string.Empty;
            string fallbackNote = string.Empty;
            string? cleanedRaw = string.IsNullOrWhiteSpace(rawPath) ? null : ToolsIOHelpers.CleanPath(rawPath);
            if (cleanedRaw != null && File.Exists(cleanedRaw))
            {
                filePath = cleanedRaw;
            }
            else if (cleanedRaw != null && !Directory.Exists(cleanedRaw))
            {
                string? parent = FindExistingParentDir(cleanedRaw);
                if (parent == null)
                    return $"Error: Directory not found at '{cleanedRaw}' (no existing parent folder either).";
                dirPath = parent;
                fallbackNote = $"NOTE: '{cleanedRaw}' does not exist. Searched the nearest existing parent folder '{parent}' instead.\n";
            }
            else
            {
                string? err = ToolsIOHelpers.ResolveExistingDir(input, "path", out dirPath);
                if (err != null) return err;
            }

            string? query = input["content"]?.GetValue<string>();
            if (string.IsNullOrEmpty(query))
                return "Error: 'content' parameter is missing or empty.";

            string filter    = input["filter"]?.GetValue<string>()     ?? "*";
            bool   recursive = ToolsIOHelpers.GetOptionalBool(input, "recursive", true);
            bool   excludeHidden = ToolsIOHelpers.GetOptionalBool(input, "exclude_hidden_dirs", true);
            bool   useRegex  = ToolsIOHelpers.GetOptionalBool(input, "use_regex", false);
            bool   matchCase = ToolsIOHelpers.GetOptionalBool(input, "match_case", false);

            int maxPerFile = ToolsIOHelpers.TryGetInt(input["max_matches_per_file"], out int mpf) ? mpf : 20;
            if (maxPerFile <= 0) maxPerFile = 20;

            int maxTotal = ToolsIOHelpers.TryGetInt(input["max_total_matches"], out int mt) ? mt : 200;
            if (maxTotal <= 0) maxTotal = 200;

            int maxLineLen = ToolsIOHelpers.TryGetInt(input["max_line_length"], out int mll) ? mll : 300;
            if (maxLineLen <= 0) maxLineLen = 300;

            // A broken regex (e.g. an unescaped '(') is repaired or searched as plain text, with a NOTE — see SearchPattern.
            Regex regex = SearchPattern.Build(query, useRegex, matchCase, wholeWord: false, out string? patternNote);
            string noteLine = fallbackNote + (patternNote == null ? string.Empty : patternNote + "\n");
            string? noMatchHint = SearchPattern.NoMatchHint(query, useRegex);

            // 'path' points to a FILE: search just that file (see SearchSingleFile).
            if (filePath != null)
            {
                // One file: use the per-file limit if the caller gave one, else the total limit.
                int fileLimit = input["max_matches_per_file"] != null ? maxPerFile : maxTotal;
                string single = SearchSingleFile(filePath, query, regex, Math.Min(fileLimit, maxTotal), maxLineLen);
                return noteLine + single +
                       (noMatchHint != null && single.StartsWith("No matches", StringComparison.OrdinalIgnoreCase) ? "\n" + noMatchHint : string.Empty);
            }

            GlobFilter? glob = GlobFilter.TryParse(filter, out string? globErr);
            if (glob == null) return "Error: " + globErr;

            List<string> files;
            List<string> skippedDirs = new();
            int scanned;
            try
            {
                files = GlobFilter.EnumerateFiles(dirPath, glob, recursive, 0, excludeHidden, skippedDirs, out scanned);
            }
            catch (Exception ex) { return $"Error: Unexpected error while enumerating '{dirPath}': {ex.Message}"; }

            if (files.Count == 0)
                return noteLine + $"No files found in '{dirPath}' matching filter '{filter}' " +
                       $"(understood as: {glob.Describe()}; {scanned} file(s) scanned" +
                       (recursive ? ", sub-directories included" : ", top folder only") + "). " +
                       GlobFilter.SupportedSyntax;

            var sb         = new StringBuilder();
            int totalFiles = 0;
            int totalHits  = 0;
            bool truncatedGlobally = false;

            const long MAX_SEARCH_FILE_BYTES = 50L * 1024 * 1024; // 50 MB

            foreach (string file in files)
            {
                if (totalHits >= maxTotal)
                {
                    truncatedGlobally = true;
                    break;
                }

                // Cheap check first: known binary extensions never get opened as text.
                if (ToolsIOHelpers.IsBinaryExtension(file))
                    continue;

                long fileLen;
                try { fileLen = new FileInfo(file).Length; }
                catch { continue; }

                if (fileLen == 0 || fileLen > MAX_SEARCH_FILE_BYTES)
                    continue;

                // Fallback for binary files with no recognizable extension: sniff for NUL bytes.
                if (ToolsIOHelpers.IsBinaryContent(file))
                    continue;

                string[] lines;
                string? decodedAs = null;   // set only when the file is NOT plain UTF-8 (e.g. Shift-JIS)
                try
                {
                    byte[] bytes = File.ReadAllBytes(file);
                    if (DecodeTextBytes(bytes, out string decoded, out string decName) == null)
                    {
                        lines = SplitLines(decoded);
                        if (decName == ShiftJisName) decodedAs = decName;
                    }
                    else
                    {
                        // Not clean text: keep the old behaviour (lossy UTF-8) so nothing that matched before is lost.
                        lines = File.ReadAllLines(file, Encoding.UTF8);
                    }
                }
                catch
                {
                    continue;
                }

                var fileHits = new List<(int idx, string text)>();
                int fileMatchCount = 0;

                for (int i = 0; i < lines.Length; i++)
                {
                    bool match;
                    try   { match = regex.IsMatch(lines[i]); }
                    catch (RegexMatchTimeoutException) { continue; }

                    if (!match) continue;

                    fileMatchCount++;

                    if (fileHits.Count < maxPerFile && totalHits + fileHits.Count < maxTotal)
                        fileHits.Add((i, lines[i]));
                }

                if (fileMatchCount == 0) continue;

                totalFiles++;
                totalHits += fileHits.Count;

                string rel = Path.GetRelativePath(dirPath, file);

                if (sb.Length > 0) sb.Append('\n');
                sb.Append(rel);
                if (decodedAs != null) sb.Append("  [").Append(decodedAs).Append(']');
                sb.Append('\n');

                foreach (var (idx, text) in fileHits)
                {
                    string line = text.Trim();
                    if (line.Length > maxLineLen)
                        line = line.Substring(0, maxLineLen) + "…";

                    sb.Append('[').Append(idx).Append("] ").Append(line).Append('\n');
                }

                int remaining = fileMatchCount - fileHits.Count;
                if (remaining > 0)
                    sb.Append("... ").Append(remaining).Append(" more match(es) in this file\n");
            }

            string skippedNote = skippedDirs.Count > 0
                ? $"\nWARNING: {skippedDirs.Count} folder(s) could not be read and were skipped."
                : string.Empty;

            if (totalHits == 0)
                return noteLine + $"No matches found for \"{query}\" in '{dirPath}' (filter: {filter}; {files.Count} file(s) searched)." +
                       skippedNote + (noMatchHint != null ? "\n" + noMatchHint : string.Empty);

            string header = $"Found {totalHits} match(es) in {totalFiles} file(s) for \"{query}\" (filter: {filter})" +
                             (truncatedGlobally ? $" — stopped early at max_total_matches={maxTotal}" : "") + ":\n\n";

            return noteLine + header + sb.ToString() + skippedNote;
        }

        // ── Single-file mode (path points to a file, not a directory) ──────────────

        private const long MAX_SINGLE_FILE_BYTES = 50L * 1024 * 1024; // 50 MB, same limit as directory mode

        /// <summary>
        /// Search ONE file. Unlike directory mode (which silently skips unreadable/binary files), here the user
        /// asked for this exact file, so every reason it cannot be searched is reported as an explicit error:
        /// binary type, NUL bytes, too large, locked/denied, or bytes that are not valid text.
        /// Supported text encodings: UTF-8 (with/without BOM), UTF-16 LE/BE (BOM), UTF-32 LE (BOM).
        /// </summary>
        private static string SearchSingleFile(
            string file, string query, Regex regex, int maxMatches, int maxLineLen)
        {
            string ext = Path.GetExtension(file);

            if (ToolsIOHelpers.IsBinaryExtension(file))
                return $"Error: '{file}' is not readable as text — '{ext}' is a known binary file type. " +
                       "Use a different tool for this file (e.g. load_image for images).";

            long len;
            try { len = new FileInfo(file).Length; }
            catch (Exception ex) { return $"Error: Cannot get the size of '{file}': {ex.Message}"; }

            if (len == 0)
                return $"'{file}' is empty (0 bytes) — nothing to search.";
            if (len > MAX_SINGLE_FILE_BYTES)
                return $"Error: '{file}' is too large to search ({ToolsIOHelpers.FormatBytes(len)}, " +
                       $"limit {ToolsIOHelpers.FormatBytes(MAX_SINGLE_FILE_BYTES)}).";

            byte[] bytes;
            try
            {
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var ms = new MemoryStream((int)Math.Min(len, int.MaxValue));
                fs.CopyTo(ms);
                bytes = ms.ToArray();
            }
            catch (UnauthorizedAccessException) { return $"Error: Access denied — cannot read '{file}'."; }
            catch (IOException ex)              { return $"Error: IO error while reading '{file}': {ex.Message}"; }
            catch (Exception ex)                { return $"Error: Unexpected error while reading '{file}': {ex.Message}"; }

            string? decodeError = DecodeTextBytes(bytes, out string text, out string encName);
            if (decodeError != null)
                return $"Error: '{file}' is not readable as text — {decodeError} " +
                       "Use detect_encoding to check the file.";

            var hits = new List<(int idx, string text)>();
            int matchCount = 0;
            int lineNo = 0;
            using (var reader = new StringReader(text))
            {
                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    bool match;
                    try   { match = regex.IsMatch(line); }
                    catch (RegexMatchTimeoutException) { lineNo++; continue; }

                    if (match)
                    {
                        matchCount++;
                        if (hits.Count < maxMatches) hits.Add((lineNo, line));
                    }
                    lineNo++;
                }
            }

            if (matchCount == 0)
                return $"No matches found for \"{query}\" in file '{Path.GetFileName(file)}' ({lineNo} line(s), {encName}).";

            var sb = new StringBuilder();
            sb.Append($"Found {matchCount} match(es) in file '{Path.GetFileName(file)}' for \"{query}\" ({lineNo} line(s), {encName}):\n\n");
            foreach (var (idx, lineText) in hits)
            {
                string t = lineText.Trim();
                if (t.Length > maxLineLen)
                    t = t.Substring(0, maxLineLen) + "…";
                sb.Append('[').Append(idx).Append("] ").Append(t).Append('\n');
            }

            int remaining = matchCount - hits.Count;
            if (remaining > 0)
                sb.Append("... ").Append(remaining).Append(" more match(es) in this file\n");

            return sb.ToString();
        }

        // ── Text decoding (shared by file mode and directory mode) ─────────────────

        private const string ShiftJisName = "Shift-JIS (CP932)";

        // Strict Shift-JIS (CP932 = Windows-31J, what Japanese Windows apps write). .NET needs the code-pages
        // provider registered once. null = not available on this machine.
        private static readonly Lazy<Encoding?> StrictShiftJis = new(() =>
        {
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                return Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            }
            catch { return null; }
        });

        /// <summary>
        /// Decode file bytes as text. Order: BOM (UTF-8 / UTF-16 / UTF-32 LE) → strict UTF-8 → strict Shift-JIS.
        /// Returns null on success (text + encName are set), or a short reason why the bytes are not text.
        /// Without a BOM, NUL bytes in the first 8000 bytes mean binary. A Shift-JIS result with many control
        /// characters is treated as binary (random bytes can accidentally be valid Shift-JIS).
        /// </summary>
        private static string? DecodeTextBytes(byte[] bytes, out string text, out string encName)
        {
            text = string.Empty;
            encName = string.Empty;

            Encoding? bomEnc = null;
            int skip = 0;
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            { bomEnc = new UTF8Encoding(false, true); skip = 3; encName = "UTF-8 (BOM)"; }
            else if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0 && bytes[3] == 0)
            { bomEnc = new UTF32Encoding(false, false, true); skip = 4; encName = "UTF-32 LE"; }
            else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            { bomEnc = new UnicodeEncoding(false, false, true); skip = 2; encName = "UTF-16 LE"; }
            else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            { bomEnc = new UnicodeEncoding(true, false, true); skip = 2; encName = "UTF-16 BE"; }

            if (bomEnc != null)
            {
                try
                {
                    text = bomEnc.GetString(bytes, skip, bytes.Length - skip);
                    return null;
                }
                catch (DecoderFallbackException)
                {
                    return $"the bytes are not valid {encName}.";
                }
            }

            int sample = Math.Min(bytes.Length, 8000);
            for (int i = 0; i < sample; i++)
            {
                if (bytes[i] == 0)
                    return "it contains NUL bytes (binary content, or UTF-16/32 without a BOM).";
            }

            try
            {
                text = new UTF8Encoding(false, true).GetString(bytes);
                encName = "UTF-8";
                return null;
            }
            catch (DecoderFallbackException) { /* try Shift-JIS below */ }

            Encoding? sjis = StrictShiftJis.Value;
            if (sjis != null)
            {
                try
                {
                    string s = sjis.GetString(bytes);
                    int ctrl = 0;
                    foreach (char c in s)
                    {
                        if ((c < 0x20 && c != '\t' && c != '\n' && c != '\r' && c != '\f') || c == 0x7F)
                            ctrl++;
                    }
                    if (ctrl * 100 <= s.Length)
                    {
                        text = s;
                        encName = ShiftJisName;
                        return null;
                    }
                }
                catch (DecoderFallbackException) { /* not Shift-JIS either */ }
            }

            return "the bytes are neither valid UTF-8 nor valid Shift-JIS (binary, or another encoding such as EUC-JP).";
        }

        /// <summary>Split text into lines the same way File.ReadAllLines does (\r\n, \n and \r all end a line).</summary>
        private static string[] SplitLines(string text)
        {
            var list = new List<string>();
            using var reader = new StringReader(text);
            string? line;
            while ((line = reader.ReadLine()) != null)
                list.Add(line);
            return list.ToArray();
        }
    }
}
