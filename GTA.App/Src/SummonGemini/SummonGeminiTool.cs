#if !CO_WORKER_USE   // needs gemini_api_key, which is removed from the co-worker build
using System.Text.Json.Nodes;
using GTA.Tools;

namespace GTA.App;

internal static class SummonGeminiTool
{
    [AvaloniaOnlyTool(
        "summon_gemini",
        "Summon a brand-new GEMINI session (Google Gemini, a different model family than you) as a Sub Agent to " +
        "accomplish EXACTLY ONE self-contained task on your behalf, then report back. It is the second kind of " +
        "sub agent next to dispatch_sub_agent, with these differences: (1) Gemini can NOT see this conversation. It " +
        "sees ONLY the 'task' text, so write a complete, unambiguous assignment with all context, absolute file " +
        "paths and the expected result. (2) Gemini has a fixed, smaller tool set: read_file, read_line, " +
        "write_file, append_to_file, edit_line, insert_line, remove_line, replace_in_file, create_dir, delete_file, " +
        "delete_dir, copy_file, move_file, find_files, browse_dir, search_in_dir, get_file_info, load_image, " +
        "read_video (Gemini can watch a local video file; you cannot), inline_python. No git, no network tools, no shell, no Box/Jira/Teams. It runs the very same tool code you " +
        "use. (3) Gemini ends its session by calling its own report tool (status 'success' or 'failure' + a " +
        "message). ONLY that report comes back to you, as this tool's result — everything Gemini did along the way " +
        "is discarded, exactly like dispatch_sub_agent. The session is visible to the user as a nested chat under " +
        "this one. By default Gemini CANNOT create/modify/delete/move any file or folder and CANNOT run " +
        "inline_python — see 'allow_file_mutation' / 'allow_use_shell' to loosen that. Gemini can never call " +
        "summon_gemini, dispatch_sub_agent, delegate_task or ask_questions. PARALLEL EXECUTION: several " +
        "summon_gemini calls in the SAME response run AT THE SAME TIME (at most 4 at once, the rest wait), and " +
        "you get every report back together. Same rules as dispatch_sub_agent: tasks must be fully independent, " +
        "never give two parallel sessions 'allow_file_mutation: true' on the same file or folder, read every " +
        "report's own SUCCESS/FAILURE status, and N parallel sessions cost about N times the tokens. A Gemini " +
        "session can not be saved into a ⏸ Pause file: a pause waits until it has reported.",
        Tags = "interactive")]
    [Parameter(index: 0, name: "task",
        type: "string",
        description: "The exact task for Gemini — a complete, self-contained assignment with all the context it " +
                     "needs (it cannot see this conversation and cannot ask you anything back).",
        required: true)]
    [Parameter(index: 1, name: "allow_use_shell",
        type: "boolean",
        description: "Optional, defaults to false. When false, Gemini is denied inline_python (running code). " +
                     "Pass true only if the task genuinely needs it.",
        required: false)]
    [Parameter(index: 2, name: "allow_file_mutation",
        type: "boolean",
        description: "Optional, defaults to false. When false, Gemini is denied every tool that creates, modifies, " +
                     "deletes or moves a file or folder (write_file, edit_line, insert_line, remove_line, " +
                     "replace_in_file, append_to_file, create_dir, delete_file, delete_dir, copy_file, move_file). " +
                     "Pass true only if the task genuinely needs to change files on disk.",
        required: false)]
    public static object SummonGemini(JsonObject input)
    {
        return "Error: summon_gemini must be executed through the normal agentic loop " +
               "(GTA.Builder.AgenticLoop intercepts this tool call before it would ever reach " +
               "this fallback) — seeing this message means something is misconfigured.";
    }
}
#endif
