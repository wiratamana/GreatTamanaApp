using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace GTA.Tools
{
    internal static partial class ToolsIO
    {
        [ToolTag("directory")]
        [ToolInfo(
            name: "find_files",
            description: "Find files matching a glob pattern and return a flat sorted list of paths RELATIVE to 'path' " +
                         "(to save tokens; join with 'path' to get the absolute path). " +
                         "Like 'dir /s /b *.cs' or 'find . -name \"*.log\"'. " +
                         "Unlike browse_dir_recursive (visual tree) this returns clean, " +
                         "one-per-line paths that are easy to feed into subsequent tool calls.")]
        [Parameter(index: 0, name: "path",
            type: "string",
            description: "Full absolute Windows path of the root directory to search from.",
            required: true)]
        [Parameter(index: 1, name: "pattern",
            type: "string",
            description: "Glob pattern. Supports * ? [abc] [a-z] [!abc] {cs,md} ** and several patterns separated " +
                         "by ';'. A pattern without '/' matches the file NAME (e.g. '*.log', 'Test*.txt', " +
                         "'Tools.IO.[ACD]*.cs', '*.{cs,xaml}'); a pattern with '/' matches the path relative " +
                         "to 'path' (e.g. 'Src/**/*.cs'). Case-insensitive.",
            required: true)]
        [Parameter(index: 2, name: "recursive",
            type: "boolean",
            description: "If true (default), search all sub-directories as well.",
            required: false)]
        [Parameter(index: 3, name: "max_depth",
            type: "integer",
            description: "Maximum folder depth to traverse. 0 (default) means unlimited. " +
                         "Only meaningful when recursive=true.",
            required: false)]
        [Parameter(index: 4, name: "exclude_hidden_dirs",
            type: "boolean",
            description: "If true (default), skip every sub-folder whose name starts with a dot (e.g. '.git', '.vs', " +
                         "'.idea') and everything inside them. Set false to include them. " +
                         "The root 'path' itself is never skipped.",
            required: false)]
        public static object FindFiles(JsonObject input)
        {
            string? err = ToolsIOHelpers.ResolveExistingDir(input, "path", out string root);
            if (err != null) return err;

            string? pattern = input["pattern"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(pattern))
                return "Error: 'pattern' parameter is missing or empty.";

            bool recursive = ToolsIOHelpers.GetOptionalBool(input, "recursive", true);
            bool excludeHidden = ToolsIOHelpers.GetOptionalBool(input, "exclude_hidden_dirs", true);

            int maxDepth = 0;
            JsonNode? depthNode = input["max_depth"];
            if (depthNode != null)
            {
                if (!ToolsIOHelpers.TryGetInt(depthNode, out maxDepth))
                    return "Error: 'max_depth' must be a valid integer.";

                if (maxDepth < 0)
                    return $"Error: 'max_depth' must be >= 0, but got {maxDepth}.";
            }

            GlobFilter? glob = GlobFilter.TryParse(pattern, out string? globErr);
            if (glob == null) return "Error: " + globErr;

            try
            {
                var skippedDirs = new List<string>();
                int effectiveDepth = !recursive ? 1 : maxDepth;
                List<string> results = GlobFilter.EnumerateFiles(
                    root, glob, recursive: effectiveDepth != 1, effectiveDepth, excludeHidden, skippedDirs, out int scanned);

                if (results.Count == 0 && skippedDirs.Count == 0)
                    return $"No files matching '{pattern}' found under '{root}'" +
                           (recursive ? " (searched recursively" : " (top-level only") +
                           $"; understood as: {glob.Describe()}; {scanned} file(s) scanned). " +
                           GlobFilter.SupportedSyntax;

                var sb = new StringBuilder();
                if (results.Count > 0)
                {
                    sb.AppendLine($"Found {results.Count} file(s) matching '{pattern}' under '{root}' " +
                                  "(paths below are relative to that root):");
                    sb.AppendLine();
                    foreach (string f in results)
                        sb.AppendLine(Path.GetRelativePath(root, f));
                }
                else
                {
                    sb.AppendLine($"No files matching '{pattern}' found under '{root}'.");
                }

                if (skippedDirs.Count > 0)
                    sb.AppendLine($"\nWARNING: {skippedDirs.Count} directory/directories " +
                                  "could not be accessed and were skipped.");

                return sb.ToString();
            }
            catch (UnauthorizedAccessException) { return $"Error: Access denied while searching '{root}'."; }
            catch (IOException ex)              { return $"Error: IO error while searching '{root}': {ex.Message}"; }
            catch (Exception ex)                { return $"Error: Unexpected error while searching '{root}': {ex.Message}"; }
        }
    }
}
