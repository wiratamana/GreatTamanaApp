using System;
using System.IO;
using System.Text.Json.Nodes;

namespace GTA.Core
{
    /// <summary>
    /// Switches the user can turn on / off in the app's ⚙ Settings window. All are ON by default, except ClearOldToolResults (OFF by default).
    /// Saved to <c>settings\features.json</c> next to the app; loaded once at start-up (<see cref="Load"/>).
    /// The values live in plain fields, so every loop can read them at any moment from any thread (no lock needed).
    ///
    ///   ContextShrink        — the tool context_shrink + the "your context is large" notice (see GTA.Builder.ContextShrink). Has a token threshold.
    ///   Workers              — a Sub Agent may dispatch Workers (see GTA.Builder.AgenticLoop, dispatch tree: main → Sub Agent → Worker).
    ///   ClearOldToolResults  — big, old tool results are replaced by a short placeholder when the context is large (see GTA.Builder.OldToolResultClearer). Has a token threshold.
    /// </summary>
    public static class FeatureFlags
    {
        private static volatile bool _contextShrink       = true;
        private static volatile bool _workers             = true;
        private static volatile bool _clearOldToolResults = false;   // OFF by default: clearing edits the middle of the history and forces a full prompt-cache rewrite
        private static volatile bool _vpnAwareProxy       = true;    // passive: only does something while a VPN (GlobalProtect ...) is connected
        private static volatile int  _contextShrinkThreshold = AppConfig.CONTEXT_SHRINK_SUGGEST_TOKENS;
        private static volatile int  _clearOldToolResultsThreshold = AppConfig.TOOL_RESULT_CLEAR_TRIGGER_TOKENS;

        public static bool ContextShrinkEnabled       { get => _contextShrink;       set => _contextShrink       = value; }
        public static bool WorkersEnabled             { get => _workers;             set => _workers             = value; }
        public static bool ClearOldToolResultsEnabled { get => _clearOldToolResults; set => _clearOldToolResults = value; }

        /// <summary>
        /// VPN-aware network routing (see <see cref="VpnMonitor"/> / <see cref="VpnRouting"/>). ON by default.
        /// While a VPN (GlobalProtect ...) is connected and the Windows proxy can not be reached, LLM calls, tools and child
        /// processes (cmd, git, python ...) connect directly through the VPN tunnel. OFF = old behaviour, always the Windows proxy.
        /// </summary>
        public static bool VpnAwareProxyEnabled { get => _vpnAwareProxy; set => _vpnAwareProxy = value; }

        /// <summary>Allowed range of the context shrink threshold (tokens).</summary>
        public const int ContextShrinkThresholdMin = 20_000;
        public const int ContextShrinkThresholdMax = 2_000_000;

        /// <summary>Allowed range of the clear-old-tool-results threshold (tokens).</summary>
        public const int ClearOldToolResultsThresholdMin = 10_000;
        public const int ClearOldToolResultsThresholdMax = 2_000_000;

        /// <summary>
        /// Prompt size (tokens) of a model call at which the AI gets the notice to call context_shrink.
        /// Default <see cref="AppConfig.CONTEXT_SHRINK_SUGGEST_TOKENS"/>. A value outside the allowed range is clamped.
        /// A running turn picks up a new value at its next message (the "next notice at" mark is read from the history).
        /// </summary>
        public static int ContextShrinkThresholdTokens
        {
            get => _contextShrinkThreshold;
            set => _contextShrinkThreshold = Math.Clamp(value, ContextShrinkThresholdMin, ContextShrinkThresholdMax);
        }

        /// <summary>
        /// Context size (tokens) at which old tool results are cleared. Default <see cref="AppConfig.TOOL_RESULT_CLEAR_TRIGGER_TOKENS"/>.
        /// A value outside the allowed range is clamped. Read at every round, so a change is live at once.
        /// </summary>
        public static int ClearOldToolResultsThresholdTokens
        {
            get => _clearOldToolResultsThreshold;
            set => _clearOldToolResultsThreshold = Math.Clamp(value, ClearOldToolResultsThresholdMin, ClearOldToolResultsThresholdMax);
        }

        /// <summary>Full path of the settings file.</summary>
        public static string FilePath => Path.Combine(AppContext.BaseDirectory, "settings", "features.json");

        /// <summary>Reads the file. A missing or damaged file keeps the defaults. Never throws.</summary>
        public static void Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return;
                if (JsonNode.Parse(File.ReadAllText(FilePath)) is not JsonObject o) return;

                if (o["contextShrink"]       is JsonValue c && c.TryGetValue(out bool cs)) _contextShrink       = cs;
                if (o["workers"]             is JsonValue w && w.TryGetValue(out bool wk)) _workers             = wk;
                if (o["clearOldToolResults"] is JsonValue r && r.TryGetValue(out bool cr)) _clearOldToolResults = cr;
                if (o["vpnAwareProxy"]       is JsonValue v && v.TryGetValue(out bool vp)) _vpnAwareProxy       = vp;
                if (o["contextShrinkThresholdTokens"]       is JsonValue ct && ct.TryGetValue(out int cst)) ContextShrinkThresholdTokens       = cst;
                if (o["clearOldToolResultsThresholdTokens"] is JsonValue rt && rt.TryGetValue(out int crt)) ClearOldToolResultsThresholdTokens = crt;
            }
            catch
            {
                // A damaged settings file must never stop the app: keep the defaults.
            }
        }

        /// <summary>Writes the file (temp file, then rename, so a crash never leaves half a file). Returns an error text, or null when saved.</summary>
        public static string? Save()
        {
            try
            {
                string path = FilePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);

                var o = new JsonObject
                {
                    ["contextShrink"]       = _contextShrink,
                    ["workers"]             = _workers,
                    ["clearOldToolResults"] = _clearOldToolResults,
                    ["vpnAwareProxy"]       = _vpnAwareProxy,
                    ["contextShrinkThresholdTokens"]       = _contextShrinkThreshold,
                    ["clearOldToolResultsThresholdTokens"] = _clearOldToolResultsThreshold,
                };

                string tmp = path + ".tmp";
                File.WriteAllText(tmp, o.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, path, overwrite: true);
                return null;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }
    }
}
