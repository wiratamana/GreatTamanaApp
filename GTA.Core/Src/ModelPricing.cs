using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace GTA.Core
{
    /// <summary>Per-model USD pricing, expressed as dollars per ONE MILLION tokens (MTok) — matches the units vendors publish</summary>
    public readonly record struct ModelPriceEntry(
        double InputPerMTok,
        double OutputPerMTok,
        double CacheWritePerMTok,
        double CacheReadPerMTok,
        double CacheWrite1hPerMTok);

    public static class ModelPricing
    {
        private static readonly object _lock = new();
        private static Dictionary<string, ModelPriceEntry> _cache =
            new(StringComparer.OrdinalIgnoreCase);
        private static DateTime _cacheFileWriteTimeUtc = DateTime.MinValue;
        private static string?  _cachedPath;

        /// <summary>Location of the editable pricing file.</summary>
        private static string ConfigPath =>
            Path.Combine(AppContext.BaseDirectory, "Config", "model_pricing.ini");

        /// <summary>
        /// Size limit of the normal price tier. When the "Total Prompt Size" of ONE call is bigger than this,
        /// the section <c>[model-over-100k]</c> of the ini is used (if the file has it). Total Prompt Size =
        /// input_tokens + cache_read_input_tokens + cache_creation_input_tokens (see <see cref="TokenUsage.PromptTokens"/>).
        /// </summary>
        public const long HighPromptThresholdTokens = 100_000;

        /// <summary>Added to the model name to get the section of the high-prompt tier, for example "claude-haiku-5-5-over-100k".</summary>
        public const string HighPromptSectionSuffix = "-over-100k";

        /// <summary>Look up the pricing entry for <paramref name="modelName"/> (normal tier only).</summary>
        public static bool TryGetPrice(string? modelName, out ModelPriceEntry entry)
        {
            entry = default;
            if (string.IsNullOrWhiteSpace(modelName)) return false;

            var table = LoadTable();
            return table.TryGetValue(modelName.Trim(), out entry);
        }

        /// <summary>
        /// Look up the pricing entry that applies to ONE call: the "-over-100k" section when the prompt of that call is
        /// bigger than <see cref="HighPromptThresholdTokens"/> and the ini has such a section for the model, else the normal one.
        /// </summary>
        public static bool TryGetPriceForCall(string? modelName, TokenUsage call, out ModelPriceEntry entry)
        {
            entry = default;
            if (string.IsNullOrWhiteSpace(modelName)) return false;

            var    table = LoadTable();
            string name  = modelName.Trim();

            if (call.PromptTokens > HighPromptThresholdTokens &&
                table.TryGetValue(name + HighPromptSectionSuffix, out entry))
                return true;

            return table.TryGetValue(name, out entry);
        }

        private static double Compute(ModelPriceEntry p, TokenUsage usage)
        {
            int write1h = Math.Clamp(usage.CacheCreation1hInputTokens, 0, usage.CacheCreationInputTokens);
            int write5m = usage.CacheCreationInputTokens - write1h;

            return
                usage.InputTokens              / 1_000_000.0 * p.InputPerMTok       +
                usage.OutputTokens             / 1_000_000.0 * p.OutputPerMTok      +
                write5m                        / 1_000_000.0 * p.CacheWritePerMTok  +
                write1h                        / 1_000_000.0 * p.CacheWrite1hPerMTok +
                usage.CacheReadInputTokens     / 1_000_000.0 * p.CacheReadPerMTok;
        }

        /// <summary>
        /// Prices ONE finished model call (right after it ends) and stores the dollars inside the returned usage, so every
        /// sum made later (a turn, a Sub Agent with its Workers) keeps the right model and the right tier.
        /// Returns <paramref name="call"/> unchanged when it is already priced, is empty, or the model has no price.
        /// Pass ONE call only: the tier is chosen from the prompt size of what you pass.
        /// </summary>
        public static TokenUsage WithCost(string? modelName, TokenUsage call)
        {
            if (call.PricedTokens > 0 || call.AllTokens == 0) return call;
            if (!TryGetPriceForCall(modelName, call, out ModelPriceEntry p)) return call;
            return call with { CostUsd = Compute(p, call), PricedTokens = call.AllTokens };
        }

        /// <summary>
        /// USD cost of a <see cref="TokenUsage"/> (one call or a sum of calls).
        /// If every call inside was priced at its own model + tier (<see cref="WithCost"/>), that stored sum is returned.
        /// Otherwise (old saved chat, a model that was not priced) the cost is computed from <paramref name="modelName"/>;
        /// then the tier is chosen from the prompt size of the value passed in, which is only right for ONE call.
        /// Cache writes are split: the 5-minute part uses CacheWrite, the 1-hour part uses CacheWrite1h.
        /// </summary>
        public static bool TryComputeCost(string? modelName, TokenUsage usage, out double costUsd)
        {
            costUsd = 0;
            if (usage.PricedTokens > 0 && usage.PricedTokens >= usage.AllTokens)
            {
                costUsd = usage.CostUsd;
                return true;
            }

            if (!TryGetPriceForCall(modelName, usage, out ModelPriceEntry p)) return false;
            costUsd = Compute(p, usage);
            return true;
        }

        // ── File loading / caching ────────────────────────────────────────────

        private static Dictionary<string, ModelPriceEntry> LoadTable()
        {
            lock (_lock)
            {
                string path = ConfigPath;

                if (!File.Exists(path))
                {
                    _cache                 = new(StringComparer.OrdinalIgnoreCase);
                    _cachedPath            = path;
                    _cacheFileWriteTimeUtc = DateTime.MinValue;
                    return _cache;
                }

                DateTime writeTime = File.GetLastWriteTimeUtc(path);
                if (_cachedPath == path && writeTime == _cacheFileWriteTimeUtc)
                    return _cache; // unchanged since last parse — skip re-parsing

                try
                {
                    _cache = ParseIni(File.ReadAllLines(path));
                }
                catch
                {
                    // Never let a malformed pricing file break the chat —
                    // just fall back to "no pricing known" (N/A everywhere).
                    _cache = new(StringComparer.OrdinalIgnoreCase);
                }

                _cachedPath            = path;
                _cacheFileWriteTimeUtc = writeTime;
                return _cache;
            }
        }

        private static Dictionary<string, ModelPriceEntry> ParseIni(string[] lines)
        {
            var result = new Dictionary<string, ModelPriceEntry>(StringComparer.OrdinalIgnoreCase);

            string? currentSection = null;
            double input = 0, output = 0, cacheWrite = 0, cacheWrite1h = 0, cacheRead = 0;

            void Flush()
            {
                // CacheWrite1h missing (or 0) in the ini => fall back to CacheWrite, so old files keep working.
                if (currentSection != null)
                    result[currentSection] = new ModelPriceEntry(
                        input, output, cacheWrite, cacheRead, cacheWrite1h > 0 ? cacheWrite1h : cacheWrite);
            }

            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#'))
                    continue;

                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    Flush();
                    currentSection = line[1..^1].Trim();
                    input = output = cacheWrite = cacheWrite1h = cacheRead = 0;
                    continue;
                }

                int eq = line.IndexOf('=');
                if (eq <= 0) continue;

                string key    = line[..eq].Trim();
                string valStr = line[(eq + 1)..].Trim();

                int commentIdx = valStr.IndexOfAny(new[] { ';', '#' });
                if (commentIdx >= 0) valStr = valStr[..commentIdx].Trim();

                if (!double.TryParse(valStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
                    continue;

                switch (key.ToLowerInvariant())
                {
                    case "input":        input        = val; break;
                    case "output":       output       = val; break;
                    case "cachewrite":   cacheWrite   = val; break;
                    case "cachewrite1h": cacheWrite1h = val; break;
                    case "cacheread":    cacheRead    = val; break;
                }
            }

            Flush();
            return result;
        }
    }
}
