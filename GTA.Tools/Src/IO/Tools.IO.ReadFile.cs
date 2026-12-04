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
        /// read_file returns a file COMPLETELY, so it only accepts files that are small enough to fit in the model's
        /// context (512 KB is roughly 130 000 tokens). Bigger files must be read with read_line / search_line.
        /// (The shared MAX_READ_BYTES of 50 MB is far too big for this: one 7 MB build.ninja made a whole call fail.)
        /// </summary>
        private const long ReadFileMaxBytes = 512L * 1024;

        [ToolTag("essential", "bootstrap")]
        [StrictParameters]
        [ToolInfo(
            name: "read_file",
            description: "Read and return the text content of a file from the local Windows machine. " +
                         "Each line is prefixed with its 0-based index in [NNN] format " +
                         "(3-digit padding for files under 1 000 lines, 4-digit for 1 000 or more). " +
                         "Line numbers are 0-based (the first line of the file is index 0). " +
                         "With only 'path' it returns the WHOLE file (files up to 512 KB are accepted). " +
                         "Optional 'start' (0-based line index) returns the file from that line to the END; " +
                         "add 'length' to return only that many lines (no extra context lines are added). " +
                         "For a bigger file use read_line, search_line or 'start'/'length'. " +
                         "If the returned text would be bigger than 512 KB, NOTHING is returned and a warning says so.")]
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

                string[] allLines = File.ReadAllLines(path, Encoding.UTF8);
                int      total    = allLines.Length;

                if (total == 0)
                    return $"(File is empty: {path})";
                FileViewLedger? ledger = FileViewLedger.Current;
                if (ledger != null && ledger.TryGetCovering(path, 0, total - 1, out string shownBy))
                {
                    return $"[Not repeated] The whole of '{path}' ({total} line(s)) was already returned by {shownBy} " +
                           "earlier in this same round, and the file has not changed since. See that result above. " +
                           "(Need a fresh copy anyway? Request it again in the next round.)";
                }

                int padWidth = Math.Max(total >= 1000 ? 4 : 3, (total - 1).ToString().Length);
                var sb       = new StringBuilder((int)Math.Min(fileSize + 1024, (long)int.MaxValue));

                for (int i = 0; i < total; i++)
                {
                    sb.Append('[');
                    sb.Append(i.ToString().PadLeft(padWidth, '0'));
                    sb.Append("] ");
                    sb.AppendLine(allLines[i]);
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
        /// missing. Unlike read_line it adds NO context margin. Same answer-size rule as the whole-file mode: when the text
        /// to return is over <see cref="ReadFileMaxBytes"/>, nothing is returned, only a short warning.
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

            long chars = 0;
            for (int i = start; i <= last; i++) chars += lineList[i].Length + 8;
            if (chars > ReadFileMaxBytes)
                return $"Error: lines {start}–{last} of '{path}' are too large to return (about {ToolsIOHelpers.FormatBytes(chars)}; " +
                       $"the limit is {ToolsIOHelpers.FormatBytes(ReadFileMaxBytes)}). NOTHING was returned. " +
                       "Ask for a smaller range with 'length', or use search_line / search_in_dir.";

            FileViewLedger? ledger = FileViewLedger.Current;
            if (ledger != null && ledger.TryGetCovering(path, start, last, out string shownBy))
            {
                return $"[Not repeated] Lines {start}–{last} of '{path}' were already returned by {shownBy} " +
                       "earlier in this same round, and the file has not changed since. See that result above. " +
                       "(Need a fresh copy anyway? Request it again in the next round.)";
            }

            int padWidth = Math.Max(total >= 1000 ? 4 : 3, last.ToString().Length);
            var sb       = new StringBuilder((int)Math.Min(chars + 64, (long)int.MaxValue));
            for (int i = start; i <= last; i++)
            {
                sb.Append('[');
                sb.Append(i.ToString().PadLeft(padWidth, '0'));
                sb.Append("] ");
                sb.AppendLine(lineList[i]);
            }

            ledger?.RecordShown(path, start, last, total, "read_file", replaceExisting: false);
            return sb.ToString();
        }
    }
}
