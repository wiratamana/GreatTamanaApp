using System;
using System.IO;
using System.Text.Json.Nodes;

namespace GTA.Core
{
    /// <summary>
    /// Switches the user can turn on / off in the app's ⚙ Settings window. All are ON by default.
    /// Saved to <c>settings\features.json</c> next to the app; loaded once at start-up (<see cref="Load"/>).
    /// The values live in plain fields, so every loop can read them at any moment from any thread (no lock needed).
    ///
    ///   ContextShrink        — the tool context_shrink + the "your context is large" notice (see GTA.Builder.ContextShrink).
    ///   Workers              — a Sub Agent may dispatch Workers (see GTA.Builder.AgenticLoop, dispatch tree: main → Sub Agent → Worker).
    ///   ClearOldToolResults  — big, old tool results are replaced by a short placeholder when the context is large (see GTA.Builder.OldToolResultClearer).
    /// </summary>
    public static class FeatureFlags
    {
        private static volatile bool _contextShrink       = true;
        private static volatile bool _workers             = true;
        private static volatile bool _clearOldToolResults = true;

        public static bool ContextShrinkEnabled       { get => _contextShrink;       set => _contextShrink       = value; }
        public static bool WorkersEnabled             { get => _workers;             set => _workers             = value; }
        public static bool ClearOldToolResultsEnabled { get => _clearOldToolResults; set => _clearOldToolResults = value; }

        /// <summary>Full path of the settings file.</summary>
        public static string FilePath => Path.Combine(AppContext.BaseDirectory, "settings", "features.json");

        /// <summary>Reads the file. A missing or damaged file keeps the defaults (everything ON). Never throws.</summary>
        public static void Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return;
                if (JsonNode.Parse(File.ReadAllText(FilePath)) is not JsonObject o) return;

                if (o["contextShrink"]       is JsonValue c && c.TryGetValue(out bool cs)) _contextShrink       = cs;
                if (o["workers"]             is JsonValue w && w.TryGetValue(out bool wk)) _workers             = wk;
                if (o["clearOldToolResults"] is JsonValue r && r.TryGetValue(out bool cr)) _clearOldToolResults = cr;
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
