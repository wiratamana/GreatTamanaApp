using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using System.Runtime.InteropServices;
using GTA.Core;
#if !CO_WORKER_USE
using GTA.Tools.Impl.External;
#endif
using GTA.Tools.Impl.Common;

namespace GTA.Tools
{
    internal static class ToolsExternal
    {
#if !CO_WORKER_USE // run_shell section: removed in the co-worker build
        private const int RunShellMaxTokens = 200_000;
        // ── run_shell ─────────────────────────────────────────────────────────────

        [RecordToLog]
        [ToolTag("external", "shell")]
        [ToolInfo(
            name: "run_shell",
            description: "Execute a Windows cmd.exe command on the local machine and return its output. " +
                         "Use Windows cmd syntax (e.g. dir, mkdir, copy, del, type, echo). " +
                         "This is NOT Linux bash — do not use Linux commands. In particular, this " +
                         "machine's cmd.exe has NO 'tail'/'head'/'grep'/'less'/'wc'/'sed'/'awk' etc. " +
                         "available — piping into 'tail' (e.g. \"... | tail -n 60\") FAILS with cmd's own " +
                         "\"'tail' is not recognized as an internal or external command...\" error, which " +
                         "means the command you piped into doesn't exist here. To limit/filter output " +
                         "instead, use 'findstr' (substring search) or PowerShell, e.g. " +
                         "powershell -NoProfile -Command \"Get-Content 'file.txt' -Encoding UTF8 -Tail 60\" for the last N lines. " +
                         "A chain such as \"a && b && c\" (or a & b) prints the output of ALL its commands. " +
                         "TEXT ENCODING (avoid mojibake): every command runs with the console code page UTF-8 (chcp 65001), so " +
                         "native programs (dotnet, msbuild, findstr, ...) write UTF-8 — also into files you create with \"> file\". " +
                         "Windows PowerShell 5.1 reads files as ANSI/Shift-JIS by default, so Get-Content / Select-String / " +
                         "Import-Csv on such a file give GARBLED text like 繧ｨ繝ｩ繝ｼ. ALWAYS add -Encoding UTF8 there " +
                         "(Get-Content f.txt -Encoding UTF8; Select-String -Path f.txt -Pattern x -Encoding UTF8), or use " +
                         "'type' / 'findstr' in cmd, or the read_file / search_line tools. If the result carries a MOJIBAKE " +
                         "warning, the cause is this encoding mismatch, not a tool malfunction. " +
                         "NETWORK: every command gets the corporate proxy injected by default via " +
                         "HTTP_PROXY/HTTPS_PROXY environment variables. TLS certificate verification stays ON. " +
                         "'scoop' commands (scoop install ...) are supported too: Scoop ignores those variables, so a " +
                         "temporary copy of the Scoop config with the proxy is used for that one command (your real " +
                         "Scoop config is not changed). " +
                         "KNOWN LIMITATION: some external tools (e.g. pip, curl) have no " +
                         "way to be told to trust this proxy's TLS-inspection (MITM) certificate and MAY " +
                         "fail with a TLS/SSL error — this is a known, accepted risk, not a tool " +
                         "malfunction. OUTPUT SIZE GUARD: if the combined result is estimated (approximate " +
                         "LLM tokens) to exceed 200,000 tokens, NO output is returned at all, only a short " +
                         "warning that it was too large — run the command again with less output. " +
                         "This only happens for genuinely huge output " +
                         "(verbose builds, big dumps, etc.), never a tool malfunction. " +
                         "OUTPUT FOLDING: 3 or more identical consecutive output lines are folded into one line " +
                         "ending with ' [xN]' (N = how many times it was printed). " +
                         "FORBIDDEN POWERSHELL OPTIONS (hard-blocked by this tool — the command is NOT run and an " +
                         "error comes back): (1) -EncodedCommand / -enc / -ec / -e, (2) -WindowStyle Hidden, " +
                         "(3) -ExecutionPolicy Bypass / Unrestricted (also Set-ExecutionPolicy Bypass). The company " +
                         "endpoint security (Symantec SONAR) treats these as malware behavior and will block this " +
                         "whole app from starting processes. They are never needed: this tool already runs with no " +
                         "visible window; for a long script, write it to a .ps1 file with write_file and run " +
                         "powershell -NoProfile -File \"path.ps1\" (or powershell -NoProfile -Command \"...\"); to " +
                         "start a long-running app in the background use run_app_background. If a .ps1 file fails " +
                         "with 'running scripts is disabled', do NOT retry with Bypass — tell the user to run once: " +
                         "Set-ExecutionPolicy -Scope CurrentUser RemoteSigned. The same options inside a .ps1/.bat/" +
                         ".cmd file that the command runs are blocked too. ALSO HARD-BLOCKED: PowerShell web " +
                         "requests — Invoke-RestMethod (irm), Invoke-WebRequest (iwr) and Net.WebClient. For HTTP " +
                         "calls to the local GreatTamanaEngine/editor server (127.0.0.1) use the http_request " +
                         "tool; for other scripting (JSON parsing, math, anything with HTTP) use Python — write a " +
                         ".py file with write_file and run python \"file.py\", or use the inline_python tool. " +
                         "(Load http_request / inline_python with load_tools first.) Loopback traffic is never " +
                         "sent through the corporate proxy (NO_PROXY is set for 127.0.0.1/localhost).")]
        [Parameter(index: 0, name: "command",
            type: "string",
            description: "The Windows cmd.exe command string to execute (e.g. \"dir C:\\temp\").",
            required: true)]
        [Parameter(index: 1, name: "timeout_seconds",
            type: "integer",
            description: "Optional. Max seconds to wait before force-killing the command (and its " +
                         "entire child-process tree). Defaults to 300 (5 minutes). Use a larger value " +
                         "for long builds/compiles.",
            required: false)]
        public static object RunShell(JsonObject input)
        {
            string cmd = input["command"]!.GetValue<string>();
            int timeoutSeconds = ParseOptionalInt(input["timeout_seconds"], 300);

            // Hard wall (see FindForbiddenPowerShellUsage): refuse commands that use the
            // PowerShell flags endpoint-security tools treat as malware behavior.
            string? blocked = FindForbiddenPowerShellUsage(cmd);
            if (blocked != null)
                return blocked;

            return RunShellCore(cmd, timeoutSeconds);
        }

        private const RegexOptions RxOpts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        // "powershell ..." / "pwsh ..." and the rest of that command segment (up to & or |).
        private static readonly Regex PsHostRegex = new(
            @"(?<![\w-])(?:powershell|pwsh)(?:\.exe)?['""]?(?<rest>[^&|\r\n]*)", RxOpts);

        private static readonly Regex ArgTokenRegex = new(@"""[^""]*""|'[^']*'|\S+", RxOpts);

        // A quoted flag such as '-EncodedCommand' (used inside Start-Process -ArgumentList).
        private static readonly Regex QuotedFlagRegex = new(@"['""](?<flag>[-/][A-Za-z]+)['""]", RxOpts);

        // "-Name value" pairs, e.g. -WindowStyle Hidden, -ExecutionPolicy Bypass, '-w','hidden'.
        private static readonly Regex OptionValueRegex = new(
            @"(?<!\w)[-/](?<name>[A-Za-z]+)['""]?[\s:=,]+['""]*(?<val>[A-Za-z]+)", RxOpts);

        private static readonly Regex SetPolicyBypassRegex = new(
            @"Set-ExecutionPolicy\b[^&|\r\n]*?\b(?:bypass|unrestricted)\b", RxOpts);

        private static readonly Regex ScriptPathRegex = new(
            @"(?:[A-Za-z]:|%[A-Za-z_]+%)[\\/][^\s""'|&<>]*\.(?:ps1|bat|cmd)\b", RxOpts);

        // PowerShell web requests and WebClient. irm/iwr are the short aliases; the lookarounds
        // keep them from matching inside words, file names (irm.txt) or paths.
        private static readonly Regex NetworkBanRegex = new(
            @"(?<![\w\-./\\])(?:Invoke-RestMethod|Invoke-WebRequest|irm|iwr)(?![\w\-.])|\bNet\.WebClient\b", RxOpts);

        private static bool IsPrefixOf(string name, string full, int minLen) =>
            name.Length >= minLen && name.Length <= full.Length &&
            full.StartsWith(name, StringComparison.OrdinalIgnoreCase);

        // -EncodedCommand accepts -e, -ec and any prefix of the full name.
        private static bool IsEncodedFlag(string name) =>
            name.Equals("ec", StringComparison.OrdinalIgnoreCase) ||
            (name.Length > 0 && char.ToLowerInvariant(name[0]) == 'e' &&
             IsPrefixOf(name, "encodedcommand", 1));

        private static string? FindForbiddenPowerShellUsage(string cmd)
        {
            string? hit = CheckPowerShellText(cmd, null);
            if (hit != null) return hit;

            // Also look inside script files the command runs (e.g. powershell -File x.ps1).
            foreach (Match m in ScriptPathRegex.Matches(cmd))
            {
                try
                {
                    string path = Environment.ExpandEnvironmentVariables(m.Value);
                    var fi = new FileInfo(path);
                    if (!fi.Exists || fi.Length > 1_000_000) continue;
                    hit = CheckPowerShellText(File.ReadAllText(path), path);
                    if (hit != null) return hit;
                }
                catch { /* unreadable file: let it run, the guard is best effort */ }
            }
            return null;
        }

        internal static string? CheckPowerShellText(string text, string? scriptPath, string toolName = "run_shell")
        {
            var reasons = new List<string>();
            bool bypass = false;

            // 1) Host options of every powershell/pwsh call: -EncodedCommand.
            foreach (Match m in PsHostRegex.Matches(text))
            {
                var tokens = ArgTokenRegex.Matches(m.Groups["rest"].Value);
                for (int i = 0; i < tokens.Count; i++)
                {
                    string t = tokens[i].Value.Trim('"', '\'');
                    if (t.Length < 2 || (t[0] != '-' && t[0] != '/')) break;

                    string name = t.Substring(1);
                    int colon = name.IndexOf(':');
                    if (colon >= 0) name = name.Substring(0, colon);

                    if (IsEncodedFlag(name))
                    {
                        reasons.Add("-EncodedCommand (any form: -e, -ec, -enc ...)");
                        break;
                    }
                    // Everything after -Command / -File belongs to the script, not the host.
                    if (IsPrefixOf(name, "command", 1) || IsPrefixOf(name, "file", 1)) break;

                    bool isSwitch = name.StartsWith("no", StringComparison.OrdinalIgnoreCase) ||
                                    name.Equals("sta", StringComparison.OrdinalIgnoreCase) ||
                                    name.Equals("mta", StringComparison.OrdinalIgnoreCase);
                    if (!isSwitch && colon < 0) i++; // option with a separate value
                }
            }

            if (PsHostRegex.IsMatch(text))
            {
                foreach (Match m in QuotedFlagRegex.Matches(text))
                {
                    if (IsEncodedFlag(m.Groups["flag"].Value.Substring(1)))
                        reasons.Add("-EncodedCommand (passed as a quoted argument)");
                }
            }

            // 3) -WindowStyle Hidden and -ExecutionPolicy Bypass/Unrestricted.
            foreach (Match m in OptionValueRegex.Matches(text))
            {
                string name = m.Groups["name"].Value;
                string val  = m.Groups["val"].Value;

                if (IsPrefixOf(name, "windowstyle", 1) &&
                    val.Equals("hidden", StringComparison.OrdinalIgnoreCase))
                    reasons.Add("-WindowStyle Hidden");

                if ((IsPrefixOf(name, "executionpolicy", 2) || name.Equals("ep", StringComparison.OrdinalIgnoreCase)) &&
                    (val.Equals("bypass", StringComparison.OrdinalIgnoreCase) ||
                     val.Equals("unrestricted", StringComparison.OrdinalIgnoreCase)))
                    bypass = true;
            }
            if (SetPolicyBypassRegex.IsMatch(text)) bypass = true;

            // 4) PowerShell web requests / WebClient (see NetworkBanRegex).
            var netHits = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in NetworkBanRegex.Matches(text))
                netHits.Add(m.Value);

            if (reasons.Count == 0 && !bypass && netHits.Count == 0) return null;

            var sb = new StringBuilder();
            sb.AppendLine($"Error: {toolName} BLOCKED this command (it was NOT run). " +
                          "Endpoint security (e.g. Symantec SONAR) treats these PowerShell patterns as malware behavior, " +
                          "and this tool refuses them on purpose.");
            if (scriptPath != null)
                sb.AppendLine($"Found inside the script file: {scriptPath} - edit that file to remove it.");

            foreach (string r in new HashSet<string>(reasons))
            {
                sb.AppendLine($"- Forbidden: {r}");
                if (r.StartsWith("-EncodedCommand", StringComparison.Ordinal))
                    sb.AppendLine("  Instead: write the script to a .ps1 file (write_file) and run " +
                                  "powershell -NoProfile -File \"path.ps1\", or use powershell -NoProfile -Command \"...\".");
                else
                    sb.AppendLine("  Instead: remove it. run_shell already runs with no visible window. To start a " +
                                  "long-running app in the background, use run_app_background.");
            }

            if (netHits.Count > 0)
            {
                sb.AppendLine($"- Forbidden: {string.Join(", ", netHits)} (PowerShell web requests / WebClient).");
                sb.AppendLine("  Instead: to call the local GreatTamanaEngine / editor HTTP server (127.0.0.1), use the " +
                              "http_request tool (load it first: load_tools(tool_names: \"http_request\")). For any other " +
                              "job that needs HTTP or JSON parsing, write a Python script (write_file, then " +
                              "python \"file.py\") or use the inline_python tool (load_tools(tool_names: \"inline_python\")).");
            }

            if (bypass)
            {
                var (policy, source) = GetEffectiveScriptPolicy();
                bool allowsLocal = policy.StartsWith("RemoteSigned", StringComparison.OrdinalIgnoreCase) ||
                                   policy.StartsWith("Unrestricted", StringComparison.OrdinalIgnoreCase) ||
                                   policy.StartsWith("Bypass", StringComparison.OrdinalIgnoreCase);
                bool fromGroupPolicy = source.Contains("group policy", StringComparison.OrdinalIgnoreCase);

                sb.AppendLine("- Forbidden: -ExecutionPolicy Bypass / Unrestricted (also via Set-ExecutionPolicy).");
                sb.AppendLine($"  Windows PowerShell effective policy: {policy} (source: {source}).");
                if (allowsLocal)
                    sb.AppendLine("  Instead: just remove the flag. Local .ps1 files already run under this policy.");
                else if (fromGroupPolicy)
                    sb.AppendLine("  The policy is set by company group policy, so -ExecutionPolicy Bypass would not " +
                                  "work anyway. Do NOT retry with it. Use powershell -Command \"...\", cmd, or python " +
                                  "instead of a .ps1 file, or ask IT.");
                else
                    sb.AppendLine("  This policy blocks .ps1 files. Do NOT retry with Bypass. Ask the user to run this once " +
                                  "in a normal PowerShell window: Set-ExecutionPolicy -Scope CurrentUser RemoteSigned. " +
                                  "Until then use powershell -Command \"...\", cmd, or python instead of a .ps1 file.");
            }
            return sb.ToString().TrimEnd();
        }

        // Effective Windows PowerShell policy, in PowerShell's own precedence order:
        // MachinePolicy, UserPolicy, CurrentUser, LocalMachine. Unset = Restricted (client default).
        private static (string Policy, string Source) GetEffectiveScriptPolicy()
        {
            try
            {
                const string gpoKey = @"SOFTWARE\Policies\Microsoft\Windows\PowerShell";
                const string shellKey = @"SOFTWARE\Microsoft\PowerShell\1\ShellIds\Microsoft.PowerShell";

                using (var mk = Registry.LocalMachine.OpenSubKey(gpoKey))
                {
                    if (mk?.GetValue("EnableScripts") is int en)
                    {
                        if (en == 0) return ("Restricted (scripts disabled)", "MachinePolicy (group policy)");
                        if (mk.GetValue("ExecutionPolicy") is string p && p.Length > 0)
                            return (p, "MachinePolicy (group policy)");
                    }
                }
                using (var uk = Registry.CurrentUser.OpenSubKey(gpoKey))
                {
                    if (uk?.GetValue("EnableScripts") is int en)
                    {
                        if (en == 0) return ("Restricted (scripts disabled)", "UserPolicy (group policy)");
                        if (uk.GetValue("ExecutionPolicy") is string p && p.Length > 0)
                            return (p, "UserPolicy (group policy)");
                    }
                }
                using (var cu = Registry.CurrentUser.OpenSubKey(shellKey))
                {
                    if (cu?.GetValue("ExecutionPolicy") is string p && p.Length > 0)
                        return (p, "CurrentUser");
                }
                using (var lm = Registry.LocalMachine.OpenSubKey(shellKey))
                {
                    if (lm?.GetValue("ExecutionPolicy") is string p && p.Length > 0)
                        return (p, "LocalMachine");
                }
            }
            catch { /* fall through to the default */ }

            return ("Restricted", "default, no policy set");
        }

        // Proxy: handled INSIDE ExternalProcessUtils.RunCmdCaptured (via ProxyBridge.ApplyToStartInfo, the one
        // global method). Nothing to pass here. Do NOT add a private proxy helper in this file again.
        private static string RunShellCore(string cmd, int timeoutSeconds)
        {
            // Shared runner (also used by gcc / cmake): live output, timeout kill, encoding, proxy.
            CapturedCmdResult r = ExternalProcessUtils.RunCmdCaptured(
                cmd, "run_shell", null, (long)timeoutSeconds * 1000,
                null, ToolRegistry.ReportProgress);

            string timeoutNote = "";
            if (r.Cancelled)
            {
                timeoutNote = ExternalProcessUtils.StoppedByUserNote("run_shell command");
            }
            else if (!r.Exited)
            {
                timeoutNote =
                    $"\n\n⚠ TIMEOUT: command did not finish within {timeoutSeconds}s and was " +
                    "force-killed (including any child/grandchild processes). Output below is " +
                    "whatever was captured before the kill. Pass a larger 'timeout_seconds' if " +
                    "this command is just slow (e.g. a big build), not stuck.";
            }

            // Fold runs of identical consecutive lines ("line [x5]") to save tokens.
            string stdout = FoldRepeatedLines(r.Stdout);
            string stderr = FoldRepeatedLines(r.Stderr);
            string result = string.IsNullOrWhiteSpace(stderr)
                ? stdout
                : $"STDOUT:\n{stdout}\nSTDERR:\n{stderr}";

            // Non-zero exit code is appended and logged: empty output alone cannot show a killed/blocked command.
            string exitNote = "";
            if (r.Exited && r.ExitCode != 0)
            {
                exitNote = ExternalProcessUtils.FormatExitNote(r.ExitCode);
                GTA.Core.SessionFileLogger.Log("TOOL_CALL",
                    $"run_shell exit code {r.ExitCode} (0x{r.ExitCode:X8}), output {result.Length} chars");
            }

            return ApplyOutputTokenBudget(result + exitNote + timeoutNote + (MojibakeHint(result) ?? ""));
        }

        // UTF-8 text decoded as Shift-JIS (what Windows PowerShell 5.1 does with "Get-Content utf8file.txt") turns every
        // hiragana / katakana into a pair that starts with one of these rare kanji. Real Japanese text almost never has them.
        private static readonly Regex Utf8AsSjisMojibakeRegex = new("[繧縺繝]", RegexOptions.CultureInvariant);

        /// <summary>A warning for the model when the output looks like UTF-8 read as Shift-JIS (null when it looks fine).</summary>
        internal static string? MojibakeHint(string text)
        {
            if (string.IsNullOrEmpty(text) || Utf8AsSjisMojibakeRegex.Matches(text).Count < 3) return null;
            return "\n\n⚠ MOJIBAKE: the text above looks like UTF-8 that was decoded as Shift-JIS (garbled kana such as 繧ｨ繝ｩ繝ｼ). " +
                   "This is NOT a tool malfunction. This tool runs commands with the UTF-8 console code page (chcp 65001), so files " +
                   "written by programs (for example \"dotnet build > file.txt\") are UTF-8, but Windows PowerShell 5.1 reads files " +
                   "as ANSI/Shift-JIS unless told otherwise, and the damage is already done when it prints (it can not be repaired " +
                   "afterwards). Run it again with -Encoding UTF8 (Get-Content file.txt -Encoding UTF8; " +
                   "Select-String -Path file.txt -Pattern x -Encoding UTF8), or read the file with 'type file.txt', 'findstr', " +
                   "or the read_file / search_line tools.";
        }

        /// <summary>
        /// Saves tokens: folds a run of 3 or more IDENTICAL consecutive lines into the first line plus " [xN]".
        /// Only consecutive lines are folded (never reordered), so the order of the output stays the same.
        /// Runs of 1 or 2 lines are left alone (folding them saves nothing).
        /// </summary>
        internal static string FoldRepeatedLines(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('\n') < 0) return text;

            const int MIN_RUN = 3;
            string[] lines = text.Split('\n');
            var sb = new StringBuilder(text.Length);
            bool folded = false;

            int i = 0;
            while (i < lines.Length)
            {
                string cur = lines[i].TrimEnd('\r');
                int j = i + 1;
                // Empty lines are never folded (they are layout, not noise).
                if (cur.Length > 0)
                    while (j < lines.Length && lines[j].TrimEnd('\r') == cur) j++;

                int run = j - i;
                if (run >= MIN_RUN)
                {
                    sb.Append(cur).Append(" [x").Append(run).Append(']');
                    if (lines[j - 1].EndsWith('\r')) sb.Append('\r');
                    folded = true;
                    if (j < lines.Length) sb.Append('\n');
                    i = j;
                }
                else
                {
                    sb.Append(lines[i]);
                    if (i < lines.Length - 1) sb.Append('\n');
                    i++;
                }
            }

            return folded ? sb.ToString() : text;
        }

        internal static string ApplyOutputTokenBudget(string fullResult)
        {
            int estimatedTokens = ToolsCommonPipe.EstimateTokenCount(fullResult);
            if (estimatedTokens <= RunShellMaxTokens)
                return fullResult;

            // Too big: return NOTHING of the output (no head/tail cut), only a short warning.
            return $"⚠ OUTPUT TOO LARGE: about {estimatedTokens:N0} tokens, over the {RunShellMaxTokens:N0}-token limit " +
                   "for one run_shell response. NO output is returned. Run the command again with less output " +
                   "(filter with findstr / Select-String, limit with -First / -Tail, or redirect to a file and read part of it).";
        }

        private static int ParseOptionalInt(JsonNode? node, int defaultValue)
        {
            if (node == null) return defaultValue;

            try
            {
                return node.GetValue<int>();
            }
            catch (Exception)
            {
                string? asString = node.GetValue<object>()?.ToString() ?? node.ToString();
                if (int.TryParse(asString, out int parsed))
                    return parsed;
                return defaultValue;
            }
        }
#endif // !CO_WORKER_USE (run_shell section)

        // ── load_image ────────────────────────────────────────────────────────────

        [ToolTag("external", "image", "bootstrap")]
        [ToolInfo(
            name: "load_image",
            description: "Load an image file from the local Windows filesystem as base64 " +
                         "and return it DIRECTLY as a real, viewable image content block " +
                         "so the AI can see and describe its actual pixels (never just a " +
                         "file path or placeholder — this tool's result is exempt from the " +
                         "evidence-store path-redaction applied to bulk image tools). " +
                         "ONLY supports these image formats: PNG, JPG/JPEG, GIF, WEBP. " +
                         "Do NOT call this on any other file type (e.g. .xml, .pdf, .docx, .txt, " +
                         ".json, .svg) — it cannot render them; if called anyway, it returns a " +
                         "plain error string saying the format is unsupported instead of an image. " +
                         "Big images are scaled down automatically (long side max 1568 px, file max ~3.5 MB), " +
                         "because the model API rejects bigger images. The file on disk is not changed. " +
                         "A note tells you the scale factor.")]
        [Parameter(index: 0, name: "path",
            type: "string",
            description: "Full absolute Windows path to the image file (e.g. C:\\screenshots\\ui.png). " +
                         "Must be PNG, JPG/JPEG, GIF, or WEBP — no other file types are supported.",
            required: true)]
        public static object LoadImage(JsonObject input)
        {
            string path = input["path"]!.GetValue<string>().Trim().Trim('"');

            if (!File.Exists(path))
            {
                if (Directory.Exists(path))
                    return $"Error: '{path}' is a directory, not an image file.";
                return $"Error: Image file not found at '{path}'.";
            }

            // Do not even read a monster file into memory (a 100+ MB image can not be shown to the model anyway).
            try
            {
                long fileLength = new FileInfo(path).Length;
                if (fileLength > 100L * 1024 * 1024)
                    return $"Error: '{path}' is {fileLength / (1024 * 1024)} MB. That is too big to load. " +
                           "Make a much smaller copy of the image (scale it down or crop it) and call load_image on the copy.";
            }
            catch (Exception) { /* the read below reports the real problem */ }

            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(path);
            }
            catch (UnauthorizedAccessException)
            {
                return $"Error: Access denied — cannot read '{path}'.";
            }
            catch (IOException ex)
            {
                return $"Error: IO error while reading '{path}': {ex.Message}";
            }
            catch (Exception ex)
            {
                return $"Error: Unexpected error while reading '{path}': {ex.Message}";
            }

            if (bytes.Length == 0)
                return $"Error: '{path}' is an empty file (0 bytes) — nothing to display.";

            string? sniffedMediaType = ImageUtils.DetectImageMagic(bytes);
            if (sniffedMediaType == null)
            {
                string ext = Path.GetExtension(path).ToLowerInvariant();
                bool extLooksLikeImage = ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp";
                if (!extLooksLikeImage)
                {
                    return $"Error: '{path}' is not a supported image format for load_image " +
                           $"(extension '{ext}' — content bytes also don't match any known image " +
                           "signature). load_image only supports PNG, JPG/JPEG, GIF, and WEBP. " +
                           "Use a different tool (e.g. read_file) to read this file's contents.";
                }
            }

            string mediaType = sniffedMediaType ?? ImageUtils.ResolveMediaType(bytes, path);

            // GATE: the API refuses images that are too big (HTTP 400 for the WHOLE request, after a slow upload).
            // Shrink here, so the agent never sends an oversize image.
            ShrinkResult shrink = ImageShrinker.Shrink(bytes, mediaType);
            if (shrink.Error != null && shrink.IsOversize)
            {
                return $"Error: '{path}' is too big to send to the model ({shrink.OrigWidth}x{shrink.OrigHeight} px, " +
                       $"{bytes.Length / 1024} KB) and it could not be resized automatically: {shrink.Error}. " +
                       $"The limit is {ImageShrinker.MaxLongEdge} px on the long side and {ImageShrinker.MaxBytes / 1024} KB. " +
                       "Make a smaller copy of the image (for example crop it, or scale it down) and call load_image on that copy.";
            }

            if (shrink.Changed)
            {
                bytes     = shrink.Bytes;
                mediaType = shrink.MediaType;
            }

            string b64 = Convert.ToBase64String(bytes);

            var result = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "image",
                    ["source"] = new JsonObject
                    {
                        ["type"]       = "base64",
                        ["media_type"] = mediaType,
                        ["data"]       = b64
                    }
                }
            };

            if (shrink.Changed)
            {
                result.Add(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = $"[Note: the image file '{path}' is {shrink.OrigWidth}x{shrink.OrigHeight} px " +
                               $"({shrink.OrigBytes / 1024} KB). It was scaled down automatically to " +
                               $"{shrink.NewWidth}x{shrink.NewHeight} px ({bytes.Length / 1024} KB) because the model API " +
                               $"does not accept big images. The file on disk is NOT changed. If you read pixel positions " +
                               $"from this image, multiply them by {(double)shrink.OrigWidth / shrink.NewWidth:0.###} " +
                               "to get the position in the original file. To see a small area in more detail, crop it " +
                               "into a separate smaller image first.]"
                });
            }

            return result;
        }
    }
}
