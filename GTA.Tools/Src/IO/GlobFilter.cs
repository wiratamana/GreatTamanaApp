using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace GTA.Tools
{
    /// <summary>
    /// Own glob matcher for the file-filter parameters of the IO tools (search_in_dir, find_files,
    /// browse_dir_recursive). .NET's Directory.GetFiles only knows '*' and '?', but AI agents write
    /// real globs, so this class understands:
    ///   *          any characters inside one path segment
    ///   ?          one character
    ///   [abc] [a-z] [!abc] [^abc]   character class (and negated class)
    ///   {cs,md}    alternatives (also inside a name, e.g. Tools.IO.{Read,Write}*.cs)
    ///   **         any characters across folders ('**/' = zero or more folders)
    ///   several patterns separated by ';' '|' or ',' (outside of [] and {}) — a file matches if ANY matches
    /// A pattern WITHOUT '/' or '\' is matched against the file NAME only (like '*.cs').
    /// A pattern WITH '/' or '\' is matched against the path relative to the search root (like 'Src/**/*.cs').
    /// Matching is always case-insensitive (Windows).
    /// </summary>
    internal sealed class GlobFilter
    {
        /// <summary>Folder levels below which enumeration stops (protection against runaway recursion).</summary>
        private const int AbsoluteMaxDepth = 64;

        private sealed class Entry
        {
            public string Source = string.Empty;
            public bool   NameOnly;
            public Regex  Regex = null!;
        }

        private readonly List<Entry> _entries = new();

        /// <summary>The filter text as the caller wrote it.</summary>
        public string Spec { get; private set; } = "*";

        /// <summary>True for '*', '*.*' or an empty filter: every file matches.</summary>
        public bool MatchesAll { get; private set; }

        public static string SupportedSyntax =>
            "Supported glob syntax: * ? [abc] [a-z] [!abc] {cs,md} ** and several patterns separated by ';' " +
            "(e.g. 'Tools.IO.[ACD]*.cs', '*.{cs,xaml}', 'Src/**/*.cs', '*.cs;*.md'). Matching is case-insensitive.";

        /// <summary>Parse a filter. Returns null and sets <paramref name="error"/> when the syntax is invalid.</summary>
        public static GlobFilter? TryParse(string? spec, out string? error)
        {
            error = null;
            var filter = new GlobFilter();

            spec = spec?.Trim().Trim('"').Trim();
            if (string.IsNullOrEmpty(spec) || spec == "*" || spec == "*.*")
            {
                filter.MatchesAll = true;
                filter.Spec = string.IsNullOrEmpty(spec) ? "*" : spec;
                return filter;
            }

            filter.Spec = spec;

            foreach (string part in SplitTopLevel(spec))
            {
                string p = part.Trim().Replace('\\', '/');
                while (p.StartsWith("./", StringComparison.Ordinal)) p = p.Substring(2);
                p = p.TrimStart('/');
                if (p.Length == 0) continue;

                if (p == "*" || p == "*.*" || p == "**" || p == "**/*" || p == "**/*.*")
                {
                    filter.MatchesAll = true;
                    continue;
                }

                string? convErr = TryConvert(p, out string regexText);
                if (convErr != null)
                {
                    error = $"Invalid glob '{part.Trim()}': {convErr} {SupportedSyntax}";
                    return null;
                }

                Regex rx;
                try
                {
                    rx = new Regex("^" + regexText + "$",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
                }
                catch (ArgumentException ex)
                {
                    error = $"Invalid glob '{part.Trim()}': {ex.Message} {SupportedSyntax}";
                    return null;
                }

                filter._entries.Add(new Entry { Source = p, NameOnly = p.IndexOf('/') < 0, Regex = rx });
            }

            if (filter._entries.Count == 0 && !filter.MatchesAll)
                filter.MatchesAll = true;   // only separators / blanks were given

            return filter;
        }

        /// <summary>Does the file match? <paramref name="relativePath"/> is relative to the search root.</summary>
        public bool IsMatch(string relativePath)
        {
            if (MatchesAll) return true;

            string rel  = relativePath.Replace('\\', '/');
            int    last = rel.LastIndexOf('/');
            string name = last >= 0 ? rel.Substring(last + 1) : rel;

            foreach (Entry e in _entries)
            {
                try
                {
                    if (e.Regex.IsMatch(e.NameOnly ? name : rel)) return true;
                }
                catch (RegexMatchTimeoutException) { /* treat as no match */ }
            }
            return false;
        }

        /// <summary>Short text for "no match" messages: how the filter was understood.</summary>
        public string Describe()
        {
            if (MatchesAll && _entries.Count == 0) return "all files";

            var parts = new List<string>();
            foreach (Entry e in _entries)
                parts.Add($"{(e.NameOnly ? "file name" : "relative path")} '{e.Source}'");
            if (MatchesAll) parts.Add("all files");
            return string.Join(" OR ", parts);
        }

        /// <summary>
        /// Collect all files under <paramref name="root"/> that match <paramref name="filter"/>.
        /// <paramref name="maxDepth"/>: 0 = unlimited, 1 = root only, 2 = root + one sub level, ...
        /// <paramref name="excludeDotDirs"/>: skip every sub-folder whose name starts with '.' (e.g. ".git").
        /// The root folder itself is never skipped.
        /// Folders that cannot be read are added to <paramref name="skippedDirs"/> (never throws for them).
        /// <paramref name="scanned"/> = how many files were looked at in total (matching or not).
        /// </summary>
        public static List<string> EnumerateFiles(
            string root, GlobFilter filter, bool recursive, int maxDepth, bool excludeDotDirs,
            List<string> skippedDirs, out int scanned)
        {
            var results = new List<string>();
            int count   = 0;
            Walk(root, root, filter, recursive, maxDepth, 1, excludeDotDirs, results, skippedDirs, ref count);
            scanned = count;
            results.Sort(StringComparer.OrdinalIgnoreCase);
            return results;
        }

        private static void Walk(
            string root, string dir, GlobFilter filter, bool recursive, int maxDepth, int depth, bool excludeDotDirs,
            List<string> results, List<string> skipped, ref int scanned)
        {
            string[] files;
            try { files = Directory.GetFiles(dir); }
            catch (UnauthorizedAccessException) { skipped.Add(dir); return; }
            catch (IOException)                 { skipped.Add(dir); return; }

            foreach (string f in files)
            {
                scanned++;
                if (filter.MatchesAll || filter.IsMatch(Path.GetRelativePath(root, f)))
                    results.Add(f);
            }

            if (!recursive) return;
            if (maxDepth > 0 && depth >= maxDepth) return;
            if (depth >= AbsoluteMaxDepth) return;

            string[] subDirs;
            try { subDirs = Directory.GetDirectories(dir); }
            catch (UnauthorizedAccessException) { skipped.Add(dir); return; }
            catch (IOException)                 { skipped.Add(dir); return; }

            foreach (string sub in subDirs)
            {
                // Dot folders (.git, .vs, .idea ...) are skipped completely when requested.
                if (excludeDotDirs && IsDotDir(sub)) continue;

                try
                {
                    // Junctions / symlinks can loop forever — do not follow them.
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch { skipped.Add(sub); continue; }

                Walk(root, sub, filter, recursive, maxDepth, depth + 1, excludeDotDirs, results, skipped, ref scanned);
            }
        }

        /// <summary>True when the last segment of the folder path starts with '.' (e.g. ".git").</summary>
        internal static bool IsDotDir(string dirPath)
            => Path.GetFileName(dirPath.TrimEnd('\\', '/')).StartsWith('.');

        // ── Parsing helpers ─────────────────────────────────────────────────────

        /// <summary>Split on ';' '|' ',' that are not inside [] or {}.</summary>
        private static List<string> SplitTopLevel(string spec)
        {
            var parts = new List<string>();
            var cur   = new StringBuilder();
            int brace = 0;
            bool inClass = false;

            foreach (char c in spec)
            {
                if (inClass)
                {
                    cur.Append(c);
                    if (c == ']') inClass = false;
                    continue;
                }

                if (c == '[') { inClass = true; cur.Append(c); continue; }
                if (c == '{') { brace++; cur.Append(c); continue; }
                if (c == '}') { if (brace > 0) brace--; cur.Append(c); continue; }

                if (brace == 0 && (c == ';' || c == '|' || c == ','))
                {
                    parts.Add(cur.ToString());
                    cur.Clear();
                    continue;
                }
                cur.Append(c);
            }
            parts.Add(cur.ToString());
            return parts;
        }

        /// <summary>Glob (with '/' separators only) → regex text. Returns an error text or null.</summary>
        private static string? TryConvert(string glob, out string regex)
        {
            var sb    = new StringBuilder();
            int brace = 0;
            regex = string.Empty;

            for (int i = 0; i < glob.Length; i++)
            {
                char c = glob[i];
                switch (c)
                {
                    case '*':
                        if (i + 1 < glob.Length && glob[i + 1] == '*')
                        {
                            i++;
                            if (i + 1 < glob.Length && glob[i + 1] == '/')
                            {
                                i++;
                                sb.Append("(?:.*/)?");     // '**/' = zero or more folders
                            }
                            else
                            {
                                sb.Append(".*");
                            }
                        }
                        else
                        {
                            sb.Append("[^/]*");
                        }
                        break;

                    case '?':
                        sb.Append("[^/]");
                        break;

                    case '[':
                    {
                        // A ']' right after '[' or '[!' is a literal member, so the closing ']' is searched after it.
                        int from = i + 1;
                        if (from < glob.Length && (glob[from] == '!' || glob[from] == '^')) from++;
                        if (from < glob.Length && glob[from] == ']') from++;
                        int close = from < glob.Length ? glob.IndexOf(']', from) : -1;
                        if (close < 0) return $"unclosed '[' at position {i}.";

                        string body = glob.Substring(i + 1, close - i - 1);
                        bool negate = body.StartsWith("!", StringComparison.Ordinal) ||
                                      body.StartsWith("^", StringComparison.Ordinal);
                        if (negate) body = body.Substring(1);
                        if (body.Length == 0) return $"empty character class '[]' at position {i}.";

                        sb.Append('[');
                        if (negate) sb.Append('^');
                        foreach (char b in body)
                        {
                            if (b == '\\' || b == '[' || b == '^' || b == ']') sb.Append('\\');
                            sb.Append(b);
                        }
                        // negated classes must not cross a folder separator
                        if (negate) sb.Append('/');
                        sb.Append(']');
                        i = close;
                        break;
                    }

                    case '{':
                        brace++;
                        sb.Append("(?:");
                        break;

                    case '}':
                        if (brace == 0) { sb.Append(Regex.Escape("}")); break; }
                        brace--;
                        sb.Append(')');
                        break;

                    case ',':
                        sb.Append(brace > 0 ? "|" : ",");
                        break;

                    default:
                        sb.Append(Regex.Escape(c.ToString()));
                        break;
                }
            }

            if (brace > 0) return "unclosed '{'.";

            regex = sb.ToString();
            return null;
        }
    }
}
