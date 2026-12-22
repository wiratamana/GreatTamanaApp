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
                         "one-per-line paths that are easy to feed into subsequent tool calls. " +
                         "If MORE THAN 30 files match, the list is NOT returned: you get a 'too many hits' warning, " +
                         "only the top-level folder names, and the file count per extension for each folder " +
                         "(e.g. '200 *.c'). Narrow the search and call again.")]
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
                if (results.Count > MaxListedFiles)
                {
                    AppendSummary(sb, results, root, pattern);
                    if (skippedDirs.Count > 0)
                        sb.AppendLine($"\nWARNING: {skippedDirs.Count} directory/directories " +
                                      "could not be accessed and were skipped.");
                    return sb.ToString();
                }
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

        /// <summary>If more files than this are found, only a summary is returned instead of the file list.</summary>
        private const int MaxListedFiles = 30;

        /// <summary>
        /// Summary mode for too many hits: warning, only top-level folder names (first folder below root),
        /// and the count per file extension inside each of those folders.
        /// </summary>
        private static void AppendSummary(StringBuilder sb, List<string> results, string root, string pattern)
        {
            const string RootBucket = "(files directly in root)";

            // top folder -> (extension -> count)
            var folders = new SortedDictionary<string, SortedDictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
            foreach (string f in results)
            {
                string rel = Path.GetRelativePath(root, f);
                int sep = rel.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
                string top = sep < 0 ? RootBucket : rel.Substring(0, sep);

                string ext = Path.GetExtension(rel);
                string extKey = string.IsNullOrEmpty(ext) ? "(no extension)" : "*" + ext.ToLowerInvariant();

                if (!folders.TryGetValue(top, out var exts))
                    folders[top] = exts = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                exts.TryGetValue(extKey, out int n);
                exts[extKey] = n + 1;
            }

            sb.AppendLine($"WARNING: Too many hits. Found {results.Count} file(s) matching '{pattern}' under '{root}' " +
                          $"(limit for a full list is {MaxListedFiles}). The file list is NOT shown.");
            sb.AppendLine("Please narrow the search: use a more specific 'pattern' (e.g. '*.c' or 'Sub/**/*.h'), " +
                          "or set 'path' to one of the folders below, or use 'max_depth'.");
            sb.AppendLine();
            sb.AppendLine("Top-level folders with hits (file count per extension):");
            foreach (var folder in folders)
            {
                int total = 0;
                foreach (int c in folder.Value.Values) total += c;
                sb.AppendLine();
                sb.AppendLine($"{folder.Key}  ({total} file(s))");
                foreach (var e in folder.Value)
                    sb.AppendLine($"  {e.Value} {e.Key}");
            }
        }
    }
}
