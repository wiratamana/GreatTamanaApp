using System.Text.Json.Nodes;

namespace GTA.Tools
{
    internal static partial class ToolsIO
    {
        /// <summary>
        /// The one and only result text of a successful file/directory-modifying IO tool
        /// (write_file, append_to_file, edit_line, insert_line, remove_line, replace_in_file,
        /// create_dir, delete_file, delete_dir, copy_file, move_file, sort_lines,
        /// deduplicate_lines, zip_files, extract_zip). The tool never echoes the written content back.
        /// </summary>
        internal const string SuccessResult = "success";

        /// <summary>
        /// "success", optionally followed by a WARNING line when the tool did something the caller
        /// could not expect (e.g. edit_line auto-dedup removed a line). A null/empty note gives plain "success".
        /// </summary>
        internal static string SuccessWithNote(string? note)
            => string.IsNullOrEmpty(note) ? SuccessResult : SuccessResult + "\n" + note;

        private static string? ResolveLineIndex(JsonObject input, int lineCount, out int index)
        {
            index = 0;

            JsonNode? node = input["line_index"];
            if (node == null)
                return "Error: 'line_index' parameter is missing.";

            if (!ToolsIOHelpers.TryGetInt(node, out index))
                return "Error: 'line_index' must be a valid integer.";

            if (index < 0)
                return $"Error: 'line_index' must be >= 0, but got {index}.";

            if (index >= lineCount)
                return $"Error: 'line_index' ({index}) is out of range. " +
                       $"File has {lineCount} line(s), valid range is 0 – {lineCount - 1}.";

            return null;
        }
    }
}
