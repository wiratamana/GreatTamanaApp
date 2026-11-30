using System.Text.Json.Nodes;
using GTA.Builder;
using GTA.Tools;

namespace GTA.App;

/// <summary>
/// context_shrink: lets a very long agent run start over with a small history. The tool BODY is never run:
/// GTA.Builder.AgenticLoop intercepts the call (see GTA.Builder.ContextShrink for the whole flow).
/// It is in the tool array of a chat turn from the START (LlmChatWindow.Messaging.cs adds it while the feature is ON in
/// Settings), never added later, so the tools part of the prompt cache is never changed in the middle of a run.
/// Main chat, Sub Agents and Workers can all use it.
/// </summary>
internal static class ContextShrinkTool
{
    [AvaloniaOnlyTool(
        ContextShrink.ToolName,
        "Shrink your own context. Use it when the app told you to (a system notice says your context is large), or when " +
        "you see yourself that the conversation became huge. The app DELETES your whole history and starts a fresh one that " +
        "contains ONLY: (1) the 'handover' you write here, and (2) the original request and the user's own messages, word for " +
        "word (for a Sub Agent or Worker: your dispatch message with the task; the app adds those itself). Tool results, file " +
        "contents you read, and your earlier thinking are NOT kept. " +
        "RULES: call it ALONE, in a response with no other tool call (other calls in the same response are skipped). " +
        "Choose a calm moment between two steps; finish a half-done edit first. " +
        "The handover is everything you will know afterwards, so write it for a colleague who knows NOTHING: the goal; what is " +
        "DONE; what is IN PROGRESS and the exact next step; decisions and why; important facts (absolute file paths, function " +
        "names, line numbers, exact error texts, commands that worked or failed, ids); known problems and open questions; what " +
        "must NOT be redone. Be specific and complete. Never write 'see above' (there will be no 'above'). " +
        "An empty handover is refused and nothing is changed. " +
        "The round counter continues. The first call after the shrink writes the new small history to the prompt cache once, so do " +
        "not use this tool often.")]
    [Parameter(index: 0, name: "handover",
        type: "string",
        description: "The handover brief. It is the only thing of your own work that you will remember after the shrink.",
        required: true)]
    public static object Run(JsonObject input)
    {
        return "Error: context_shrink must be executed through the normal agentic loop " +
               "(GTA.Builder.AgenticLoop intercepts this tool call before it would ever reach " +
               "this fallback) — seeing this message means something is misconfigured.";
    }
}
