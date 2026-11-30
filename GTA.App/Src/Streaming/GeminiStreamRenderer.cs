using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using GTA.Core;

namespace GTA.App;

/// <summary>
/// Chat renderer for Gemini sessions (summon_gemini). Gemini streams "steps" — thought summary, model_output,
/// function_call — not Claude content blocks, so it has its own contract (<see cref="IGeminiStreamRenderer"/>)
/// and this class translates it into the chat window.
///
/// The window's building blocks (turn bubble, thinking section, text section, tool-call card with live
/// parameter streaming, persistence of thinking / tool records for session replay) are provider-neutral and are
/// REUSED through <see cref="AvaloniaStreamRenderer"/>: copying them would only create a second, diverging copy.
/// What is Gemini-specific, and lives here:
///   • step index → block bookkeeping (Gemini steps are numbered across the whole interaction),
///   • a function call whose arguments arrive complete in step.start, or as deltas, or both,
///   • a function call whose arguments are known only when it stops still gets them shown (see OnFunctionCallStop).
/// </summary>
public sealed class GeminiStreamRenderer : IGeminiStreamRenderer
{
    private readonly AvaloniaStreamRenderer _inner;

    // Arguments seen per open function-call step. Used when the parameters are complete only at the end.
    private readonly Dictionary<int, System.Text.StringBuilder> _args = new();

    public GeminiStreamRenderer(LlmChatWindow window, ChatSession session)
    {
        _inner = new AvaloniaStreamRenderer(window, session);
    }

    // ── Thought summary ──────────────────────────────────────────────────────
    public Task OnThoughtStart(int stepIndex)               => _inner.OnBlockStart(stepIndex, "thinking", "", "");
    public void OnThoughtDelta(int stepIndex, string text)  => _inner.OnThinkingChunk(stepIndex, text);
    public void OnThoughtStop(int stepIndex, int charCount) => _inner.OnBlockStop(stepIndex, "thinking", charCount);

    // ── Answer text ──────────────────────────────────────────────────────────
    public Task OnAnswerStart(int stepIndex)                => _inner.OnBlockStart(stepIndex, "text", "", "");
    public void OnAnswerDelta(int stepIndex, string text)   => _inner.OnTextChunk(stepIndex, text);
    public void OnAnswerStop(int stepIndex, int charCount)  => _inner.OnBlockStop(stepIndex, "text", charCount);

    // ── Function call (tool use) ─────────────────────────────────────────────
    public Task OnFunctionCallStart(int stepIndex, string callId, string toolName)
    {
        _args[stepIndex] = new System.Text.StringBuilder();
        return _inner.OnBlockStart(stepIndex, "tool_use", callId, toolName);
    }

    public void OnFunctionCallArgumentsDelta(int stepIndex, string toolName, string partialJson)
    {
        if (_args.TryGetValue(stepIndex, out var sb)) sb.Append(partialJson);
        _inner.OnToolInputChunk(stepIndex, toolName, partialJson);
    }

    public void OnFunctionCallStop(int stepIndex, string toolName, string argumentsJson)
    {
        // The loop passes the final, complete arguments. If no delta was shown yet (arguments came in one piece
        // at the very end), feed them now so the card shows them, then close the block.
        if (_args.Remove(stepIndex, out var sb) && sb.Length == 0 && !string.IsNullOrEmpty(argumentsJson))
            _inner.OnToolInputChunk(stepIndex, toolName, argumentsJson);

        _inner.OnBlockStop(stepIndex, "tool_use", argumentsJson.Length);
    }

    public void OnLogLine(string message) => _inner.OnLogLine(message);
}
