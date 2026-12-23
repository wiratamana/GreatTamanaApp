using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using GTA.Core;
using GTA.Tools;

namespace GTA.Builder
{
    /// <summary>
    /// summon_gemini: runs ONE brand-new Gemini session (Interactions API, model <see cref="AppConfig.GEMINI_MODEL"/>) as a
    /// second kind of sub agent for the main (Claude) agent, and returns its report.
    ///
    ///  • Gemini sees ONLY the task text (it has no access to Claude's conversation).
    ///  • Its tools are a fixed whitelist (<see cref="AllowedTools"/>, = the tool set of the old GeminiAutomaton project).
    ///    They are NOT re-implemented: schemas come from <see cref="ToolRegistry"/> and calls run through
    ///    <see cref="ToolRegistry.TryExecute"/>, i.e. the very same GTA.Tools / GTA.Tools.Impl code Claude uses.
    ///  • Gemini MUST end by calling the local <c>report</c> function (status + message). That is the only thing returned.
    ///  • Same safety defaults as dispatch_sub_agent: no file mutation and no inline_python unless the caller allows it.
    ///  • Conversation memory is server-side (previous_interaction_id). Because of that, a Gemini session can NOT be saved
    ///    into the ⏸ Pause file and continued after an app restart (a pause waits until it has finished, like a long tool).
    /// </summary>
    public static class GeminiSummon
    {
        public const string ToolName       = "summon_gemini";
        public const string ReportToolName = "report";

        /// <summary>The Gemini tool set = the tools of GeminiAutomaton (its read_image is load_image here).</summary>
        public static readonly string[] AllowedTools =
        {
            "read_file", "load_image", "read_video", "browse_dir", "search_in_dir", "inline_python",
            "read_line", "write_file", "append_to_file", "edit_line", "insert_line", "remove_line",
            "replace_in_file", "create_dir", "delete_file", "delete_dir", "copy_file", "move_file",
            "find_files", "get_file_info",
        };

        private const string ShellLikeTool        = "inline_python";   // arbitrary code: needs allow_use_shell
        private const int    MaxReportNudges      = 3;                  // "you forgot report" reminders before giving up
        private const int    MaxRoundRetries      = 5;                  // automatic re-sends of ONE round after a temporary Google error
        private const int    RoundRetryBaseDelaySeconds = 2;            // exponential backoff: 2s, 4s, 8s, 16s, 32s (+ jitter)

        /// <summary>
        /// True for temporary errors where sending the same round again can work: Google's own timeout
        /// ("Deadline expired before operation could complete" = gRPC DEADLINE_EXCEEDED), overload, a broken / stalled stream.
        /// False for permanent errors (empty API key, 400 bad request, 401/403, parse errors).
        /// </summary>
        private static bool IsRetryableGeminiError(string error)
        {
            if (string.IsNullOrWhiteSpace(error)) return false;

            string[] retryable =
            {
                "Deadline expired", "DEADLINE_EXCEEDED", "UNAVAILABLE", "INTERNAL", "RESOURCE_EXHAUSTED", "ABORTED",
                "overloaded", "try again", "temporarily", "Stream timeout", "Headers timeout",
                "HTTP 408", "HTTP 429", "HTTP 500", "HTTP 502", "HTTP 503", "HTTP 504",
                "connection", "reset by peer", "unexpected end", "response ended prematurely", "The SSL connection",
                "An error occurred while sending the request", "The operation was canceled",
            };
            foreach (string key in retryable)
                if (error.Contains(key, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        private const int    MaxResultTextChars   = 300_000;            // safety cap of one tool result sent to Gemini
        private const int    CacheMissMinTokens   = 20_000;             // smaller contexts: a cache miss is cheap, do not report it

        /// <summary>Human-readable explanation of a cache miss (shown as a warning in the Gemini chat + written to the log).</summary>
        private static string DescribeCacheMiss(
            int round, int expectedTokens, int cachedTokens, int contextTokens,
            double idleSeconds, int pingsBetween, int newConnections, int retriesOfThisRound)
        {
            string verdict =
                retriesOfThisRound > 0 ? "This call was a re-send after a Google/network error, so the cache entry may never have been written."
              : idleSeconds >= 240     ? "The idle time is close to or over the ~5-minute cache TTL: the entry most likely expired."
              : newConnections > 0     ? "A NEW HTTP connection was opened: the call probably reached a Google server that has no cache entry."
              :                          "Idle time is short and the connection was reused, so this is NOT a TTL or connection problem on our side: " +
                                         "Google evicted the entry or routed the call to a server without it.";

            double pct = expectedTokens > 0 ? 100.0 * cachedTokens / expectedTokens : 0;
            return $"Gemini cache miss in round {round}: read {cachedTokens:N0} of ~{expectedTokens:N0} context tokens from cache ({pct:0}%), " +
                   $"so ~{Math.Max(0, contextTokens - cachedTokens):N0} tokens were billed at the full input price. " +
                   $"Idle since the last cache touch: {idleSeconds:0}s | keep-alive pings in between: {pingsBetween} | " +
                   $"new connections: {newConnections}. {verdict}";
        }

        private static readonly GeminiGenerationConfig Config =
            new(ThinkingLevel: "high", ThinkingSummaries: "auto");

        // ── Public entry points ───────────────────────────────────────────────────

        /// <summary>
        /// Runs every summon_gemini call of ONE model response at the same time (max <see cref="AppConfig.MAX_PARALLEL_SUB_AGENTS"/>
        /// at once). Returns one report per tool_use id. One failing session never stops the others.
        /// </summary>
        public static async Task<Dictionary<string, (bool success, string message)>> RunBatchAsync(
            List<(string id, JsonObject input)> calls,
            IAgentLogger                        logger,
            CancellationToken                   ct)
        {
            int maxParallel = Math.Max(1, AppConfig.MAX_PARALLEL_SUB_AGENTS);
            using var slots = new SemaphoreSlim(maxParallel);

            var tasks = new List<(string id, Task<(bool success, string message)> task)>();
            foreach ((string id, JsonObject input) in calls)
            {
                string task      = input["task"]?.GetValue<string>() ?? string.Empty;
                bool   shell     = GetBool(input, "allow_use_shell");
                bool   mutation  = GetBool(input, "allow_file_mutation");

                tasks.Add((id, Task.Run(async () =>
                {
                    // No free slot: tell the UI this call is QUEUED (its card shows "queued", not a running timer).
                    if (!await slots.WaitAsync(TimeSpan.Zero, ct).ConfigureAwait(false))
                    {
                        try { logger.LogToolQueued(id, true, maxParallel); } catch { /* display only */ }
                        await slots.WaitAsync(ct).ConfigureAwait(false);
                        try { logger.LogToolQueued(id, false, maxParallel); } catch { /* display only */ }
                    }
                    try   { return await RunAsync(task, shell, mutation, logger, ct).ConfigureAwait(false); }
                    finally { slots.Release(); }
                })));
            }

            await Task.WhenAll(tasks.Select(t => t.task)).ConfigureAwait(false);   // each task handles its own errors; only STOP throws

            var reports = new Dictionary<string, (bool success, string message)>(StringComparer.Ordinal);
            foreach (var (id, task) in tasks) reports[id] = task.Result;
            return reports;
        }

        /// <summary>
        /// Runs one Gemini session to its report. Never throws except for STOP (<see cref="OperationCanceledException"/>):
        /// every other problem becomes a failure report.
        /// </summary>
        public static async Task<(bool success, string message)> RunAsync(
            string                    task,
            bool                      allowUseShell,
            bool                      allowFileMutation,
            IAgentLogger              parentLogger,
            CancellationToken         ct,
            GeminiInteractionsClient? client = null)
        {
            if (string.IsNullOrWhiteSpace(task))
                return (false, "Error: 'task' must be a non-empty string.");
            if (string.IsNullOrWhiteSpace(AppConfig.GEMINI_API_KEY))
                return (false, "Error: summon_gemini needs 'gemini_api_key' in Config\\init.ini, but it is empty.");

            bool ownsClient = client == null;
            client ??= new GeminiInteractionsClient();

            try
            {
                IAgentLogger          subLogger;
                IGeminiStreamRenderer renderer;
                try
                {
                    (subLogger, renderer) = parentLogger.BeginGeminiSummon(task, client.Model);
                }
                catch (Exception ex)
                {
                    SessionFileLogger.LogException("summon_gemini: could not open the Gemini session", ex);
                    return (false, $"Error: the Gemini session could not be opened: {ex.Message}");
                }

                bool   success;
                string message;
                try
                {
                    (success, message) = await RunLoopAsync(
                        client, task, allowUseShell, allowFileMutation, subLogger, renderer, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try { parentLogger.EndSubAgentDispatch(subLogger, false, "⏹ Stopped by the user."); } catch { /* never block STOP */ }
                    throw;
                }
                catch (Exception ex)
                {
                    SessionFileLogger.LogException("summon_gemini: Gemini session failed", ex);
                    success = false;
                    message = $"Gemini session failed with an unexpected error: {ex.Message}";
                }

                try { parentLogger.EndSubAgentDispatch(subLogger, success, message); }
                catch (Exception ex) { SessionFileLogger.LogException("summon_gemini: closing the Gemini session failed", ex); }

                return (success, message);
            }
            finally
            {
                if (ownsClient) client.Dispose();
            }
        }

        // ── The loop ──────────────────────────────────────────────────────────────

        private sealed class PendingCall
        {
            public int           Index = -1;
            public string        Id    = string.Empty;
            public string        Name  = string.Empty;
            public StringBuilder Args  = new();
            public bool          ArgsStopped;
        }

        private static async Task<(bool success, string message)> RunLoopAsync(
            GeminiInteractionsClient client,
            string                   task,
            bool                     allowUseShell,
            bool                     allowFileMutation,
            IAgentLogger             log,
            IGeminiStreamRenderer    renderer,
            CancellationToken        ct)
        {
            List<GeminiToolDecl> decls = BuildToolDecls(out JsonArray activeTools);

            JsonArray? previousActive   = ToolRegistry.ActiveTools;
            string?    previousProvider = ToolRegistry.CurrentProvider;
            ToolRegistry.ActiveTools     = activeTools;
            ToolRegistry.CurrentProvider = "Gemini";   // read_video works for Gemini only; this session IS Gemini

            try
            {
                string?    previousId   = null;
                string?    nextText     = BuildFirstPrompt(task);
                JsonArray? nextResults  = null;
                int        nudges       = 0;
                TokenUsage total        = default;
                int        rounds       = 0;
                string     lastAnswer   = string.Empty;
                var        kaState      = new KeepAliveSessionState();
                int        roundRetries = 0;   // automatic retries of the current round (see IsRetryableGeminiError)
                int        prevPromptTokens  = 0;                       // whole context of the last answered round = what this round should read from cache
                int        connsAtPrevRound  = client.ConnectionsOpened;
                int        pingsAtPrevCall   = 0;

                for (int round = 1; round <= AppConfig.MAX_AGENTIC_ROUNDS; round++)
                {
                    ct.ThrowIfCancellationRequested();
                    log.LogRound(round);

                    long prevTouchTs = Volatile.Read(ref kaState.LastTouchTs);   // last request (call or ping) that touched the cache before this one
                    long callStartTs = Stopwatch.GetTimestamp();   // this call (re)starts Google's ~5-minute implicit cache timer
                    Volatile.Write(ref kaState.LastTouchTs, callStartTs);
                    int pingsSincePrevCall = Volatile.Read(ref kaState.PingsTotal) - pingsAtPrevCall;   // keep-alive pings sent since the previous call started
                    pingsAtPrevCall = Volatile.Read(ref kaState.PingsTotal);

                    // Keep a copy of what this round sends, so it can be sent again if Google times out.
                    // (Function results are copied as JSON text, because a JsonNode can be attached to only one parent.)
                    string? roundText        = nextText;
                    string? roundResultsJson = nextResults?.ToJsonString();

                    IAsyncEnumerable<GeminiStreamEvent> stream = nextResults != null
                        ? client.StreamFunctionResultsAsync(nextResults, previousId!, Config, decls, ct)
                        : client.StreamInteractionAsync(nextText!, Config, previousId, decls, ct);

                    // A long model call (thinking_level=high, 20k+ output tokens: 260-400s seen) lets the cache TTL run out
                    // while NOTHING touches it. The ping repeats this call's own input every ~2 min until the stream ends.
                    JsonNode? pingInput = nextResults != null ? (JsonNode)nextResults
                                        : nextText    != null ? (JsonNode?)JsonValue.Create(nextText)
                                        : null;
                    await using GeminiCallKeepAlive? callKeepAlive = (previousId != null && pingInput != null)
                        ? GeminiCallKeepAlive.Start(client, pingInput, previousId, Config, decls, log, kaState, ct)
                        : null;

                    nextText    = null;
                    nextResults = null;

                    string?                 turnId    = null;
                    bool                    needsMore = false;
                    string?                 error     = null;
                    GeminiInteractionUsage? usage     = null;
                    var                     pending   = new List<PendingCall>();
                    var                     stepKind  = new Dictionary<int, string>();
                    var                     stepChars = new Dictionary<int, int>();
                    var                     answerSb  = new StringBuilder();
                    var                     opened    = new HashSet<int>();   // text steps whose UI block is open

                    async Task EmitTextAsync(string textKind, int step, string text)
                    {
                        stepChars[step] = stepChars.GetValueOrDefault(step) + text.Length;
                        bool thought = textKind == "thought";
                        if (opened.Add(step))
                            await (thought ? renderer.OnThoughtStart(step) : renderer.OnAnswerStart(step)).ConfigureAwait(false);
                        if (thought) renderer.OnThoughtDelta(step, text);
                        else
                        {
                            answerSb.Append(text);
                            renderer.OnAnswerDelta(step, text);
                        }
                    }

                    await foreach (GeminiStreamEvent evt in stream.WithCancellation(ct).ConfigureAwait(false))
                    {
                        int idx = evt.StepIndex ?? -1;

                        switch (evt.EventType)
                        {
                            case "interaction.created":
                                turnId = evt.InteractionId;
                                break;

                            case "step.start":
                                stepKind[idx]  = evt.StepType ?? "";
                                stepChars[idx] = 0;
                                if (evt.StepType is "thought" or "model_output")
                                {
                                    // The UI block is opened only when text really arrives (Gemini often sends empty thoughts).
                                    if (!string.IsNullOrEmpty(evt.InitialText))
                                        await EmitTextAsync(evt.StepType, idx, evt.InitialText).ConfigureAwait(false);
                                }
                                else if (evt.StepType == "function_call")
                                {
                                    string initArgs = evt.FunctionCallArgumentsJson is null or "{}" ? "" : evt.FunctionCallArgumentsJson;
                                    pending.Add(new PendingCall
                                    {
                                        Index = idx,
                                        Id    = evt.FunctionCallId   ?? string.Empty,
                                        Name  = evt.FunctionCallName ?? string.Empty,
                                        Args  = new StringBuilder(initArgs),
                                    });
                                    await renderer.OnFunctionCallStart(idx, evt.FunctionCallId ?? "", evt.FunctionCallName ?? "").ConfigureAwait(false);
                                    if (initArgs.Length > 0)
                                        renderer.OnFunctionCallArgumentsDelta(idx, evt.FunctionCallName ?? "", initArgs);
                                }
                                break;

                            case "step.delta":
                                stepKind.TryGetValue(idx, out string? kind);
                                if (evt.TextDelta != null)
                                {
                                    if (kind is "thought" or "model_output")
                                        await EmitTextAsync(kind, idx, evt.TextDelta).ConfigureAwait(false);
                                }
                                else if (evt.ArgumentsDelta != null && kind == "function_call")
                                {
                                    PendingCall? pc = pending.LastOrDefault(p => p.Index == idx);
                                    if (pc != null)
                                    {
                                        pc.Args.Append(evt.ArgumentsDelta);
                                        renderer.OnFunctionCallArgumentsDelta(idx, pc.Name, evt.ArgumentsDelta);
                                    }
                                }
                                break;

                            case "step.stop":
                                stepKind.TryGetValue(idx, out string? stopKind);
                                int chars = stepChars.GetValueOrDefault(idx);
                                if (stopKind == "thought")            { if (opened.Remove(idx)) renderer.OnThoughtStop(idx, chars); }
                                else if (stopKind == "model_output")  { if (opened.Remove(idx)) renderer.OnAnswerStop(idx, chars); }
                                else if (stopKind == "function_call")
                                {
                                    PendingCall? pc = pending.LastOrDefault(p => p.Index == idx);
                                    if (pc != null)
                                    {
                                        pc.ArgsStopped = true;
                                        string a = pc.Args.ToString();
                                        renderer.OnFunctionCallStop(idx, pc.Name, string.IsNullOrWhiteSpace(a) ? "{}" : a);
                                    }
                                }
                                break;

                            case "interaction.completed":
                                turnId    = evt.InteractionId ?? turnId;
                                usage     = evt.Usage;
                                needsMore = evt.Status == "requires_action";
                                break;

                            case "error":
                                error = string.IsNullOrEmpty(evt.Error) ? evt.RawData ?? "(no error detail returned)" : evt.Error;
                                break;
                        }

                        if (error != null) break;   // nothing more to learn from this stream
                    }

                    // A stream that broke in the middle leaves text blocks open in the UI: close them.
                    foreach (int openStep in opened.ToList())
                    {
                        if (stepKind.GetValueOrDefault(openStep) == "thought") renderer.OnThoughtStop(openStep, stepChars.GetValueOrDefault(openStep));
                        else                                                   renderer.OnAnswerStop(openStep, stepChars.GetValueOrDefault(openStep));
                    }

                    if (callKeepAlive != null)
                        total += await callKeepAlive.StopAsync(ct).ConfigureAwait(false);

                    rounds++;
                    if (usage != null)
                    {
                        TokenUsage u = ToTokenUsage(usage);
                        total += u;
                        log.LogTokenUsage(u);

                        // Cache miss detector: the next call must read (about) the whole previous context from cache.
                        int cachedNow = usage.TotalCachedTokens ?? 0;
                        if (round > 1 && prevPromptTokens >= CacheMissMinTokens && cachedNow < prevPromptTokens / 2)
                        {
                            string miss = DescribeCacheMiss(
                                round, prevPromptTokens, cachedNow, usage.TotalInputTokens ?? 0,
                                Stopwatch.GetElapsedTime(prevTouchTs, callStartTs).TotalSeconds,
                                pingsSincePrevCall, client.ConnectionsOpened - connsAtPrevRound, roundRetries);
                            log.LogWarning(miss);
                            SessionFileLogger.Log("GEMINI_CACHE", miss);
                        }
                        prevPromptTokens = usage.TotalInputTokens ?? prevPromptTokens;
                        connsAtPrevRound = client.ConnectionsOpened;
                    }

                    if (answerSb.Length > 0) lastAnswer = answerSb.ToString().Trim();

                    if (error != null)
                    {
                        // Close the cards of function calls that never ran (their UI widgets are still "running").
                        foreach (PendingCall p in pending)
                            if (p.Id.Length > 0) log.LogToolAbandoned(p.Id, "the Gemini call failed before this tool ran.");

                        // Temporary Google/network failure (e.g. "Deadline expired before operation could complete"):
                        // send the SAME round again instead of throwing the whole session away. Nothing of this round
                        // was kept on our side, and its tools never ran, so a repeat is safe.
                        if (IsRetryableGeminiError(error) && roundRetries < MaxRoundRetries && !ct.IsCancellationRequested)
                        {
                            roundRetries++;
                            // Exponential backoff (Google's guidance for DEADLINE_EXCEEDED / 504): 2s, 4s, 8s, 16s, 32s (max 60s),
                            // plus up to 25% random jitter so parallel summons do not all hit Google at the same moment.
                            double baseWait    = Math.Min(RoundRetryBaseDelaySeconds * Math.Pow(2, roundRetries - 1), 60);
                            int    waitSeconds = (int)Math.Round(baseWait * (1.0 + Random.Shared.NextDouble() * 0.25));
                            string shortError = error.Length > 200 ? error[..200] + "…" : error;
                            log.LogWarning($"Gemini call failed ({shortError}) — sending the same round again " +
                                           $"in {waitSeconds}s (retry {roundRetries}/{MaxRoundRetries}).");
                            SessionFileLogger.Log("GEMINI",
                                $"Round {round}: retryable error, retry {roundRetries}/{MaxRoundRetries} in {waitSeconds}s: {error}");

                            await Task.Delay(TimeSpan.FromSeconds(waitSeconds), ct).ConfigureAwait(false);

                            // Restore exactly what this round sent. previousId was not changed by the failed round.
                            nextText    = roundText;
                            nextResults = roundResultsJson != null ? JsonNode.Parse(roundResultsJson)!.AsArray() : null;
                            round--;   // a retry does not use up one of the MAX_AGENTIC_ROUNDS
                            continue;
                        }

                        return (false, $"Gemini call failed: {error}" +
                                       (roundRetries > 0 ? $" (after {roundRetries} automatic retries)" : ""));
                    }
                    roundRetries = 0;   // this round succeeded: the next failure gets a fresh retry budget

                    // ── Gemini answered without calling any tool ──────────────────────────
                    if (!needsMore || pending.Count == 0)
                    {
                        if (turnId == null)
                            return (false, "Gemini returned no interaction id, so the session cannot be continued.");

                        if (++nudges > MaxReportNudges)
                        {
                            return (false,
                                $"Gemini ended its turn {nudges} times without calling the 'report' tool, so it never reported. " +
                                (lastAnswer.Length > 0 ? "Its last text was:\n" + lastAnswer : "It wrote no text."));
                        }

                        log.LogWarning($"Gemini stopped without calling 'report' — reminding it ({nudges}/{MaxReportNudges}).");
                        previousId = turnId;
                        nextText   =
                            "You ended your turn without calling the `report` tool. Nobody can read your text. " +
                            "If the task is finished (or you cannot finish it), call `report` NOW with status " +
                            "'success' or 'failure' and a complete message. If you still have work to do, continue " +
                            "with your tools, and finish by calling `report`.";
                        continue;
                    }

                    if (turnId == null)
                        return (false, "Gemini returned no interaction id, so the session cannot be continued.");

                    // ── Tool calls ────────────────────────────────────────────────────────
                    nudges = 0;
                    var results = new JsonArray();

                    PendingCall? firstUsable = pending.FirstOrDefault(p => p.Id.Length > 0 && p.Name.Length > 0);
                    bool immediateReport = firstUsable != null &&
                                           string.Equals(firstUsable.Name, ReportToolName, StringComparison.Ordinal);

                    var keepAlive = immediateReport
                        ? null
                        : GeminiToolKeepAlive.Start(client, pending, turnId, Config, decls, log, Volatile.Read(ref kaState.LastTouchTs), kaState, ct);

                    try
                    {
                        for (int i = 0; i < pending.Count; i++)
                        {
                            PendingCall call = pending[i];
                            ct.ThrowIfCancellationRequested();
                            if (call.Id.Length == 0 || call.Name.Length == 0) continue;

                            JsonObject args = ParseArgs(call.Args.ToString());
                            string argsJson = args.ToJsonString();

                            log.LogToolCallFull(call.Name, call.Id, argsJson);   // write-ahead: before anything runs
                            log.LogToolCall(call.Name, call.Id, argsJson[..Math.Min(200, argsJson.Length)]);

                            // The end of the session: Gemini reports.
                            if (string.Equals(call.Name, ReportToolName, StringComparison.Ordinal))
                            {
                                (bool ok, string msg) = ParseReport(args);
                                log.LogToolResult(call.Id, "Report received. The Gemini session ends here.");
                                for (int j = i + 1; j < pending.Count; j++)   // calls that came after the report never run
                                    if (pending[j].Id.Length > 0)
                                        log.LogToolAbandoned(pending[j].Id, "the session ended with 'report' before this tool ran.");
                                if (keepAlive != null)
                                    total += await keepAlive.StopAsync(ct).ConfigureAwait(false);
                                if (rounds > 1) log.LogTokenUsage(total, isFinal: true);
                                return (ok, msg);
                            }

                            string? denied = TryDeny(call.Name, allowUseShell, allowFileMutation);
                            if (denied != null)
                            {
                                log.LogToolResult(call.Id, denied);
                                results.Add(GeminiInteractionsClient.BuildFunctionResult(call.Id, call.Name, TextResult(denied)));
                                continue;
                            }

                            ToolRegistry.ProgressSink = m => log.LogToolProgress(call.Name, m);
                            (bool found, object result, bool stopped) exec;
                            try   { exec = await AgenticLoop.ExecuteToolCancellableAsync(call.Name, args, ct).ConfigureAwait(false); }
                            finally { ToolRegistry.ProgressSink = null; }

                            if (exec.stopped) ct.ThrowIfCancellationRequested();

                            if (!exec.found)
                            {
                                string unknown = $"Error: Unknown tool '{call.Name}'. Use only the tools declared to you.";
                                log.LogToolResult(call.Id, unknown);
                                results.Add(GeminiInteractionsClient.BuildFunctionResult(call.Id, call.Name, TextResult(unknown)));
                                continue;
                            }

                            log.LogToolResult(call.Id, exec.result?.ToString() ?? string.Empty);
                            results.Add(GeminiInteractionsClient.BuildFunctionResult(call.Id, call.Name, ToGeminiResult(exec.result)));
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        keepAlive?.CancelImmediate();
                        throw;
                    }
                    finally
                    {
                        if (keepAlive != null && !ct.IsCancellationRequested)
                            total += await keepAlive.StopAsync(ct).ConfigureAwait(false);
                    }

                    if (results.Count == 0)
                        return (false, "Gemini sent tool calls without usable ids or names, so the session cannot continue.");

                    previousId  = turnId;
                    nextResults = results;
                }

                return (false, $"Gemini did not report within {AppConfig.MAX_AGENTIC_ROUNDS} rounds.");
            }
            finally
            {
                ToolRegistry.ActiveTools     = previousActive;
                ToolRegistry.CurrentProvider = previousProvider;
            }
        }

        // ── Cache keep-alive during long tool execution ───────────────────────────

        private sealed class KeepAliveSessionState
        {
            public bool Disabled;
            public int  ConsecutiveClientErrors;

            /// <summary>Stopwatch timestamp of the last request (real call or keep-alive ping) that touched the cached prefix.</summary>
            public long LastTouchTs;

            /// <summary>All keep-alive pings sent in this session (tool phase + long model calls). Only used to explain a cache miss.</summary>
            public int  PingsTotal;
        }

        /// <summary>
        /// Keeps the cache warm while ONE long MODEL CALL is still running (the tool-phase keep-alive below cannot help there).
        /// Real sessions had model calls of 261s, 315s, 340s and 406s (thinking_level=high, 20k+ output tokens); every one was
        /// followed by a total cache miss on the next round (275k-330k tokens billed at full price), because nothing touched the
        /// cache for longer than its TTL. This repeats the SAME input as the running call as a non-stored 1-token ping
        /// (<c>store: false</c>), so the prefix of the running call is read again and its TTL restarts.
        /// </summary>
        private sealed class GeminiCallKeepAlive : IAsyncDisposable
        {
            private readonly GeminiInteractionsClient      _client;
            private readonly JsonNode                      _input;
            private readonly string                        _previousId;
            private readonly GeminiGenerationConfig        _config;
            private readonly IReadOnlyList<GeminiToolDecl> _tools;
            private readonly IAgentLogger                  _log;
            private readonly KeepAliveSessionState         _state;

            private readonly CancellationTokenSource _sleepCts;
            private readonly CancellationTokenSource _pingCts;
            private readonly object                  _lock = new();

            private TokenUsage _usage;
            private int        _pings;
            private bool       _stopped;
            private Task       _loopTask = Task.CompletedTask;

            private GeminiCallKeepAlive(
                GeminiInteractionsClient      client,
                JsonNode                      input,
                string                        previousId,
                GeminiGenerationConfig        config,
                IReadOnlyList<GeminiToolDecl> tools,
                IAgentLogger                  log,
                KeepAliveSessionState         state,
                CancellationToken             outerCt)
            {
                _client     = client;
                _input      = input;
                _previousId = previousId;
                _config     = config;
                _tools      = tools;
                _log        = log;
                _state      = state;
                _sleepCts   = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
                _pingCts    = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
            }

            public static GeminiCallKeepAlive? Start(
                GeminiInteractionsClient      client,
                JsonNode                      input,
                string                        previousId,
                GeminiGenerationConfig        config,
                IReadOnlyList<GeminiToolDecl> tools,
                IAgentLogger                  log,
                KeepAliveSessionState         state,
                CancellationToken             outerCt)
            {
                if (!AppConfig.CACHE_KEEPALIVE || state.Disabled)
                    return null;

                var ka = new GeminiCallKeepAlive(client, input, previousId, config, tools, log, state, outerCt);
                ka._loopTask = Task.Run(() => ka.LoopAsync());
                return ka;
            }

            private async Task LoopAsync()
            {
                try
                {
                    int intervalSeconds = Math.Min(
                        AppConfig.CACHE_KEEPALIVE_INTERVAL_SECONDS,
                        AppConfig.GEMINI_KEEPALIVE_MAX_INTERVAL_SECONDS);
                    int  attempts        = 0;
                    int  failStreak      = 0;   // pings that failed in a row (after the client's own immediate retries)
                    long retryNotBeforeTs = 0;  // after a failure: the earliest time of the next try (short pause, NOT a full interval)

                    while (!_sleepCts.IsCancellationRequested && !_state.Disabled)
                    {
                        double sinceTouch = Stopwatch.GetElapsedTime(Volatile.Read(ref _state.LastTouchTs)).TotalSeconds;
                        double wait       = intervalSeconds - sinceTouch;
                        if (retryNotBeforeTs != 0)
                            wait = Math.Max(wait, -Stopwatch.GetElapsedTime(retryNotBeforeTs).TotalSeconds);
                        if (wait > 0)
                        {
                            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(wait, 0.5, 5.0)), _sleepCts.Token).ConfigureAwait(false);
                            continue;
                        }

                        attempts++;
                        var (u, err, statusCode) = await _client.KeepCacheWarmAsync(
                            _input, _previousId, _config, _tools, _pingCts.Token).ConfigureAwait(false);

                        if (u != null)
                        {
                            // Only a ping that REALLY reached Google counts as "cache touched". A failed ping must not reset
                            // the timer, or the next try would wait a whole interval and the cache could expire meanwhile.
                            Volatile.Write(ref _state.LastTouchTs, Stopwatch.GetTimestamp());
                            failStreak = 0;
                            retryNotBeforeTs = 0;

                            _state.ConsecutiveClientErrors = 0;
                            Interlocked.Increment(ref _state.PingsTotal);
                            TokenUsage tu = ToTokenUsage(u);
                            lock (_lock)
                            {
                                if (!_stopped) { _usage += tu; _pings++; }
                            }
                            try { _log.LogCacheKeepAlive(attempts, true, tu, null); } catch { /* ignore UI error */ }
                        }
                        else if (!_sleepCts.IsCancellationRequested)
                        {
                            if (statusCode is >= 400 and < 500 and not 408 and not 429)
                            {
                                if (++_state.ConsecutiveClientErrors >= 3)
                                    _state.Disabled = true;
                            }
                            // Try again soon: 3 s, 6 s, 12 s ... at most 30 s (the client already retried at once).
                            failStreak++;
                            double pause = Math.Min(3.0 * Math.Pow(2, Math.Min(failStreak - 1, 4)), 30.0);
                            retryNotBeforeTs = Stopwatch.GetTimestamp() + (long)(pause * Stopwatch.Frequency);
                            try { _log.LogCacheKeepAlive(attempts, false, default, err ?? "Gemini keep-alive ping failed"); }
                            catch { /* ignore UI error */ }
                        }
                    }
                }
                catch (OperationCanceledException) { /* call finished or STOP */ }
                catch (Exception ex)
                {
                    try { _log.LogWarning($"[cache keep-alive] Gemini in-call loop stopped: {ex.Message}"); } catch { /* ignore */ }
                }
            }

            /// <summary>The model call has ended: stop pinging and return the tokens the pings used.</summary>
            public async Task<TokenUsage> StopAsync(CancellationToken outerCt)
            {
                bool firstStop;
                lock (_lock)
                {
                    firstStop = !_stopped;
                    _stopped  = true;
                }
                if (!firstStop) return default;

                try { _sleepCts.Cancel(); } catch { }

                // A ping that is in flight right now gets a short window to finish cleanly (its usage is then counted).
                if (!_loopTask.IsCompleted)
                {
                    try { await Task.WhenAny(_loopTask, Task.Delay(TimeSpan.FromSeconds(5), outerCt)).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }

                    try { _pingCts.Cancel(); } catch { }
                    try { await _loopTask.ConfigureAwait(false); } catch { }
                }

                lock (_lock)
                {
                    if (_pings > 0)
                        _log.LogInfo($"[cache keep-alive] {_pings} ping(s) kept the Gemini cache warm during this long model call.");
                    return _usage;
                }
            }

            public ValueTask DisposeAsync()
            {
                lock (_lock) { _stopped = true; }
                try { _sleepCts.Cancel(); } catch { }
                try { _pingCts.Cancel(); }  catch { }
                return ValueTask.CompletedTask;
            }
        }

        /// <summary>
        /// Keeps Google's ~5-minute implicit prompt cache (and the session's proxy/TLS tunnel) warm while a long tool
        /// (e.g. inline_python running cmake/ctest, or a wide search_in_dir) executes.
        /// Mirrors <see cref="CacheKeepAlive"/> for Claude, using non-stored Interactions API pings (<c>store: false</c>,
        /// <c>max_output_tokens: 1</c>, identical thinking config + tool schemas).
        /// </summary>
        private sealed class GeminiToolKeepAlive
        {
            /// <summary>Fast tools (1-5s) finish right away and let the real next round refresh the cache itself.</summary>
            private const double MinToolRunBeforePingSeconds = 10.0;

            private readonly GeminiInteractionsClient      _client;
            private readonly JsonArray                     _placeholderResults;
            private readonly string                        _turnId;
            private readonly GeminiGenerationConfig        _config;
            private readonly IReadOnlyList<GeminiToolDecl> _tools;
            private readonly IAgentLogger                  _log;
            private readonly KeepAliveSessionState         _sessionState;
            private readonly long                          _toolPhaseStartTs;

            private readonly CancellationTokenSource _sleepCts;
            private readonly CancellationTokenSource _pingCts;
            private readonly object                  _lock = new();

            private long       _lastTouchTs;
            private TokenUsage _usage;
            private int        _pings;
            private bool       _stopped;
            private Task       _loopTask = Task.CompletedTask;

            private GeminiToolKeepAlive(
                GeminiInteractionsClient      client,
                JsonArray                     placeholderResults,
                string                        turnId,
                GeminiGenerationConfig        config,
                IReadOnlyList<GeminiToolDecl> tools,
                IAgentLogger                  log,
                long                          lastTouchTs,
                KeepAliveSessionState         sessionState,
                CancellationToken             outerCt)
            {
                _client             = client;
                _placeholderResults = placeholderResults;
                _turnId             = turnId;
                _config             = config;
                _tools              = tools;
                _log                = log;
                _lastTouchTs        = lastTouchTs;
                _sessionState       = sessionState;
                _toolPhaseStartTs   = Stopwatch.GetTimestamp();
                _sleepCts           = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
                _pingCts            = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
            }

            public static GeminiToolKeepAlive? Start(
                GeminiInteractionsClient      client,
                List<PendingCall>             pending,
                string                        turnId,
                GeminiGenerationConfig        config,
                IReadOnlyList<GeminiToolDecl> tools,
                IAgentLogger                  log,
                long                          lastTouchTs,
                KeepAliveSessionState         sessionState,
                CancellationToken             outerCt)
            {
                if (!AppConfig.CACHE_KEEPALIVE || sessionState.Disabled)
                    return null;

                var placeholders = new JsonArray();
                foreach (PendingCall p in pending)
                {
                    if (p.Id.Length > 0 && p.Name.Length > 0)
                        placeholders.Add(GeminiInteractionsClient.BuildFunctionResult(p.Id, p.Name, TextResult(".")));
                }
                if (placeholders.Count == 0)
                    return null;

                var ka = new GeminiToolKeepAlive(
                    client, placeholders, turnId, config, tools, log, lastTouchTs, sessionState, outerCt);
                ka._loopTask = Task.Run(() => ka.LoopAsync());
                return ka;
            }

            private async Task LoopAsync()
            {
                try
                {
                    int intervalSeconds = Math.Min(
                        AppConfig.CACHE_KEEPALIVE_INTERVAL_SECONDS,
                        AppConfig.GEMINI_KEEPALIVE_MAX_INTERVAL_SECONDS);
                    int  attempts         = 0;
                    int  failStreak       = 0;   // pings that failed in a row (after the client's own immediate retries)
                    long retryNotBeforeTs = 0;   // after a failure: earliest time of the next try (short pause, NOT a full interval)

                    while (!_sleepCts.IsCancellationRequested && !_sessionState.Disabled)
                    {
                        double toolElapsed = Stopwatch.GetElapsedTime(_toolPhaseStartTs).TotalSeconds;
                        double sinceTouch  = Stopwatch.GetElapsedTime(Volatile.Read(ref _lastTouchTs)).TotalSeconds;
                        double wait        = Math.Max(MinToolRunBeforePingSeconds - toolElapsed, intervalSeconds - sinceTouch);
                        if (retryNotBeforeTs != 0)
                            wait = Math.Max(wait, -Stopwatch.GetElapsedTime(retryNotBeforeTs).TotalSeconds);

                        if (wait > 0)
                        {
                            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(wait, 0.5, 5.0)), _sleepCts.Token).ConfigureAwait(false);
                            continue;
                        }

                        attempts++;
                        var (u, err, statusCode) = await _client.KeepCacheWarmAsync(
                            _placeholderResults, _turnId, _config, _tools, _pingCts.Token).ConfigureAwait(false);

                        if (u != null)
                        {
                            // Only a ping that REALLY reached Google counts as "cache touched". A failed ping must not reset
                            // the timer, or the next try would wait a whole interval and the cache could expire meanwhile.
                            long touchedAt = Stopwatch.GetTimestamp();
                            Volatile.Write(ref _lastTouchTs, touchedAt);
                            Volatile.Write(ref _sessionState.LastTouchTs, touchedAt);   // shared: the in-call keep-alive and the miss detector read it
                            Interlocked.Increment(ref _sessionState.PingsTotal);
                            failStreak       = 0;
                            retryNotBeforeTs = 0;
                        }

                        if (_sleepCts.IsCancellationRequested) break;

                        if (u != null)
                        {
                            _sessionState.ConsecutiveClientErrors = 0;
                            TokenUsage tu = ToTokenUsage(u);
                            lock (_lock)
                            {
                                if (!_stopped) { _usage += tu; _pings++; }
                            }
                            try { _log.LogCacheKeepAlive(attempts, true, tu, null); } catch { /* ignore UI error */ }
                        }
                        else
                        {
                            if (statusCode is >= 400 and < 500 and not 408 and not 429)
                            {
                                if (++_sessionState.ConsecutiveClientErrors >= 3)
                                    _sessionState.Disabled = true;
                            }
                            // Try again soon: 3 s, 6 s, 12 s ... at most 30 s (the client already retried at once).
                            failStreak++;
                            double pause = Math.Min(3.0 * Math.Pow(2, Math.Min(failStreak - 1, 4)), 30.0);
                            retryNotBeforeTs = Stopwatch.GetTimestamp() + (long)(pause * Stopwatch.Frequency);
                            try { _log.LogCacheKeepAlive(attempts, false, default, err ?? "Gemini keep-alive ping failed"); }
                            catch { /* ignore UI error */ }
                        }
                    }
                }
                catch (OperationCanceledException) { /* tool phase finished or STOP */ }
                catch (Exception ex)
                {
                    try { _log.LogWarning($"[cache keep-alive] Gemini loop stopped: {ex.Message}"); } catch { /* ignore */ }
                }
            }

            public void CancelImmediate()
            {
                lock (_lock) { _stopped = true; }
                try { _sleepCts.Cancel(); } catch { }
                try { _pingCts.Cancel(); }  catch { }
            }

            public async Task<TokenUsage> StopAsync(CancellationToken outerCt)
            {
                bool firstStop;
                lock (_lock)
                {
                    firstStop = !_stopped;
                    _stopped  = true;
                }
                if (!firstStop) return default;

                try { _sleepCts.Cancel(); } catch { }

                // If a ping HTTP call is currently in flight, give it a brief window to finish cleanly before cancelling.
                if (!_loopTask.IsCompleted)
                {
                    try
                    {
                        Task grace = Task.Delay(TimeSpan.FromSeconds(5), outerCt);
                        await Task.WhenAny(_loopTask, grace).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { }

                    try { _pingCts.Cancel(); } catch { }
                    try { await _loopTask.ConfigureAwait(false); } catch { }
                }

                try { _sleepCts.Dispose(); } catch { }
                try { _pingCts.Dispose(); }  catch { }

                lock (_lock)
                {
                    if (_pings > 0)
                        _log.LogInfo($"[cache keep-alive] {_pings} ping(s) kept the Gemini cache warm during this tool phase.");
                    return _usage;
                }
            }
        }

        // ── Prompt / tools ────────────────────────────────────────────────────────

        private static string BuildFirstPrompt(string task) =>
            "───── SUB AGENT SUMMON ─────\n" +
            "You are Gemini. You were summoned by Claude (the main agent) as a SUB AGENT to accomplish EXACTLY ONE task " +
            "on Claude's behalf. Rules:\n" +
            "1. Do exactly the task below. No tangents, no unrelated exploration.\n" +
            "2. You cannot see Claude's conversation. Everything you know is in the task text.\n" +
            "3. Nobody can answer questions — never ask anything back. Make reasonable assumptions and go on.\n" +
            "4. Use only the tools declared to you. If a tool says it is not allowed, do NOT try to work around it.\n" +
            "5. You MUST finish by calling the `report` tool, exactly once, as your LAST action: status = 'success' or " +
            "'failure' (also use 'failure' for partial results, and say what is missing), message = a COMPLETE summary " +
            "(what you did, what you found or changed, exact file paths, anything Claude needs next). " +
            "Text you write outside `report` is never read by anyone.\n\n" +
            "YOUR TASK:\n" + task + "\n───── END SUMMON ─────";

        /// <summary>Gemini's function declarations (whitelist from ToolRegistry + local report) and the matching Claude-style array for ToolRegistry.ActiveTools.</summary>
        private static List<GeminiToolDecl> BuildToolDecls(out JsonArray activeTools)
        {
            var decls = new List<GeminiToolDecl>();
            activeTools = new JsonArray();

            foreach (string name in AllowedTools)
            {
                JsonObject? entry = ToolRegistry.TryGetSchemaEntry(name);
                if (entry == null) continue;   // not in this build (e.g. inline_python in the co-worker build)

                JsonObject schema = (JsonObject)(entry["input_schema"]?.DeepClone() ?? new JsonObject { ["type"] = "object" });
                if (schema["required"] is JsonArray req && req.Count == 0) schema.Remove("required");   // some schema validators reject an empty list

                decls.Add(new GeminiToolDecl(name, entry["description"]?.GetValue<string>() ?? "", schema));
                activeTools.Add(entry);
            }

            decls.Add(new GeminiToolDecl(
                ReportToolName,
                "Finish your task. Call this exactly once, as your very LAST action. It ends the session and sends your " +
                "message back to Claude. Nothing else you write is ever read.",
                new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["status"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["enum"] = new JsonArray { "success", "failure" },
                            ["description"] = "'success' if the task is fully done. 'failure' if it failed or is only partly done.",
                        },
                        ["message"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "Complete summary for Claude: what you did, what you found or changed, exact file paths.",
                        },
                    },
                    ["required"] = new JsonArray { "status", "message" },
                }));

            return decls;
        }

        private static string? TryDeny(string toolName, bool allowUseShell, bool allowFileMutation)
        {
            if (!AllowedTools.Contains(toolName, StringComparer.Ordinal))
                return $"Error: '{toolName}' is not one of your tools. Use only the tools declared to you.";

            if (!allowUseShell && string.Equals(toolName, ShellLikeTool, StringComparison.Ordinal))
                return $"Error: you (a summoned Gemini) are not allowed to use '{toolName}' — this summon was not given " +
                       "'allow_use_shell: true', so running code is disabled for you.";

            if (!allowFileMutation && ToolRegistry.IsFileMutating(toolName))
                return $"Error: you (a summoned Gemini) are not allowed to use '{toolName}' — this summon was not given " +
                       "'allow_file_mutation: true', so tools that create/modify/delete/move files or folders are disabled for you.";

            return null;
        }

        // ── Small helpers ─────────────────────────────────────────────────────────

        private static JsonObject ParseArgs(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
            try { return JsonNode.Parse(text) as JsonObject ?? new JsonObject(); }
            catch { return new JsonObject(); }
        }

        private static (bool success, string message) ParseReport(JsonObject args)
        {
            string status  = args["status"]?.ToString().Trim() ?? "";
            string message = args["message"]?.ToString().Trim() ?? "";

            bool success = string.Equals(status, "success", StringComparison.OrdinalIgnoreCase);
            if (!success && !string.Equals(status, "failure", StringComparison.OrdinalIgnoreCase))
                message = $"(Gemini reported an invalid status '{status}' — treated as failure.) {message}";
            if (message.Length == 0)
                message = "(Gemini sent an empty report message.)";
            return (success, message);
        }

        private static JsonObject TextResult(string text) => new() { ["result"] = text };

        private static bool TryNumber(JsonNode? node, out double value)
        {
            value = 0;
            return node is JsonValue v && v.TryGetValue(out value);
        }

        private static string SecondsText(double seconds) =>
            seconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "s";

        /// <summary>
        /// Tool result (string / JsonNode from the shared tool implementations) → what Gemini's function_result expects.
        /// Claude-style image / video blocks become Gemini image / video blocks.
        /// </summary>
        private static JsonNode ToGeminiResult(object? result)
        {
            if (result is JsonArray blocks)
            {
                var arr = new JsonArray();
                foreach (JsonNode? b in blocks)
                {
                    string? type = b?["type"]?.GetValue<string>();
                    if (type == "image")
                    {
                        arr.Add(new JsonObject
                        {
                            ["type"]      = "image",
                            ["mime_type"] = b?["source"]?["media_type"]?.GetValue<string>() ?? "image/png",
                            ["data"]      = b?["source"]?["data"]?.GetValue<string>() ?? "",
                        });
                    }
                    else if (type == "video")
                    {
                        // read_video: Files API uri or inline base64 fallback. fps / clip become the Interactions "processing" object (static mode).
                        JsonNode? src     = b?["source"];
                        string?   srcType = src?["type"]?.GetValue<string>();
                        string    mime    = src?["media_type"]?.GetValue<string>() ?? "video/mp4";
                        if (mime == "video/quicktime") mime = "video/mov";   // the spelling the Interactions API lists for .mov

                        var video = new JsonObject
                        {
                            ["type"]      = "video",
                            ["mime_type"] = mime,
                        };
                        if (srcType == "base64")
                            video["data"] = src?["data"]?.GetValue<string>() ?? "";
                        else
                            video["uri"]  = src?["uri"]?.GetValue<string>() ?? "";

                        var processing = new JsonObject { ["type"] = "static" };
                        if (TryNumber(src?["fps"],              out double fps))   processing["fps"]          = fps;
                        if (TryNumber(src?["start_offset_sec"], out double start)) processing["start_offset"] = SecondsText(start);
                        if (TryNumber(src?["end_offset_sec"],   out double end))   processing["end_offset"]   = SecondsText(end);
                        if (processing.Count > 1) video["processing"] = processing;

                        arr.Add(video);
                    }
                    else if (type == "text")
                    {
                        arr.Add(new JsonObject { ["type"] = "text", ["text"] = b?["text"]?.GetValue<string>() ?? "" });
                    }
                    else if (b != null)
                    {
                        arr.Add(new JsonObject { ["type"] = "text", ["text"] = b.ToJsonString() });
                    }
                }
                return arr;
            }

            if (result is JsonObject obj) return obj.DeepClone();

            string text = result?.ToString() ?? string.Empty;
            if (text.Length > MaxResultTextChars)
                text = text[..MaxResultTextChars] + $"\n… [cut: {text.Length - MaxResultTextChars:N0} more characters. Read a smaller part.]";
            return TextResult(text);
        }

        /// <summary>
        /// Gemini usage → <see cref="TokenUsage"/>: "input" is the WHOLE context, so uncached input is input − cached;
        /// output includes the thinking tokens (they are billed as output).
        /// </summary>
        private static TokenUsage ToTokenUsage(GeminiInteractionUsage u) => new()
        {
            InputTokens          = u.UncachedInputTokens ?? 0,
            OutputTokens         = (u.TotalOutputTokens ?? 0) + (u.TotalThoughtTokens ?? 0),
            CacheReadInputTokens = u.TotalCachedTokens ?? 0,
        };

        private static bool GetBool(JsonObject input, string key)
        {
            if (input[key] is not JsonValue v) return false;
            if (v.TryGetValue(out bool b)) return b;
            if (v.TryGetValue(out string? s)) return bool.TryParse(s?.Trim(), out bool p) ? p : s?.Trim() == "1";
            return false;
        }
    }
}
