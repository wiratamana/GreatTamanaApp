using System;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace GTA.Tools
{
    internal static partial class ToolsIO
    {
        [ToolTag("essential", "bootstrap")]
        [ToolInfo(
            name: "browse_dir",
            description: "List files and folders inside a directory, similar to the Linux 'ls' command. " +
                         "Compact output: a '- folder:' section then a '- file:' section, one name per line (A–Z, empty sections omitted). " +
                         "Pass details=true to also append file size and last-write timestamp after each file name.")]
        [Parameter(index: 0, name: "path",
            type: "string",
            description: "Full absolute Windows path of the directory to browse (e.g. C:\\project\\src).",
            required: true)]
        [Parameter(index: 1, name: "details",
            type: "boolean",
            description: "If true, each file entry also shows its size and last-write date. Defaults to false.",
            required: false)]
        public static object BrowseDir(JsonObject input)
        {
            string? err = ToolsIOHelpers.ResolveDir(input, out string path);
            if (err != null) return err;

            bool details = ToolsIOHelpers.GetOptionalBool(input, "details", false);

            try
            {
                string[] dirs  = Directory.GetDirectories(path);
                string[] files = Directory.GetFiles(path);

                Array.Sort(dirs,  StringComparer.OrdinalIgnoreCase);
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);

                if (dirs.Length == 0 && files.Length == 0)
                    return $"Directory is empty: {path}";

                var sb = new StringBuilder();

                if (dirs.Length > 0)
                {
                    sb.Append("- folder:");
                    foreach (string dir in dirs)
                        sb.Append('\n').Append(Path.GetFileName(dir));
                }

                if (files.Length > 0)
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append("- file:");
                    foreach (string file in files)
                    {
                        sb.Append('\n').Append(Path.GetFileName(file));
                        if (details)
                        {
                            var fi = new FileInfo(file);
                            sb.Append(' ').Append(ToolsIOHelpers.FormatBytes(fi.Length))
                              .Append(' ').Append(fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm"));
                        }
                    }
                }

                return sb.ToString();
            }
            catch (UnauthorizedAccessException)  { return $"Error: Access denied — cannot list '{path}'."; }
            catch (IOException ex)               { return $"Error: IO error while listing '{path}': {ex.Message}"; }
            catch (Exception ex)                 { return $"Error: Unexpected error while listing '{path}': {ex.Message}"; }
        }
    }
}
