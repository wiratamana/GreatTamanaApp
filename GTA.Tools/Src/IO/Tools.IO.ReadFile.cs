using System;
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
            description: "Read and return the full text content of a file from the local Windows machine. " +
                         "Each line is prefixed with its 0-based index in [NNN] format " +
                         "(3-digit padding for files under 1 000 lines, 4-digit for 1 000 or more). " +
                         "Line numbers are 0-based (the first line of the file is index 0). " +
                         "Only files up to 512 KB are accepted. For a bigger file, or only part of a file, " +
                         "use read_line (start/length) or search_line. This tool has ONLY the 'path' parameter.")]
        [Parameter(index: 0, name: "path",
            type: "string",
            description: "Full absolute Windows path of the file to read.",
            required: true)]
        public static object ReadFile(JsonObject input)
        {
            string? err = ToolsIOHelpers.ResolvePath(input, out string path);
            if (err != null) return err;

            try
            {
                long fileSize = new FileInfo(path).Length;
                if (fileSize > ReadFileMaxBytes)
                    return $"Error: File is too large for read_file ({ToolsIOHelpers.FormatBytes(fileSize)}; " +
                           $"the limit is {ToolsIOHelpers.FormatBytes(ReadFileMaxBytes)}). NOTHING was returned. " +
                           "Use read_line with start/length to read it in sections, search_line / search_in_dir " +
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
    }
}
