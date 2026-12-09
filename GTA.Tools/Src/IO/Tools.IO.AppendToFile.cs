using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace GTA.Tools
{
    internal static partial class ToolsIO
    {
        [ToolTag("essential")]
        [FileMutating]
        [ToolInfo(
            name: "append_to_file",
            description: "Append text to the end of a file without overwriting it. " +
                         "Creates the file (and any missing parent directories) if it does not exist. " +
                         "When 'newline' is true (default) and the file is non-empty, a newline is " +
                         "inserted before the content so it starts on its own line. " +
                         "On success the result is only the string \"success\" — the appended content is NOT echoed " +
                         "back. Use read_line if you need to see the result.")]
        [Parameter(index: 0, name: "path",
            type: "string",
            description: "Full absolute Windows path of the file to append to.",
            required: true)]
        [Parameter(index: 1, name: "content",
            type: "string",
            description: "Text to append to the file (UTF-8).",
            required: true)]
        [Parameter(index: 2, name: "newline",
            type: "boolean",
            description: "If true (default), a newline is prepended when the file already has content, " +
                         "ensuring the appended text begins on a fresh line.",
            required: false)]
        public static object AppendToFile(JsonObject input)
        {
            string? rawPath = input["path"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(rawPath))
                return "Error: 'path' parameter is missing or empty.";

            string path = ToolsIOHelpers.CleanPath(rawPath);

            if (Directory.Exists(path))
                return $"Error: '{path}' is a directory, not a file.";

            string? content = input["content"]?.GetValue<string>();
            if (content == null)
                return "Error: 'content' parameter is missing.";

            bool newline = ToolsIOHelpers.GetOptionalBool(input, "newline", true);

            try
            {
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None);
                using var sw = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                if (newline && fs.Position > 0)
                {
                    sw.Write('\n');
                    sw.Flush();
                }

                sw.Write(GTA.Tools.Impl.IO.FileIoUtils.NormalizeToLf(content));
                sw.Flush();

                return SuccessResult;
            }
            catch (UnauthorizedAccessException) { return $"Error: Access denied — cannot write to '{path}'."; }
            catch (IOException ex)              { return $"Error: IO error while appending to '{path}': {ex.Message}"; }
            catch (Exception ex)                { return $"Error: Unexpected error while appending to '{path}': {ex.Message}"; }
        }
    }
}
