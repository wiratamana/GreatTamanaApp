using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using GTA.Core;

namespace GTA.Builder
{
    /// <summary>
    /// Batch clearing of OLD tool results (Settings: "Clear old tool results", OFF by default, see <see cref="FeatureFlags"/>).
    ///
    /// WHY: tool results (a read_file of 800 lines, a big search) are the largest part of a long history, and the model
    /// rarely needs the full text again after it has used it. Every round sends the whole history again, so they are paid
    /// for again and again (cache read price, but still money and context window).
    ///
    /// WHAT: when the context is big (<see cref="AppConfig.TOOL_RESULT_CLEAR_TRIGGER_TOKENS"/>), the text of every tool result
    /// EXCEPT the newest <see cref="AppConfig.TOOL_RESULT_CLEAR_KEEP_LAST"/> is replaced by a short placeholder. The tool_use
    /// block (what the AI did, with its parameters) is NOT touched, so the AI still knows what it did and can call the tool again.
    ///
    /// CACHE: this EDITS THE MIDDLE of the history, so the prompt cache misses from the first cleared result onward and the
    /// next call writes the new history to the cache once (1.25x price). That is why it is done in ONE BIG BATCH and only when
    /// enough is saved (<see cref="AppConfig.TOOL_RESULT_CLEAR_MIN_TOTAL_CHARS"/>), never "a little every round". The history is
    /// changed IN PLACE, so every later request has the same new prefix and the cache is valid again from the next call on.
    ///
    /// The chat window is not affected: it shows its own display data, not this history.
    /// </summary>
    internal static class OldToolResultClearer
    {
        /// <summary>Every placeholder starts with this text (also used to skip a result that is already cleared).</summary>
        public const string Marker = "[Old tool result cleared";

        /// <summary>
        /// Results of these tools are never cleared: they can not be re-created by calling the tool again (the user's answers,
        /// the report of a Sub Agent / Gemini that cost a lot of work), or they are small and useful (the tool catalog).
        /// </summary>
        private static readonly HashSet<string> NeverClear = new(StringComparer.OrdinalIgnoreCase)
        {
            "ask_questions", "dispatch_sub_agent", "summon_gemini", "delegate_task",
            "context_shrink", "load_tools", "get_available_tools",
        };

        /// <summary>Rough size of the history in tokens (about 3.5 characters per token). Images are not counted.</summary>
        public static int EstimateTokens(JsonArray messages)
        {
            long chars = 0;
            foreach (JsonNode? m in messages) chars += CountChars(m);
            return (int)Math.Min(int.MaxValue, chars * 2 / 7);
        }

        private static long CountChars(JsonNode? node)
        {
            switch (node)
            {
                case JsonValue v:
                    return v.TryGetValue(out string? s) && s != null ? s.Length : 0;
                case JsonArray arr:
                {
                    long sum = 0;
                    foreach (JsonNode? child in arr) sum += CountChars(child);
                    return sum;
                }
                case JsonObject obj:
                {
                    // Base64 image data is not text the model reads as tokens in the same way: skip it.
                    if (obj["type"] is JsonValue tv && tv.TryGetValue(out string? t) && t == "base64") return 0;
                    long sum = 0;
                    foreach (KeyValuePair<string, JsonNode?> kv in obj) sum += CountChars(kv.Value);
                    return sum;
                }
                default:
                    return 0;
            }
        }

        /// <summary>
        /// Clears the old tool results, if that saves at least <paramref name="minTotalChars"/> characters. Changes
        /// <paramref name="messages"/> in place. Returns true when something was cleared. Never throws for odd content
        /// (anything it does not understand is left as it is).
        /// </summary>
        public static bool TryClear(
            JsonArray messages,
            int       keepLast,
            int       minResultChars,
            int       minTotalChars,
            out int   clearedCount,
            out long  savedChars)
        {
            clearedCount = 0;
            savedChars   = 0;

            // 1) tool_use id -> tool name, and every tool_result block in history order.
            var nameById = new Dictionary<string, string>(StringComparer.Ordinal);
            var results  = new List<JsonObject>();

            foreach (JsonNode? msg in messages)
            {
                if (msg is not JsonObject mo || mo["content"] is not JsonArray blocks) continue;

                foreach (JsonNode? b in blocks)
                {
                    if (b is not JsonObject bo) continue;

                    string? type = GetString(bo, "type");
                    if (type == "tool_use")
                    {
                        string? id   = GetString(bo, "id");
                        string? name = GetString(bo, "name");
                        if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(name)) nameById[id!] = name!;
                    }
                    else if (type == "tool_result")
                    {
                        results.Add(bo);
                    }
                }
            }

            int candidateCount = results.Count - Math.Max(0, keepLast);   // the newest 'keepLast' results are always kept
            if (candidateCount <= 0) return false;

            // 2) pick what is worth clearing.
            var picked = new List<(JsonObject Block, string Name, string Text)>();
            long gain  = 0;

            for (int i = 0; i < candidateCount; i++)
            {
                JsonObject block = results[i];

                string? useId = GetString(block, "tool_use_id");
                string  name  = useId != null && nameById.TryGetValue(useId, out string? n) ? n : "unknown tool";

                if (NeverClear.Contains(name)) continue;
                if (!TryGetPlainText(block["content"], out string text)) continue;   // image / odd content: leave it
                if (text.Length < minResultChars) continue;                          // too small to matter
                if (text.StartsWith(Marker, StringComparison.Ordinal)) continue;     // already cleared

                picked.Add((block, name, text));
                gain += text.Length;
            }

            // Not worth a cache rewrite: do nothing at all.
            if (picked.Count == 0 || gain < minTotalChars) return false;

            // 3) replace.
            long placeholderChars = 0;
            foreach (var (block, name, text) in picked)
            {
                string placeholder = BuildPlaceholder(name, text);
                block["content"]   = JsonValue.Create(placeholder);
                placeholderChars  += placeholder.Length;
            }

            clearedCount = picked.Count;
            savedChars   = Math.Max(0, gain - placeholderChars);
            return true;
        }

        private static string BuildPlaceholder(string toolName, string text)
        {
            string head = text.Length > 150 ? text[..150] : text;
            head = head.Replace("\r", " ").Replace("\n", " ").Replace("\"", "'").Trim();

            var sb = new StringBuilder();
            sb.Append(Marker).Append(" by the app to save tokens. Tool: ").Append(toolName);
            sb.Append(". Original size: ").Append(text.Length.ToString("N0", CultureInfo.InvariantCulture)).Append(" characters.");
            sb.Append(" It started with: \"").Append(head).Append("...\". ");
            sb.Append("If you still need the full content, call the tool again (only if it is safe to repeat).]");
            return sb.ToString();
        }

        private static string? GetString(JsonObject obj, string key)
        {
            return obj[key] is JsonValue v && v.TryGetValue(out string? s) ? s : null;
        }

        /// <summary>The text of a tool_result "content": a plain string, or an array that holds ONLY text blocks. Anything else = false.</summary>
        private static bool TryGetPlainText(JsonNode? content, out string text)
        {
            text = string.Empty;

            if (content is JsonValue v)
            {
                if (!v.TryGetValue(out string? s) || s == null) return false;
                text = s;
                return true;
            }

            if (content is JsonArray arr && arr.Count > 0)
            {
                var sb = new StringBuilder();
                foreach (JsonNode? b in arr)
                {
                    if (b is not JsonObject bo || GetString(bo, "type") != "text") return false;   // image, video, ...
                    string? t = GetString(bo, "text");
                    if (t == null) return false;
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(t);
                }
                text = sb.ToString();
                return true;
            }

            return false;
        }
    }
}
