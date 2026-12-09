using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace GTA.Tools
{
    internal static partial class ToolsIO
    {
        /// <summary>
        /// SAFETY LIMIT for the answer of read_file / read_line: 100 KB is roughly 25 000 tokens. The old limit was 512 KB
        /// (about 130 000 tokens): one read of a few lines of a session.json that held a base64 image put ~240 000 tokens into
        /// the context and made the next call a huge cache write. Bigger files must be read with 'start'/'length',
        /// read_line, or search_line (max_line_length).
        /// (The shared MAX_READ_BYTES of 50 MB is far too big for this: one 7 MB build.ninja made a whole call fail.)
        /// </summary>
        private const long ReadFileMaxBytes = 100L * 1024;

        /// <summary>
        /// EVERY line longer than this is cut to this many characters, always (a base64 image or a minified bundle on ONE line
        /// can be hundreds of KB). The cut is marked in the text and in a NOTE at the end.
        /// </summary>
        private const int LongLineCutChars = 2000;

        /// <summary>Appends one numbered line. A line over <see cref="LongLineCutChars"/> is cut and marked. Returns true when it was cut.</summary>
        private static bool AppendNumberedLine(StringBuilder sb, int index, int padWidth, string text)
        {
            sb.Append('[');
            sb.Append(index.ToString().PadLeft(padWidth, '0'));
            sb.Append("] ");
            if (text.Length > LongLineCutChars)
            {
                sb.Append(text, 0, LongLineCutChars);
                sb.Append($"… [LINE CUT: {text.Length - LongLineCutChars:N0} more characters of this line are not shown]");
                sb.AppendLine();
                return true;
            }
            sb.AppendLine(text);
            return false;
        }

        /// <summary>Size of the answer for the lines first..last, with every long line already counted as cut.</summary>
        private static long CappedAnswerChars(IReadOnlyList<string> lines, int first, int last)
        {
            long chars = 0;
            for (int i = first; i <= last; i++)
                chars += Math.Min(lines[i].Length, LongLineCutChars) + 8 + (lines[i].Length > LongLineCutChars ? 80 : 0);
            return chars;
        }

        private static string TooLargeAnswerMessage(string path, int first, int last, long chars) =>
            $"Error: lines {first}–{last} of '{path}' are too large to return (about {ToolsIOHelpers.FormatBytes(chars)}; " +
            $"the limit is {ToolsIOHelpers.FormatBytes(ReadFileMaxBytes)}, lines over {LongLineCutChars} characters are cut). " +
            "NOTHING was returned. Ask for a smaller range with 'length', or use search_line / search_in_dir.";

        private static string CutNote(int cutLines) =>
            $"[NOTE: {cutLines} very long line(s) were cut to {LongLineCutChars} characters. " +
            "Use search_line (max_line_length) to look at one of them.]";

        [ToolTag("essential", "bootstrap")]
        [StrictParameters]
        [ToolInfo(
            name: "read_file",
            description: "Read and return the text content of a file from the local Windows machine. " +
                         "Each line is prefixed with its 0-based index in [NNN] format " +
                         "(3-digit padding for files under 1 000 lines, 4-digit for 1 000 or more). " +
                         "Line numbers are 0-based (the first line of the file is index 0). " +
                         "With only 'path' it returns the WHOLE file (files up to 100 KB are accepted). " +
                         "Optional 'start' (0-based line index) returns the file from that line to the END; " +
                         "add 'length' to return only that many lines (no extra context lines are added). " +
                         "For a bigger file use read_line, search_line or 'start'/'length'. " +
                         "SAFETY LIMIT: the answer is never bigger than 100 KB. Every line longer than 2000 characters is cut to 2000 " +
                         "characters and a note says so (e.g. a base64 image in a JSON file). " +
                         "If the lines you asked for are still too big, NOTHING is returned and a warning says so.")]
        [Parameter(index: 0, name: "path",
            type: "string",
            description: "Full absolute Windows path of the file to read.",
            required: true)]
        [Parameter(index: 1, name: "start",
            type: "integer",
            description: "Optional. 0-based line index to start from. Without 'length' everything from here to the end of the file is returned.",
            required: false)]
        [Parameter(index: 2, name: "length",
            type: "integer",
            description: "Optional. How many lines to return, counted from 'start' (from line 0 if 'start' is not given). " +
                         "Without 'length' the rest of the file is returned. Clamped at the end of the file.",
            required: false)]
        public static object ReadFile(JsonObject input)
        {
            string? err = ToolsIOHelpers.ResolvePath(input, out string path);
            if (err != null) return err;

            // 'start' and/or 'length' given: return that range only (start..end when 'length' is missing).
            if (input["start"] != null || input["length"] != null)
                return ReadFileRange(input, path);

            try
            {
                long fileSize = new FileInfo(path).Length;
                if (fileSize > ReadFileMaxBytes)
                    return $"Error: File is too large for read_file ({ToolsIOHelpers.FormatBytes(fileSize)}; " +
                           $"the limit is {ToolsIOHelpers.FormatBytes(ReadFileMaxBytes)}). NOTHING was returned. " +
                           "Use read_file with 'start'/'length', read_line, or search_line / search_in_dir " +
                           "to find specific lines, or get_file_line_count to see how many lines it has.";

                // ReadLines can read a file that another process has open (and recovers from a lock with a temp copy).
                err = ToolsIOHelpers.ReadLines(path, out List<string> allLines, out _);
                if (err != null) return err;
                int total = allLines.Count;

                if (total == 0)
                    return $"(File is empty: {path})";
                FileViewLedger? ledger = FileViewLedger.Current;
                if (ledger != null && ledger.TryGetCovering(path, 0, total - 1, out string shownBy))
                {
                    return $"[Not repeated] The whole of '{path}' ({total} line(s)) was already returned by {shownBy} " +
                           "earlier in this same round, and the file has not changed since. See that result above. " +
                           "(Need a fresh copy anyway? Request it again in the next round.)";
                }

                long chars = CappedAnswerChars(allLines, 0, total - 1);
                if (chars > ReadFileMaxBytes)
                    return TooLargeAnswerMessage(path, 0, total - 1, chars);

                int padWidth = Math.Max(total >= 1000 ? 4 : 3, (total - 1).ToString().Length);
                var sb       = new StringBuilder((int)Math.Min(chars + 1024, (long)int.MaxValue));
                int cutLines = 0;

                for (int i = 0; i < total; i++)
                    if (AppendNumberedLine(sb, i, padWidth, allLines[i])) cutLines++;

                if (cutLines > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine(CutNote(cutLines));
                    return sb.ToString();   // not recorded in the ledger: the text is incomplete
                }

                ledger?.RecordShown(path, 0, total - 1, total, "read_file", replaceExisting: false);
                return sb.ToString();
            }
            catch (UnauthorizedAccessException)  { return $"Error: Access denied \u2014 cannot read '{path}'."; }
            catch (IOException ex)               { return $"Error: IO error while reading '{path}': {ex.Message}"; }
            catch (Exception ex)                 { return $"Error: Unexpected error while reading '{path}': {ex.Message}"; }
        }

        /// <summary>
        /// read_file with 'start' and/or 'length': the lines start .. start+length-1, or start .. END OF FILE when 'length' is
        /// missing. Unlike read_line it adds NO context margin. Same safety limit as the whole-file mode: lines over
        /// <see cref="LongLineCutChars"/> are always cut, and when the answer is still over <see cref="ReadFileMaxBytes"/>,
        /// nothing is returned, only a short warning.
        /// </summary>
        private static object ReadFileRange(JsonObject input, string path)
        {
            string? err = ToolsIOHelpers.ReadLines(path, out List<string> lineList, out _);
            if (err != null) return err;

            int total = lineList.Count;
            if (total == 0)
                return $"(File is empty: {path})";

            int start = 0;
            if (input["start"] != null)
            {
                if (!ToolsIOHelpers.TryGetInt(input["start"], out start))
                    return "Error: 'start' must be a valid integer (e.g. 0, 10, 100).";
                if (start < 0)
                    return $"Error: 'start' must be >= 0, but got {start}.";
                if (start >= total)
                    return $"Error: 'start' ({start}) is out of range. File has {total} line(s), valid range is 0 – {total - 1}.";
            }

            int length = total - start;   // no 'length' = everything up to the end of the file
            if (input["length"] != null)
            {
                if (!ToolsIOHelpers.TryGetInt(input["length"], out length))
                    return "Error: 'length' must be a valid integer (e.g. 10, 50).";
                if (length < 1)
                    return $"Error: 'length' must be >= 1, but got {length}.";
                if (length > total - start) length = total - start;
            }

            int last = start + length - 1;

            long chars = CappedAnswerChars(lineList, start, last);
            if (chars > ReadFileMaxBytes)
                return TooLargeAnswerMessage(path, start, last, chars);

            FileViewLedger? ledger = FileViewLedger.Current;
            bool anyLongLine = false;
            for (int i = start; i <= last && !anyLongLine; i++)
                anyLongLine = lineList[i].Length > LongLineCutChars;

            if (!anyLongLine && ledger != null && ledger.TryGetCovering(path, start, last, out string shownBy))
            {
                return $"[Not repeated] Lines {start}–{last} of '{path}' were already returned by {shownBy} " +
                       "earlier in this same round, and the file has not changed since. See that result above. " +
                       "(Need a fresh copy anyway? Request it again in the next round.)";
            }

            int padWidth = Math.Max(total >= 1000 ? 4 : 3, last.ToString().Length);
            var sb       = new StringBuilder((int)Math.Min(chars + 64, (long)int.MaxValue));
            int cutLines = 0;
            for (int i = start; i <= last; i++)
                if (AppendNumberedLine(sb, i, padWidth, lineList[i])) cutLines++;

            if (cutLines > 0)
            {
                sb.AppendLine();
                sb.AppendLine(CutNote(cutLines));
                return sb.ToString();   // not recorded in the ledger: the text is incomplete
            }

            ledger?.RecordShown(path, start, last, total, "read_file", replaceExisting: false);
            return sb.ToString();
        }
    }
}
