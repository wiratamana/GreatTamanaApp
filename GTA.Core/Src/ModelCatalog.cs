using System;
using System.Collections.Generic;
using System.Linq;

namespace GTA.Core
{
    public enum ModelProvider { Claude, Gpt, Gemini }

    /// <summary>One entry of the "Model" drop-down: the text the user sees, and the exact model string sent to the API.</summary>
    public sealed record ModelOption(string DisplayName, string ModelId, ModelProvider Provider);

    /// <summary>
    /// The list of models the user can pick in the chat window. To add a model: add one line to <see cref="All"/>
    /// and one [section] with the SAME ModelId in Config\model_pricing.ini (otherwise cost shows "N/A").
    /// </summary>
    public static class ModelCatalog
    {
        public static readonly IReadOnlyList<ModelOption> All = new List<ModelOption>
        {
            new("Claude Sonnet 5.5", AppConfig.MODEL,        ModelProvider.Claude),
            new("Claude Haiku 5.5",  "claude-haiku-5-5",     ModelProvider.Claude),
            new("GPT 6.1 Sol",       AppConfig.GPT_MODEL,    ModelProvider.Gpt),
            new("Gemini 4 Carbon",   AppConfig.GEMINI_MODEL, ModelProvider.Gemini),
            new("Gemini 4 Neon",     "gemini-4-neon",        ModelProvider.Gemini),
            new("Gemini 4 Hydrogen", "gemini-4-hydrogen",    ModelProvider.Gemini),
        };

        public static ModelOption Default => All[0];

        public static IEnumerable<string> DisplayNames => All.Select(m => m.DisplayName);

        /// <summary>
        /// Finds a model from a display name, a model id (a leading "models/" is ignored), a short name
        /// ("claude", "gpt", "gemini", "haiku", "neon" ...), or an OLD saved backend name
        /// ("Claude", "GPT (gpt-6.1-sol)", "Gemini (gemini-4-carbon)"). Returns null when nothing matches.
        /// </summary>
        public static ModelOption? TryResolve(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            string n = name.Trim();
            if (n.StartsWith("models/", StringComparison.OrdinalIgnoreCase)) n = n.Substring(7);

            // 1. exact display name or exact model id
            foreach (var m in All)
                if (string.Equals(m.DisplayName, n, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(m.ModelId,     n, StringComparison.OrdinalIgnoreCase))
                    return m;

            // 2. old saved name that contains a model id: "GPT (gpt-6.1-sol)"
            foreach (var m in All)
                if (n.Contains("(" + m.ModelId + ")", StringComparison.OrdinalIgnoreCase))
                    return m;

            // 3. short name: prefix of the display name, or the model id
            foreach (var m in All)
                if (m.DisplayName.StartsWith(n, StringComparison.OrdinalIgnoreCase) ||
                    m.ModelId.StartsWith(n, StringComparison.OrdinalIgnoreCase))
                    return m;

            // 4. a word of the display name ("haiku", "neon", "sol")
            foreach (var m in All)
                if (m.DisplayName.Split(' ').Any(w => string.Equals(w, n, StringComparison.OrdinalIgnoreCase)))
                    return m;

            // 5. old name starting with the provider name
            if (n.StartsWith("Claude", StringComparison.OrdinalIgnoreCase)) return All.First(m => m.Provider == ModelProvider.Claude);
            if (n.StartsWith("GPT",    StringComparison.OrdinalIgnoreCase)) return All.First(m => m.Provider == ModelProvider.Gpt);
            if (n.StartsWith("Gemini", StringComparison.OrdinalIgnoreCase)) return All.First(m => m.Provider == ModelProvider.Gemini);

            return null;
        }

        /// <summary>Like <see cref="TryResolve"/>, but falls back to <see cref="Default"/>.</summary>
        public static ModelOption ResolveOrDefault(string? name) => TryResolve(name) ?? Default;

        /// <summary>Creates the client that talks to the chosen model.</summary>
        public static ILlmClient CreateClient(ModelOption model) => model.Provider switch
        {
            ModelProvider.Gpt    => new GptTranslator(model.ModelId),
            ModelProvider.Gemini => new GeminiTranslator(model.ModelId),
            _                    => new ClaudeClient(model.ModelId),
        };
    }
}
