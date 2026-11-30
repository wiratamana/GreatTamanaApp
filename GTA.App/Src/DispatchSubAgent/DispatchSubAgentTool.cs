using System.Text.Json.Nodes;
using GTA.Tools;

namespace GTA.App;

internal static class DispatchSubAgentTool
{
    [AvaloniaOnlyTool(
        "dispatch_sub_agent",
        "Dispatch a Sub Agent (same model) to do EXACTLY ONE self-contained task for you, and report back. " +
        "The Sub Agent runs its own private loop of thinking and tool calls. Nothing it does touches your " +
        "conversation history. ONLY its final report (status 'success' or 'failure' + a message) comes back " +
        "to you, as the result of this tool. Everything else it did is thrown away. Use it for grunt work, " +
        "side-quests, checks, or big reads/searches, so your own conversation stays small and focused. " +
        "WHAT THE SUB AGENT GETS: it has the same system prompt and the same tools you have right now, " +
        "EXCEPT summon_gemini, delegate_task and ask_questions (these are never available to it, and this can not " +
        "be changed). " +
        "NESTING (2 LEVELS ONLY: you → Sub Agent → Worker): a Sub Agent CAN call dispatch_sub_agent itself, to get " +
        "'Workers' for grunt work. It is told this automatically. A Worker can NOT dispatch anything (this tool is " +
        "blocked for it). A Worker never gets more rights than the Sub Agent that dispatched it: allow_use_shell and " +
        "allow_file_mutation are only honored when that Sub Agent has them itself. " +
        "TOKENS / COST: the session total of this chat includes this chat + every Sub Agent + every Worker of every " +
        "Sub Agent. The session total of a Sub Agent includes that Sub Agent + all its Workers. " +
        "WHAT IT SEES — controlled by 'start_new': " +
        "(a) start_new = true (DEFAULT): the Sub Agent starts from scratch. It can NOT see this conversation. " +
        "It only knows the text of 'task' (and the current date/time). It shares only the cached tools + system " +
        "prompt with you, so it starts cheap and fast, and costs far fewer tokens, even when this conversation is " +
        "huge. Because it knows nothing, write 'task' as a COMPLETE brief: the goal, full file paths, " +
        "names, constraints, what to return, and the output format you want. Do not write 'as we discussed'. " +
        "(b) start_new = false: the Sub Agent gets a full copy of this conversation up to (but NOT including) " +
        "this current round, then does the task. Use this ONLY when the task really needs the context of this " +
        "conversation and it is too long to write down. It costs more tokens (it re-reads the whole history, " +
        "and N parallel Sub Agents cost about N times that), and it can run out of context if this conversation " +
        "is already very large. " +
        "DEFAULT SAFETY: by default the Sub Agent can NOT use a shell tool and can NOT create, modify, delete or " +
        "move any file or folder. Use 'allow_use_shell' and 'allow_file_mutation' to loosen this. " +
        "It can not ask you questions. It must make reasonable assumptions and finish. " +
        "PARALLEL EXECUTION: if you call dispatch_sub_agent SEVERAL times in the SAME response (several tool " +
        "calls in one message), ALL of those Sub Agents run AT THE SAME TIME. You get every report back together, " +
        "after ALL of them finished (success or failure). Total time is about the time of the slowest one. " +
        "At most 4 run at once (per response; every Sub Agent has its own limit of 4 for its Workers). Extra ones wait for a free slot, then still run. Rules for parallel use: " +
        "(1) every task must be fully independent. A Sub Agent can NOT see the work or result of another Sub Agent " +
        "of the same batch; " +
        "(2) never give two parallel Sub Agents 'allow_file_mutation: true' on the same file or folder, they " +
        "would overwrite each other; " +
        "(3) one Sub Agent failing does not stop the others. Each report has its own SUCCESS/FAILURE status, " +
        "so read every one; " +
        "(4) with start_new = false, N parallel Sub Agents cost about N times the tokens of this conversation, " +
        "so only parallelize when it really saves time; " +
        "(5) if task B needs the result of task A, do NOT put them in the same response. Dispatch A first, " +
        "read its report, then dispatch B (put what B needs into B's task text).",
        Tags = "interactive")]
    [Parameter(index: 0, name: "task",
        type: "string",
        description: "The exact task/instructions for the Sub Agent. Write it as a complete, self-contained " +
                     "assignment. With start_new = true (default) the Sub Agent knows NOTHING except this text, " +
                     "so include all context it needs: goal, absolute file paths, names, constraints, " +
                     "and what the final report must contain. It can not ask you anything back, so make it unambiguous.",
        required: true)]
    [Parameter(index: 1, name: "allow_use_shell",
        type: "boolean",
        description: "Optional, defaults to false. When false, the Sub Agent is denied (with a plain explanatory " +
                     "string, before the call ever runs) any tool that uses a shell/arbitrary-command-execution " +
                     "capability (currently: run_shell). Pass true only if this task genuinely needs that.",
        required: false)]
    [Parameter(index: 2, name: "allow_file_mutation",
        type: "boolean",
        description: "Optional, defaults to false. When false, the Sub Agent is denied (with a plain explanatory " +
                     "string, before the call ever runs) any tool that creates, modifies, deletes, or moves a file " +
                     "or folder on the local file system (write_file, edit_line, insert_line, remove_line, " +
                     "delete_file, copy_file, move_file, git_commit, xlsx_set_cell_values, pptx_* editors, " +
                     "dotnet_build, etc.). Pass true only if this task genuinely needs to create/modify files on disk.",
        required: false)]
    [Parameter(index: 3, name: "start_new",
        type: "boolean",
        description: "Optional, defaults to true. true = the Sub Agent starts from scratch: it can NOT see this " +
                     "conversation, it only has the same system prompt and tools (that part of the cache is shared " +
                     "with you), so it is cheap and fast. Then 'task' must contain everything it needs. " +
                     "false = the Sub Agent gets a full copy of this conversation history first (old behaviour): " +
                     "use only when the task truly needs that context; it costs many more tokens.",
        required: false)]
    public static object DispatchSubAgent(JsonObject input)
    {
        return "Error: dispatch_sub_agent must be executed through the normal agentic loop " +
               "(GTA.Builder.AgenticLoop intercepts this tool call before it would ever reach " +
               "this fallback) — seeing this message means something is misconfigured.";
    }
}
