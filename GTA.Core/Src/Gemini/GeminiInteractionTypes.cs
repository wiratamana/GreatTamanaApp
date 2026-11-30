using System.Text.Json.Nodes;

namespace GTA.Core
{
    // ═══════════════════════════════════════════════════════════════════════════════
    //  Types for Google's "Interactions" API (v1beta/interactions) — used by summon_gemini.
    //  Ported from the standalone GeminiAutomaton project. (The older GeminiTranslator uses the
    //  generateContent API and is a different thing.)
    // ═══════════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Maps onto the Interactions API's <c>generation_config</c>. Anything left null is omitted from the request.
    /// </summary>
    /// <param name="ThinkingLevel">"low" | "medium" | "high".</param>
    /// <param name="ThinkingSummaries">"auto" = also stream human-readable "thought" steps.</param>
    public sealed record GeminiGenerationConfig(
        string? ThinkingLevel     = null,
        string? ThinkingSummaries = null,
        int?    MaxOutputTokens   = null,
        double? Temperature       = null);

    /// <summary>One function declaration advertised to Gemini (<c>tools: [{"type":"function", ...}]</c>).</summary>
    public sealed record GeminiToolDecl(string Name, string Description, JsonObject ParametersSchema);

    /// <summary>
    /// Token usage of one interaction. "Input" is the WHOLE server-side conversation, not what was uploaded.
    /// </summary>
    public sealed record GeminiInteractionUsage(
        int? TotalInputTokens,
        int? TotalOutputTokens,
        int? TotalThoughtTokens,
        int? TotalCachedTokens,
        int? TotalTokens)
    {
        public int? UncachedInputTokens =>
            TotalInputTokens is null ? null : System.Math.Max(0, TotalInputTokens.Value - (TotalCachedTokens ?? 0));

        public override string ToString() =>
            $"context(input)={TotalInputTokens?.ToString() ?? "-"} | cached={TotalCachedTokens?.ToString() ?? "-"} | " +
            $"new={UncachedInputTokens?.ToString() ?? "-"} | output={TotalOutputTokens?.ToString() ?? "-"} | " +
            $"thinking={TotalThoughtTokens?.ToString() ?? "-"} | total={TotalTokens?.ToString() ?? "-"}";
    }

    /// <summary>
    /// One parsed Server-Sent-Event frame. EventType mirrors the SSE "event:" line: "interaction.created", "step.start",
    /// "step.delta", "step.stop", "interaction.completed", "done", or "error" (a locally made event for transport / parse
    /// failures — the client never throws mid-stream).
    /// </summary>
    public sealed record GeminiStreamEvent(
        string                  EventType,
        int?                    StepIndex                 = null,
        string?                 StepType                  = null,   // "thought" | "model_output" | "function_call" (on step.start)
        string?                 InitialText               = null,   // step.start: initial thought summary / answer text
        string?                 TextDelta                 = null,   // step.delta where delta.type == "text"
        string?                 ThoughtSignatureDelta     = null,   // opaque, not human text
        string?                 FunctionCallId            = null,
        string?                 FunctionCallName          = null,
        string?                 FunctionCallArgumentsJson = null,   // full arguments JSON, when sent upfront
        string?                 ArgumentsDelta            = null,   // best-effort partial arguments text
        string?                 InteractionId             = null,
        string?                 Status                    = null,   // "in_progress" / "completed" / "requires_action"
        GeminiInteractionUsage? Usage                     = null,
        string?                 RawData                   = null,
        string?                 Error                     = null);

    /// <summary>
    /// Gemini-side counterpart of <see cref="IStreamRenderer"/>. Gemini streams "steps" (thought / model_output /
    /// function_call), not Claude content blocks, so it has its own renderer contract. All methods are called from the
    /// loop's background thread, in stream order.
    /// </summary>
    public interface IGeminiStreamRenderer
    {
        /// <summary>A thought-summary step starts (Gemini's visible reasoning).</summary>
        System.Threading.Tasks.Task OnThoughtStart(int stepIndex);
        void OnThoughtDelta(int stepIndex, string text);
        void OnThoughtStop(int stepIndex, int charCount);

        /// <summary>An answer (model_output) step starts.</summary>
        System.Threading.Tasks.Task OnAnswerStart(int stepIndex);
        void OnAnswerDelta(int stepIndex, string text);
        void OnAnswerStop(int stepIndex, int charCount);

        /// <summary>A function_call step starts. The arguments may follow as deltas or be complete at stop.</summary>
        System.Threading.Tasks.Task OnFunctionCallStart(int stepIndex, string callId, string toolName);
        void OnFunctionCallArgumentsDelta(int stepIndex, string toolName, string partialJson);
        /// <summary>The call is complete; <paramref name="argumentsJson"/> is the final arguments object.</summary>
        void OnFunctionCallStop(int stepIndex, string toolName, string argumentsJson);

        /// <summary>A log / error line from the stream.</summary>
        void OnLogLine(string message);
    }

    /// <summary>Renderer that shows nothing (headless hosts).</summary>
    public sealed class NullGeminiStreamRenderer : IGeminiStreamRenderer
    {
        public static readonly NullGeminiStreamRenderer Instance = new();
        public System.Threading.Tasks.Task OnThoughtStart(int stepIndex) => System.Threading.Tasks.Task.CompletedTask;
        public void OnThoughtDelta(int stepIndex, string text) { }
        public void OnThoughtStop(int stepIndex, int charCount) { }
        public System.Threading.Tasks.Task OnAnswerStart(int stepIndex) => System.Threading.Tasks.Task.CompletedTask;
        public void OnAnswerDelta(int stepIndex, string text) { }
        public void OnAnswerStop(int stepIndex, int charCount) { }
        public System.Threading.Tasks.Task OnFunctionCallStart(int stepIndex, string callId, string toolName) => System.Threading.Tasks.Task.CompletedTask;
        public void OnFunctionCallArgumentsDelta(int stepIndex, string toolName, string partialJson) { }
        public void OnFunctionCallStop(int stepIndex, string toolName, string argumentsJson) { }
        public void OnLogLine(string message) { }
    }
}
