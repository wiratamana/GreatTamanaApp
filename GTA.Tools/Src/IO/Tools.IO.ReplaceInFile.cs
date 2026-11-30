using System;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace GTA.Tools
{
    internal static partial class ToolsIO
    {
        [ToolTag("io-specialist")]
        [FileMutating]
        [ToolInfo(
            name: "replace_in_file",
            description: "Find-and-replace occurrences of a string (or regex pattern) across the entire " +
                         "file content and save the result. " +
                         "Much more efficient than calling search_line + edit_line for every matched line. " +
                         "Line endings are handled automatically: multi-line 'old_text' / 'new_text' can be " +
                         "written with plain \\n and still match (and be written into) CRLF files; the file's " +
                         "own line ending style and encoding (BOM) are kept. " +
                         "Returns the number of replacements made.")]
        [Parameter(index: 0, name: "path",
            type: "string",
            description: "Full absolute Windows path of the file to modify.",
            required: true)]
        [Parameter(index: 1, name: "old_text",
            type: "string",
            description: "The text (or regex pattern when use_regex=true) to search for.",
            required: true)]
        [Parameter(index: 2, name: "new_text",
            type: "string",
            description: "The replacement text. " +
                         "When use_regex=true, standard .NET substitution syntax applies (e.g. $1 for group 1).",
            required: true)]
        [Parameter(index: 3, name: "use_regex",
            type: "boolean",
            description: "If true, 'old_text' is treated as a .NET regular expression. Defaults to false.",
            required: false)]
        [Parameter(index: 4, name: "match_case",
            type: "boolean",
            description: "If true, matching is case-sensitive. Defaults to false (case-insensitive).",
            required: false)]
        [Parameter(index: 5, name: "max_count",
            type: "integer",
            description: "Maximum number of replacements to make. " +
                         "0 (default) means replace all occurrences.",
            required: false)]
        public static object ReplaceInFile(JsonObject input)
        {
            string? err = ToolsIOHelpers.ResolveExistingFile(input, "path", out string path);
            if (err != null) return err;

            string? oldText = input["old_text"]?.GetValue<string>();
            if (string.IsNullOrEmpty(oldText))
                return "Error: 'old_text' parameter is missing or empty.";

            string newText = input["new_text"]?.GetValue<string>() ?? string.Empty;

            bool useRegex  = ToolsIOHelpers.GetOptionalBool(input, "use_regex", false);
            bool matchCase = ToolsIOHelpers.GetOptionalBool(input, "match_case", false);
            int  maxCount  = 0;

            JsonNode? mcNode = input["max_count"];
            if (mcNode != null)
            {
                if (!ToolsIOHelpers.TryGetInt(mcNode, out maxCount))
                    return "Error: 'max_count' must be a valid integer.";
                if (maxCount < 0)
                    return $"Error: 'max_count' must be >= 0, but got {maxCount}.";
            }

            // ── Read the file (keep its encoding, so a file without BOM is not written back with a BOM) ──
            string   original;
            Encoding fileEncoding;
            try
            {
                long fileSize = new FileInfo(path).Length;
                if (fileSize > ToolsIOHelpers.MAX_READ_BYTES)
                    return $"Error: File is too large to process ({ToolsIOHelpers.FormatBytes(fileSize)}). " +
                           "Use read_line/edit_line for targeted edits on large files.";

                using var fs     = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                                                    detectEncodingFromByteOrderMarks: true);
                original     = reader.ReadToEnd();
                fileEncoding = reader.CurrentEncoding;
            }
            catch (UnauthorizedAccessException) { return $"Error: Access denied — cannot read '{path}'."; }
            catch (IOException ex)              { return $"Error: IO error while reading '{path}': {ex.Message}"; }
            catch (Exception ex)                { return $"Error: Unexpected error while reading '{path}': {ex.Message}"; }

            // ── Line endings: work on LF-only text, then write the file's own line ending back ──
            // The model usually sends "\n", the file may use CRLF. Instead of failing with "no match",
            // both sides are compared as LF and the original style is restored when saving.
            string? eol = DetectDominantEol(original, out bool mixedEol);
            string work = NormalizeFileToLf(original, eol);

            string oldLf = NormalizeInputToLf(oldText);   // a stray "\r\n" / "\r" from the model becomes "\n"
            string newLf = NormalizeInputToLf(newText);

            // A regex written with the escapes \r\n (two escape sequences) must match the LF-only text too.
            if (useRegex)
                oldLf = oldLf.Replace("\\r\\n", "\\n");

            string pattern = useRegex ? oldLf : Regex.Escape(oldLf);
            RegexOptions options = matchCase ? RegexOptions.None : RegexOptions.IgnoreCase;

            Regex regex;
            try
            {
                regex = new Regex(pattern, options, TimeSpan.FromSeconds(10));
            }
            catch (ArgumentException ex)
            {
                return $"Error: Invalid regex pattern — {ex.Message}";
            }

            int replacements = 0;
            string modified;
            try
            {
                modified = regex.Replace(work, m =>
                {
                    if (maxCount == 0 || replacements < maxCount)
                    {
                        string result = useRegex ? m.Result(newLf) : newLf;
                        replacements++;
                        return result;
                    }
                    return m.Value;
                });
            }
            catch (RegexMatchTimeoutException)
            {
                return "Error: Regex replacement timed out. The pattern may be too complex for this file.";
            }
            catch (FormatException ex)
            {
                return $"Error: Invalid substitution syntax in 'new_text': {ex.Message}";
            }

            if (replacements == 0)
                return $"No matches found for \"{oldText}\" — file was not modified.";

            // Back to the file's own line ending style (nothing to do for LF files).
            if (eol != null && eol != "\n")
                modified = modified.Replace("\n", eol);

            string tempPath = path + ".tmp_" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(tempPath, modified, fileEncoding);
                File.Move(tempPath, path, overwrite: true);
            }
            catch (UnauthorizedAccessException)
            {
                try { File.Delete(tempPath); } catch { }
                return $"Error: Access denied — cannot write to '{path}'.";
            }
            catch (IOException ex)
            {
                try { File.Delete(tempPath); } catch { }
                return $"Error: IO error while writing '{path}': {ex.Message}";
            }
            catch (Exception ex)
            {
                try { File.Delete(tempPath); } catch { }
                return $"Error: Unexpected error while writing '{path}': {ex.Message}";
            }

            string scope = maxCount == 0 ? "all" : $"first {maxCount}";
            string note = eol switch
            {
                "\r\n" => " Line endings: CRLF kept.",
                "\r"   => " Line endings: CR kept.",
                _      => string.Empty,
            };
            if (mixedEol)
                note += " WARNING: the file had mixed line endings; all lines now use the most common style.";

            return $"Replaced {replacements} occurrence(s) ({scope}) of \"{oldText}\" in '{path}'.{note}";
        }

        /// <summary>
        /// Most common line ending of <paramref name="text"/>: "\r\n", "\n" or "\r". null when the text has no line break at all.
        /// <paramref name="mixed"/> is true when more than one style is present.
        /// </summary>
        private static string? DetectDominantEol(string text, out bool mixed)
        {
            int crlf = 0, lf = 0, cr = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\r')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\n') { crlf++; i++; }
                    else cr++;
                }
                else if (c == '\n') lf++;
            }

            int styles = (crlf > 0 ? 1 : 0) + (lf > 0 ? 1 : 0) + (cr > 0 ? 1 : 0);
            mixed = styles > 1;
            if (styles == 0) return null;

            if (crlf >= lf && crlf >= cr) return "\r\n";
            return lf >= cr ? "\n" : "\r";
        }

        /// <summary>
        /// File text → LF only. "\r\n" always becomes "\n". A lone "\r" becomes "\n" only when "\r" is the file's own
        /// line ending (old Mac style); otherwise it is left alone.
        /// </summary>
        private static string NormalizeFileToLf(string text, string? eol)
        {
            string t = text.Replace("\r\n", "\n");
            return eol == "\r" ? t.Replace("\r", "\n") : t;
        }

        /// <summary>Text typed by the model (old_text / new_text) → LF only.</summary>
        private static string NormalizeInputToLf(string text)
            => text.Replace("\r\n", "\n").Replace("\r", "\n");
    }
}
