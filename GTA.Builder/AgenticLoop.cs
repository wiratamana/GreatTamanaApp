using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GTA.Core;
using GTA.Tools;

namespace GTA.Builder
{
    public static class AgenticLoop
    {
        /// <summary>
        /// Runs one user turn (many rounds). STOP-safe: whatever moment <paramref name="ct"/> is cancelled
        /// (thinking, streaming, a tool running, waiting in a pause), the history is left VALID and the next
        /// turn of the same chat can continue. See <see cref="ConversationHistoryRepair"/>.
        ///
        /// RESUME (after a pause that was saved to disk): <paramref name="resumeTurn"/> = true means the history already
        /// holds the user prompt (and everything the turn did so far), so NO new user message is added.
        /// <paramref name="startRound"/> is the round that was about to start. When the pause happened in the middle of a
        /// Sub Agent dispatch, <paramref name="resumeDispatch"/> carries the tool results already produced in that round
        /// and the state of every Sub Agent; the loop then continues that tool phase instead of calling the model.
        /// </summary>
        public static async Task RunAsync(
            RunSettings          settings,
            JsonArray            tools,
            IAgentLogger         logger,
            IStreamRenderer      renderer,
            JsonArray?           conversationHistory = null,
            CancellationToken    ct                  = default,
            ILlmClient?          llmClient           = null,
            IPromptInjectionQueue? injectionQueue     = null,
            bool                 resumeTurn          = false,
            int                  startRound          = 1,
            DispatchResumeState? resumeDispatch      = null)
        {
            var messages = conversationHistory ?? new JsonArray();
            try
            {
                await RunLoopAsync(settings, tools, logger, renderer, messages, ct, llmClient, injectionQueue,
                        resumeTurn, startRound, resumeDispatch)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The loop was cut at an arbitrary point. Close the history cleanly, THEN let the stop go up.
                ConversationHistoryRepair.CloseInterruptedTurn(messages, logger);
                throw;
            }
        }

        private static async Task RunLoopAsync(
            RunSettings          settings,
            JsonArray            tools,
            IAgentLogger         logger,
            IStreamRenderer      renderer,
            JsonArray            messages,
            CancellationToken    ct,
            ILlmClient?          llmClient,
            IPromptInjectionQueue? injectionQueue,
            bool                 resumeTurn,
            int                  startRound,
            DispatchResumeState? resumeDispatch)
        {
            ILlmClient client = llmClient ?? new ClaudeClient();

            // CACHE RULE: the system prompt must be byte-identical on every call, also after an app restart + resume.
            // It must NOT contain the clock (a new second = a new prefix = the whole cache is written again).
            // The clock goes into the user message of a NEW turn instead. That message is saved in the history,
            // so a resumed turn (no new user message) sends exactly the same bytes as before.
            string effectiveSystemPrompt = BuildEnrichedSystemPrompt(settings.SystemPrompt);
            if (!resumeTurn)
            {
                string promptWithClock = AddClockToPrompt(settings.Prompt);
                if (settings.Files.Count == 0)
                    messages.Add(MessageBuilder.MakeUserMessage(promptWithClock));
                else
                    messages.Add(MessageBuilder.MakeUserMessageWithFiles(
                        promptWithClock, settings.Files, logger));
            }
            // The history of an earlier turn may be broken: the user pressed STOP in the middle of a tool call,
            // the app was killed mid-turn, or the chat was saved by an older version. Heal it BEFORE the first
            // API call. Without this, every call of the chat fails with HTTP 400.
            // NOT when resuming inside a tool phase: then the last assistant message has tool calls that are
            // answered a moment later, and the repair would wrongly fill them with "stopped" results.
            if (resumeDispatch == null)
                ConversationHistoryRepair.Repair(messages, logger);

            ToolRegistry.ActiveTools     = tools;
            ToolRegistry.CurrentProvider = client.ProviderName;   // read_video works for "Gemini" only
            var sessionUsage = new TokenUsage();   // accumulated across all rounds

            bool reachedNaturalStop = false;

            int contextLengthRollbackCount = 0;
            const int MaxContextLengthRollbacks = 5;

            // CONTEXT SHRINK (see ContextShrink): the tool is in the tool array from the START of the turn (never added later: that
            // would change the tools part of the prompt cache). Without it (hosts that do not offer it) nothing of this happens.
            bool canShrink                = ToolArrayHas(tools, ContextShrink.ToolName);
            // Read back from the HISTORY (a notice that was sent already, a shrink that happened), not from memory: a resumed turn
            // or a new turn of the same chat must not forget it.
            int  shrinkSuggestAt          = ContextShrink.SuggestThresholdFromHistory(messages);   // the prompt size that triggers the next notice
            bool suggestShrinkNextRound   = false;
            int  lastPromptTokens         = 0;                                          // size of the last model call's prompt
            int ghostRetries = 0;   // consecutive responses that held ONLY non-existent tool calls

            bool resumingToolPhase = resumeDispatch != null;
            DispatchResumeState? roundResumeState = null;

            for (int round = Math.Max(1, startRound); round <= AppConfig.MAX_AGENTIC_ROUNDS; round++)
            {
                ct.ThrowIfCancellationRequested();

                JsonArray blocks;
                string    stopReason;
                long      callStartTs = Stopwatch.GetTimestamp();

                if (resumingToolPhase)
                {
                    // RESUME in the middle of a round's tool phase (the pause came while Sub Agents were running).
                    // The assistant message with the tool calls is already the last message of the history. Do not
                    // call the model again: go straight to the tool phase and finish it.
                    resumingToolPhase = false;
                    roundResumeState  = resumeDispatch;
                    stopReason = "tool_use";
                    blocks     = (messages.Count > 0 ? (messages[^1] as JsonObject)?["content"] as JsonArray : null)
                                 ?? new JsonArray();
                    injectionQueue?.OnRoundFence(round);
                    // No LogRound / info line here: the host keeps writing into the SAME round row and bubble, and shows
                    // its own "▶ Resumed" widget. A second "round N" row would be a duplicate.
                }
                else
                {
                injectionQueue?.OnRoundFence(round);   // the host remembers it: a resume continues from this round

                if (injectionQueue != null)
                    await WaitWhilePausedAsync(logger, ct, injectionQueue, injectionQueue.OnMainFenceHold, injectionQueue);

                if (injectionQueue != null)
                {
                    List<PendingInjection> injections = injectionQueue.DrainPending();
                    if (injections.Count > 0)
                        ApplyPendingInjections(messages, tools, injections, logger);
                }
                // CONTEXT SHRINK notice (see ContextShrink): the last call was 500,000+ tokens. Added to the last user message (the tool
                // results), like a 💉 injection. That message is new, so the prompt cache before it is not touched.
                if (suggestShrinkNextRound)
                {
                    suggestShrinkNextRound = false;
                    if (FeatureFlags.ContextShrinkEnabled)
                        ContextShrink.AppendTextToLastUserMessage(messages, ContextShrink.BuildSuggestion(lastPromptTokens));
                    logger.LogInfo($"✂ The context is about {lastPromptTokens:N0} tokens. The agent was advised to call context_shrink.");
                }
                // CLEAR OLD TOOL RESULTS (Settings switch, OFF by default, see OldToolResultClearer): when the context is big, the text
                // of the old tool results (not the newest ones) becomes a short placeholder. This edits the MIDDLE of the history, so
                // the prompt cache is written once again by the call below. That is why it only runs for a big context and only when
                // a big batch can be cleared. The size is the last call's prompt; at the first round of a turn (no call yet) it is an estimate.
                if (FeatureFlags.ClearOldToolResultsEnabled)
                {
                    try
                    {
                        int contextSize = lastPromptTokens > 0 ? lastPromptTokens : OldToolResultClearer.EstimateTokens(messages);
                        if (contextSize >= FeatureFlags.ClearOldToolResultsThresholdTokens &&
                            OldToolResultClearer.TryClear(
                                messages,
                                AppConfig.TOOL_RESULT_CLEAR_KEEP_LAST,
                                AppConfig.TOOL_RESULT_CLEAR_MIN_RESULT_CHARS,
                                AppConfig.TOOL_RESULT_CLEAR_MIN_TOTAL_CHARS,
                                out int clearedResults,
                                out long clearedChars))
                        {
                            logger.LogInfo($"🧹 Context is about {contextSize:N0} tokens. Cleared {clearedResults} old tool result(s) " +
                                           $"(about {clearedChars * 2 / 7:N0} tokens saved, the newest {AppConfig.TOOL_RESULT_CLEAR_KEEP_LAST} are kept). " +
                                           "The next call writes the prompt cache once again.");
                        }
                    }
                    catch (Exception ex)
                    {
                        // Never stop a turn because of this optimisation.
                        logger.LogWarning($"Clearing old tool results failed and was skipped: {ex.Message}");
                    }
                }



                logger.LogRound(round);

                int effectiveMaxTokens = settings.MaxTokens;

                // Shrink every image that is too big for the API (it refuses the WHOLE request for one bad image).
                GTA.Tools.Impl.Common.ImageHistoryGuard.ShrinkOversizedImages(messages, logger);

                callStartTs = Stopwatch.GetTimestamp();   // this call (re)starts the 5-minute cache timer

                // LONG THINKING: a call can run longer than the 5-minute cache lifetime (real case: 5 min 34 s of thinking). Then
                // the cache this call wrote at its start is already dead when the next round begins, and the whole history is
                // written again. While the call runs, a background loop sends a tiny ping (only after
                // CACHE_KEEPALIVE_INTERVAL_SECONDS without a touch, so a normal call never causes one).
                var callKeepAlive = CallCacheKeepAlive.Start(
                    client, messages, tools, effectiveSystemPrompt, settings.Thinking, settings.Effort, logger);
                JsonObject? resp;
                try
                {
                    resp = await client.CallAsync(
                        messages,
                        tools,
                        effectiveSystemPrompt,
                        effectiveMaxTokens,
                        settings.Thinking,
                        settings.Effort,
                        settings.Debug,
                        logger,
                        renderer,
                        ct);
                }
                finally
                {
                    // Waits until the ping loop is gone, so it never reads the history while it is changed below.
                    sessionUsage += await callKeepAlive.StopAsync();
                }

                // STOP during the model call (thinking / streaming): do not treat it as "call failed" (null) and do not
                // use a half or finished answer. Nothing of this round is in the history yet, so it stays valid.
                ct.ThrowIfCancellationRequested();

                if (resp == null)
                {
                    if (logger.LastCallExceededContextLength
                        && contextLengthRollbackCount < MaxContextLengthRollbacks
                        && RollBackBloatingRound(messages, logger,
                               contextLengthRollbackCount + 1, MaxContextLengthRollbacks))
                    {
                        contextLengthRollbackCount++;
                        logger.LastCallExceededContextLength = false; // consumed
                        continue; // retry immediately with the rolled-back history
                    }

                    if (logger.LastCallExceededContextLength)
                    {
                        logger.LogError(contextLengthRollbackCount >= MaxContextLengthRollbacks
                            ? $"Context-length rollback budget exhausted " +
                              $"({MaxContextLengthRollbacks} attempt(s)) — the conversation keeps " +
                              "re-bloating past the model's context window even after rolling back " +
                              "each time. Giving up this turn."
                            : "The very first turn's prompt/attachments alone already exceed the " +
                              "model's context window — there is no previous round to roll back " +
                              "to. Reduce the prompt size or attached file(s) and try again.");
                    }
                    // The call failed for good and there is no answer. No exception is thrown here, so tell the host
                    // explicitly (journal + LastTurnHadError); otherwise the turn looks like a clean finish.
                    logger.LogTurnFailed(logger.LastCallExceededContextLength
                        ? "The prompt exceeds the model's context window and could not be recovered (see the ERROR line above)."
                        : "The model call failed after all retries (see the ERROR line above). The turn ended without an answer.");
                    return;
                }

                if (round > 1)
                    RedactProcessedImages(messages, settings.EvidenceDir);

                TokenUsage roundUsage = ReadUsage(resp, client.ModelName);
                sessionUsage += roundUsage;

                // CONTEXT SHRINK notice: the prompt of this call (uncached input + cache read + cache write) is the size of the
                // context. The first time it reaches the limit, the NEXT round starts with a notice. If the agent ignores it, the
                // notice comes again only after the prompt grew by CONTEXT_SHRINK_RESUGGEST_STEP more tokens.
                lastPromptTokens = roundUsage.InputTokens + roundUsage.CacheReadInputTokens + roundUsage.CacheCreationInputTokens;
                if (canShrink && FeatureFlags.ContextShrinkEnabled && lastPromptTokens >= shrinkSuggestAt)
                {
                    suggestShrinkNextRound = true;
                    shrinkSuggestAt        = lastPromptTokens + AppConfig.CONTEXT_SHRINK_RESUGGEST_STEP;
                }
                logger.LogTokenUsage(roundUsage);

                stopReason = resp["stop_reason"]?.GetValue<string>() ?? "unknown";
                blocks     = resp["content"]?.AsArray() ?? new JsonArray();

                // GHOST TOOL CALLS: the model sometimes calls a tool that does not exist anywhere (not loaded AND
                // not in the registry). Such a call is removed from the response BEFORE it enters the history, so
                // the model never sees it (see StripGhostToolCalls for why this is safe for the API).
                if (stopReason == "tool_use")
                {
                    if (ghostRetries < MaxGhostRetries)
                    {
                        List<string> dropped = StripGhostToolCalls(blocks, logger);
                        if (dropped.Count > 0 && !ContainsToolUse(blocks))
                        {
                            // Nothing real is left to run. Throw the whole response away and ask again,
                            // exactly as if the model had never produced it.
                            ghostRetries++;
                            logger.LogWarning(
                                $"Model called non-existent tool(s): {string.Join(", ", dropped)}. " +
                                $"Dropped from history, asking the model again ({ghostRetries}/{MaxGhostRetries}).");
                            continue;
                        }
                    }
                    ghostRetries = 0;   // real progress, or the retry budget is used up (then the explicit error below is sent)
                }

                messages.Add(new JsonObject
                {
                    ["role"]    = "assistant",
                    ["content"] = blocks.DeepClone(),
                });
                }   // end of "normal round start" (model call). A resumed tool phase skips all of it.

                if (stopReason != "tool_use")
                {
                    logger.LogStopReason(stopReason);
                    // EVERY finished turn gets its "Session total" row (and its line in token_costs.txt), also a one-round turn
                    // (a plain answer without tools). It used to be sent only for 2+ rounds, so those turns showed no total
                    // and their cost was missing from the daily cost sum.
                    if (round > 1 || HasUsage(sessionUsage))
                        logger.LogTokenUsage(sessionUsage, isFinal: true);
                    reachedNaturalStop = true;
                    break;
                }

                // ── CONTEXT SHRINK (see ContextShrink) ──────────────────────────────────────────
                // The agent called context_shrink with a handover. The tool body is never run: the loop replaces the whole history by
                // one message (handover + the original words) INSTEAD of the tool phase. Any other tool call of this response is
                // not run (its result would be thrown away with the old history anyway). Tool array and system prompt are not
                // touched, so that part of the prompt cache stays valid. Switched off in Settings = the call is refused below.
                if (canShrink && FeatureFlags.ContextShrinkEnabled && roundResumeState == null &&
                    ContextShrink.TryFindValidCall(blocks, out string shrinkId, out JsonObject shrinkInput, out string shrinkHandover))
                {
                    lastPromptTokens = PerformContextShrink(
                        messages, blocks, shrinkId, shrinkInput, shrinkHandover, lastPromptTokens, round, logger);
                    shrinkSuggestAt        = FeatureFlags.ContextShrinkThresholdTokens;   // armed again for the next time
                    suggestShrinkNextRound = false;
                    continue;
                }



                using IDisposable ledgerScope = FileViewLedger.BeginScope();

                // On a resume inside the tool phase, the results already produced before the pause are used again.
                DispatchResumeState? roundResume = roundResumeState;
                roundResumeState = null;
                var toolResults = roundResume != null ? roundResume.ToolResults : new JsonArray();

                var answeredIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (JsonNode? r in toolResults)
                    if (r?["tool_use_id"]?.GetValue<string>() is string aid) answeredIds.Add(aid);

                // AUTO-DETECT "Claude waits for Gemini": this response has a summon_gemini call that still has no result.
                // Gemini sessions often run an hour or more, so the keep-alive switches to its 1-hour mode (see CacheKeepAlive).
                // Any other tool phase stays on the normal 5-minute pings.
                bool waitingForGemini = false;
                foreach (JsonNode? wb in blocks)
                {
                    if (wb?["type"]?.GetValue<string>() == "tool_use" &&
                        string.Equals(wb["name"]?.GetValue<string>(), GeminiSummon.ToolName, StringComparison.OrdinalIgnoreCase) &&
                        wb["id"]?.GetValue<string>() is string wid && !answeredIds.Contains(wid))
                    {
                        waitingForGemini = true;
                        break;
                    }
                }

                // A long tool (cmake, tests, long CLI) must not let the 5-minute prompt cache expire.
                // Normal short tools never cause a ping. Stopped + billed after the tool loop below.
                using CacheKeepAlive keepAlive = CacheKeepAlive.Start(
                    client, messages, tools, effectiveSystemPrompt,
                    settings.Thinking, settings.Effort, logger, callStartTs,
                    waitingForGemini);

                // Parallel Sub Agents: reports of this response's dispatch calls (filled by the first dispatch call),
                // and the dispatch calls whose write-ahead log was already written early.
                var dispatchReports       = new Dictionary<string, (bool success, string message)>(StringComparer.Ordinal);
                var preLoggedDispatchIds  = new HashSet<string>(StringComparer.Ordinal);
                // summon_gemini: same idea. The FIRST summon call of this response runs ALL summon calls together.
                var summonReports         = new Dictionary<string, (bool success, string message)>(StringComparer.Ordinal);
                var preLoggedSummonIds    = new HashSet<string>(StringComparer.Ordinal);
                try
                {
                foreach (JsonNode? block in blocks)
                {
                    ct.ThrowIfCancellationRequested();

                    if (block?["type"]?.GetValue<string>() != "tool_use") continue;

                    string id    = block["id"]!.GetValue<string>();
                    string name  = block["name"]!.GetValue<string>();
                    var    input = block["input"]!.AsObject();
                    // Resume: this call already has its result (it ran before the pause). Do not run it again.
                    if (answeredIds.Contains(id)) continue;

                    // A dispatch call that was already logged (write-ahead) by an earlier dispatch call of the same batch.
                    if (!preLoggedDispatchIds.Contains(id) && !preLoggedSummonIds.Contains(id))
                    {
                        string inputJson = input.ToJsonString();
                        logger.LogToolCallFull(name, id, inputJson); // write-ahead: before anything runs
                        logger.LogToolCall(name, id, inputJson[..Math.Min(200, inputJson.Length)]);
                    }

                    if (string.Equals(name, "dispatch_sub_agent", StringComparison.OrdinalIgnoreCase))
                    {
                        // PARALLEL SUB AGENTS: the FIRST dispatch call of this response starts ALL dispatch calls of
                        // the response together and waits until every one of them has reported (or failed).
                        // The later dispatch calls then just pick up their report from dispatchReports.
                        if (!dispatchReports.TryGetValue(id, out (bool success, string message) report))
                        {
                            var batch = new List<(string id, JsonObject input)>();
                            foreach (JsonNode? b in blocks)
                            {
                                if (!IsDispatchBlock(b)) continue;

                                string   bid    = b!["id"]!.GetValue<string>();
                                string   bname  = b["name"]!.GetValue<string>();
                                JsonObject bin  = b["input"]!.AsObject();
                                batch.Add((bid, bin));

                                if (bid != id)
                                {
                                    // Write-ahead for the others now, because they start now (not when the loop reaches them).
                                    preLoggedDispatchIds.Add(bid);
                                    string bJson = bin.ToJsonString();
                                    logger.LogToolCallFull(bname, bid, bJson);
                                    logger.LogToolCall(bname, bid, bJson[..Math.Min(200, bJson.Length)]);
                                }
                            }

                            logger.LogInfo(batch.Count == 1
                                ? "🤖 Dispatched a Sub Agent to work on a task. This chat waits for its report. " +
                                  "A pause (⏸ Pause) is respected: the Sub Agent holds before its next round, " +
                                  "and this chat holds before ITS next round."
                                : $"🤖 Dispatched {batch.Count} Sub Agents IN PARALLEL (max {AppConfig.MAX_PARALLEL_SUB_AGENTS} at the same time, " +
                                  "the rest wait for a free slot). This chat waits until ALL of them have reported. " +
                                  "A pause (⏸ Pause) is respected by every Sub Agent.");

                            // A Sub Agent with start_new = false copies the parent history and keeps that cache warm itself
                            // (pinned breakpoint), so no pings are needed meanwhile. A Sub Agent with start_new = true does NOT
                            // touch the parent's history cache (it only shares tools + system prompt), so if ANY Sub Agent of the
                            // batch is start_new, the keep-alive pings must go on for the parent's history.
                            bool allShareHistory = true;
                            foreach (var batchEntry in batch)
                                if (GetOptionalBoolInput(batchEntry.input, "start_new", true)) { allShareHistory = false; break; }

                            Dictionary<string, (bool success, string message)> batchReports;
                            TokenUsage batchUsage;
                            using (allShareHistory ? keepAlive.Suspend() : null)
                            {
                                (batchReports, batchUsage) = await RunDispatchBatchAsync(
                                    batch, messages, tools, client, settings, effectiveSystemPrompt,
                                    logger, renderer, ct, injectionQueue, toolResults, roundResume,
                                    depth: 1, owner: null, ownerAllowUseShell: true, ownerAllowFileMutation: true,
                                    midGate: null)
                                    .ConfigureAwait(false);
                            }

                            // SESSION TOTAL = this chat + every Sub Agent + every Worker of every Sub Agent. Each Sub Agent's
                            // usage already holds its own Workers. The host also gets it now (not only in the final row), so a
                            // pause that is saved later does not lose it (see IAgentLogger.LogDispatchedUsage).
                            sessionUsage += batchUsage;
                            logger.LogDispatchedUsage(batchUsage);

                            foreach (var kv in batchReports) dispatchReports[kv.Key] = kv.Value;
                            report = dispatchReports[id];

                            logger.LogInfo(batch.Count == 1
                                ? "🤖 Sub Agent reported back."
                                : $"🤖 All {batch.Count} Sub Agents reported back.");
                        }

                        string reportPreview = $"[Sub Agent {(report.success ? "SUCCESS" : "FAILURE")}] {report.message}";
                        logger.LogToolResult(id, reportPreview);

                        toolResults.Add(new JsonObject
                        {
                            ["type"]        = "tool_result",
                            ["tool_use_id"] = id,
                            ["content"]     = ToolRegistry.ToContentNode(reportPreview),
                        });
                        continue;
                    }
                    if (string.Equals(name, GeminiSummon.ToolName, StringComparison.OrdinalIgnoreCase))
                    {
                        // SUMMON GEMINI: like dispatch_sub_agent, the FIRST summon call of this response starts ALL summon
                        // calls of the response together and waits until every Gemini session has reported (or failed).
                        // No keepAlive.Suspend here: Gemini does not touch Claude's prompt cache, so the keep-alive pings
                        // must go on while Claude waits.
                        if (!summonReports.TryGetValue(id, out (bool success, string message) summonReport))
                        {
                            var summonBatch = new List<(string id, JsonObject input)>();
                            foreach (JsonNode? b in blocks)
                            {
                                if (b?["type"]?.GetValue<string>() != "tool_use" ||
                                    !string.Equals(b["name"]?.GetValue<string>(), GeminiSummon.ToolName, StringComparison.OrdinalIgnoreCase))
                                    continue;

                                string     bid = b["id"]!.GetValue<string>();
                                JsonObject bin = b["input"]!.AsObject();
                                if (answeredIds.Contains(bid)) continue;
                                summonBatch.Add((bid, bin));

                                if (bid != id)
                                {
                                    // Write-ahead for the others now, because they start now.
                                    preLoggedSummonIds.Add(bid);
                                    string bJson = bin.ToJsonString();
                                    logger.LogToolCallFull(GeminiSummon.ToolName, bid, bJson);
                                    logger.LogToolCall(GeminiSummon.ToolName, bid, bJson[..Math.Min(200, bJson.Length)]);
                                }
                            }

                            logger.LogInfo(summonBatch.Count == 1
                                ? "✨ Summoned Gemini to work on a task. This chat waits for its report."
                                : $"✨ Summoned {summonBatch.Count} Gemini sessions IN PARALLEL (max {AppConfig.MAX_PARALLEL_SUB_AGENTS} at the same time). " +
                                  "This chat waits until ALL of them have reported.");

                            Dictionary<string, (bool success, string message)> batchReports =
                                await GeminiSummon.RunBatchAsync(summonBatch, logger, ct).ConfigureAwait(false);

                            foreach (var kv in batchReports) summonReports[kv.Key] = kv.Value;
                            summonReport = summonReports[id];

                            logger.LogInfo(summonBatch.Count == 1
                                ? "✨ Gemini reported back."
                                : $"✨ All {summonBatch.Count} Gemini sessions reported back.");
                        }

                        string summonPreview = $"[Gemini {(summonReport.success ? "SUCCESS" : "FAILURE")}] {summonReport.message}";
                        logger.LogToolResult(id, summonPreview);

                        toolResults.Add(new JsonObject
                        {
                            ["type"]        = "tool_result",
                            ["tool_use_id"] = id,
                            ["content"]     = ToolRegistry.ToContentNode(summonPreview),
                        });
                        continue;
                    }
                    if (string.Equals(name, ContextShrink.ToolName, StringComparison.OrdinalIgnoreCase))
                    {
                        // A VALID context_shrink call never gets here (it is handled before the tool phase, see CONTEXT SHRINK
                        // above). This is the refusal: a handover that is missing / too short (or the tool is not in this run).
                        string refusal = ContextShrink.BuildRefusal(toolInThisRun: canShrink, enabledInSettings: FeatureFlags.ContextShrinkEnabled);
                        logger.LogToolResult(id, refusal);
                        toolResults.Add(MessageBuilder.MakeTextToolResult(id, refusal));
                        continue;
                    }


                    ToolRegistry.ProgressSink = msg => logger.LogToolProgress(name, msg);
                    (bool found, object result, bool stopped) execResult;
                    try
                    {
                        // Runs the tool on its own thread and waits for it OR for STOP, whichever comes first.
                        execResult = await ExecuteToolCancellableAsync(name, input, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        ToolRegistry.ProgressSink = null;
                    }
                    var (found, result, stopped) = execResult;

                    if (!found)
                    {
                        logger.LogError($"Unknown tool: {name}");
                        toolResults.Add(MessageBuilder.MakeTextToolResult(
                            id, UnknownToolMessage(name)));
                        continue;
                    }

                    string preview = result?.ToString() ?? string.Empty;
                    logger.LogToolResult(id, preview);

                    toolResults.Add(new JsonObject
                    {
                        ["type"]        = "tool_result",
                        ["tool_use_id"] = id,
                        ["content"]     = ToolRegistry.ToContentNode(result),
                    });

                    // STOP arrived while this tool ran. Its (partial / "stopped") result is saved above.
                    // Now leave the loop: the catch below answers every tool call that did not run.
                    if (stopped) ct.ThrowIfCancellationRequested();
                }
                }
                catch (OperationCanceledException)
                {
                    // STOP in the middle of a tool phase. The assistant message with ALL its tool_use blocks is already
                    // in the history, so EVERY tool_use needs a tool_result now, or the next call of this chat fails.
                    // Real results of tools that already finished are kept. The others get a "stopped" result.
                    keepAlive.Stop();
                    CompleteInterruptedToolResults(blocks, toolResults, logger);
                    messages.Add(new JsonObject { ["role"] = "user", ["content"] = toolResults });
                    throw;
                }
                sessionUsage += keepAlive.Stop();   // cost of the cache keep-alive pings (0 when no tool ran long)
                messages.Add(new JsonObject { ["role"] = "user", ["content"] = toolResults });
            }

            if (!reachedNaturalStop)
            {
                logger.LogWarning(
                    $"Agentic loop reached the maximum of {AppConfig.MAX_AGENTIC_ROUNDS} " +
                    "rounds without the model reaching a natural stop. Aborting to " +
                    "prevent a runaway/looping session from consuming unbounded memory " +
                    "and tokens.");
                logger.LogTokenUsage(sessionUsage, isFinal: true);
            }
        }

        // ── Parallel Sub Agents (and their Workers: 2 levels) ───────────────────────────
        //
        //   Level 0   main chat / Task step     (RunLoopAsync)
        //   Level 1   Sub Agent                 (RunDispatchedSubAgentAsync, depth = 1)  — may dispatch Workers
        //   Level 2   Worker                    (RunDispatchedSubAgentAsync, depth = 2)  — can NOT dispatch
        //
        // Both levels use the SAME code: a Sub Agent dispatches its Workers exactly like the main chat dispatches Sub Agents
        // (parallel batch, pause / resume, STOP, twin chat in the sidebar). Token usage flows UP the tree:
        // Worker → Sub Agent (ChildrenUsage) → main chat (session total).

        private static bool IsDispatchBlock(JsonNode? block) =>
            block?["type"]?.GetValue<string>() == "tool_use" &&
            string.Equals(block["name"]?.GetValue<string>(), "dispatch_sub_agent", StringComparison.OrdinalIgnoreCase);

        private static bool ToolArrayHas(JsonArray tools, string toolName)
        {
            foreach (JsonNode? t in tools)
                if (string.Equals(t?["name"]?.GetValue<string>(), toolName, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        /// <summary>
        /// Runs ONE context shrink on <paramref name="messages"/> (the history of the main chat, a Sub Agent or a Worker), IN PLACE.
        /// See <see cref="ContextShrink"/> for the whole flow and for why nothing depends on memory. Returns a rough token count
        /// of the new history.
        /// </summary>
        private static int PerformContextShrink(
            JsonArray    messages,
            JsonArray    blocks,
            string       shrinkId,
            JsonObject   shrinkInput,
            string       handover,
            int          beforeTokens,
            int          round,
            IAgentLogger logger)
        {
            string shrinkJson = shrinkInput.ToJsonString();
            logger.LogToolCallFull(ContextShrink.ToolName, shrinkId, shrinkJson);   // write-ahead: saves the OLD history one last time
            logger.LogToolCall(ContextShrink.ToolName, shrinkId, shrinkJson[..Math.Min(200, shrinkJson.Length)]);

            foreach (JsonNode? skipped in blocks)
            {
                if (skipped?["type"]?.GetValue<string>() != "tool_use") continue;
                string skippedId = skipped["id"]!.GetValue<string>();
                if (skippedId == shrinkId) continue;
                logger.LogToolAbandoned(skippedId,
                    "skipped: context_shrink replaces the whole history, so no other call of this response is run.");
            }

            // The original words are read from the OLD history, so the text is built BEFORE the history is replaced.
            string newHistoryText = ContextShrink.BuildNewHistoryText(messages, handover);
            ContextShrink.ReplaceHistory(messages, MessageBuilder.MakeUserMessage(AddClockToPrompt(newHistoryText)));

            int afterTokens = ContextShrink.EstimateTokens(newHistoryText);
            string sizes = beforeTokens > 0 ? $"{beforeTokens:N0} → ~{afterTokens:N0} tokens" : $"now ~{afterTokens:N0} tokens";
            string shrinkResult =
                $"✂ Context shrunk: {sizes}. Continuing from round {round + 1} " +
                "with a fresh history (the handover brief + the original words of the user). The history before this point is gone.";
            logger.LogToolResult(shrinkId, shrinkResult);   // the tool card in the chat window is the "context shrunk" marker

            // Save the chat NOW (new history + the marker card): the file on disk must never be the old, huge state.
            logger.CheckpointHistory("context shrunk");
            return afterTokens;
        }


        /// <summary>"Sub Agent" for depth 1, "Worker" for depth 2 (the level of the agent that is meant).</summary>
        private static string AgentRoleName(int depth) => depth >= MaxSubAgentDepth ? "Worker" : "Sub Agent";

        private static bool HasUsage(TokenUsage u) =>
            u.InputTokens > 0 || u.OutputTokens > 0 || u.CacheCreationInputTokens > 0 || u.CacheReadInputTokens > 0;

        /// <summary>
        /// Runs EVERY dispatch_sub_agent call of ONE model response at the same time and waits until all of them
        /// are done (success, failure or error). Returns one report per tool_use id, and the token usage of ALL agents of
        /// the batch (each one counts its own calls AND its own Workers).
        ///
        /// Rules:
        ///   - At most <see cref="AppConfig.MAX_PARALLEL_SUB_AGENTS"/> run at once (per batch). The others wait for a free slot.
        ///   - The dispatcher's history is NOT changed while the batch runs. Every agent gets its own copy.
        ///   - One agent that fails never kills the others. It only gives a "failure" report.
        ///   - STOP cancels all of them. Every twin session is closed before the stop goes up.
        ///   - PAUSE: every agent holds before its next round (see <see cref="LiveSubAgent"/>). The batch is registered
        ///     so the host can save it and a later run can continue it: for the main chat's batch in its
        ///     <see cref="DispatchTracker"/>, for the batch of a Sub Agent in <see cref="LiveSubAgent.Nested"/> of that Sub Agent.
        ///     <paramref name="resume"/> carries the state of every agent (queued / running with its history / done).
        ///   - RIGHTS: a Worker never gets more rights than the Sub Agent that dispatches it. "allow_use_shell" and
        ///     "allow_file_mutation" of a Worker are only honored when the Sub Agent has them itself.
        /// </summary>
        /// <param name="depth">Level of the agents created here: 1 = Sub Agents (dispatched by the main chat), 2 = Workers.</param>
        /// <param name="owner">The Sub Agent that dispatches these Workers (null for the main chat's own batch).</param>
        /// <param name="rootGate">The pause / inject gate of the MAIN chat (the user's ⏸ Pause lives there).</param>
        /// <param name="midGate">For Workers: the gate of the Sub Agent's own session (its 💉 Inject hold). Null for Sub Agents.</param>
        private static async Task<(Dictionary<string, (bool success, string message)> reports, TokenUsage usage)> RunDispatchBatchAsync(
            List<(string id, JsonObject input)> dispatches,
            JsonArray              messages,
            JsonArray              tools,
            ILlmClient             client,
            RunSettings            settings,
            string                 systemPrompt,
            IAgentLogger           logger,
            IStreamRenderer        renderer,
            CancellationToken      ct,
            IPromptInjectionQueue? rootGate,
            JsonArray              toolResults,
            DispatchResumeState?   resume,
            int                    depth,
            LiveSubAgent?          owner,
            bool                   ownerAllowUseShell,
            bool                   ownerAllowFileMutation,
            IPromptInjectionQueue? midGate)
        {
            // One snapshot, taken on this thread. Each agent clones from it, so no two threads
            // ever read the live dispatcher history at the same time.
            var messagesSnapshot = (JsonArray)messages.DeepClone();
            var toolsSnapshot    = (JsonArray)tools.DeepClone();

            // WORKERS (depth 2) may run on a cheaper model than the chat that dispatched them (Claude: AppConfig.WORKER_MODEL).
            // Sub Agents (depth 1) always run on the same client as the main chat.
            // Only a FRESH Worker (start_new = true, the default) gets the cheaper model: it starts a new conversation, so
            // nothing of the Sub Agent's history or prompt cache is needed. A Worker with start_new = false COPIES the Sub
            // Agent's history (its thinking blocks are signed by the Sub Agent's model) and keeps the Sub Agent's cache warm
            // (pinned breakpoint, see RunDispatchedSubAgentAsync). Both only work on the SAME model, so it stays on it.
            ILlmClient? workerClient = depth >= MaxSubAgentDepth ? client.CreateWorkerClient() : null;
            int maxParallel = Math.Max(1, AppConfig.MAX_PARALLEL_SUB_AGENTS);
            using var slots = new SemaphoreSlim(maxParallel);

            var resumedById = new Dictionary<string, LiveSubAgent>(StringComparer.Ordinal);
            if (resume != null)
                foreach (LiveSubAgent a in resume.Agents) resumedById[a.DispatchId] = a;

            // A Worker can not get a right its Sub Agent does not have (no privilege escalation through dispatching).
            bool clampShell    = owner != null && !ownerAllowUseShell;
            bool clampMutation = owner != null && !ownerAllowFileMutation;
            bool clampedAny    = false;

            var agents = new List<LiveSubAgent>();
            foreach ((string id, JsonObject input) in dispatches)
            {
                if (resumedById.TryGetValue(id, out LiveSubAgent? previous))
                {
                    agents.Add(previous);   // continues where it was paused (or is already done)
                    continue;
                }

                bool wantShell    = GetOptionalBoolInput(input, "allow_use_shell", false);
                bool wantMutation = GetOptionalBoolInput(input, "allow_file_mutation", false);
                if ((wantShell && clampShell) || (wantMutation && clampMutation)) clampedAny = true;

                agents.Add(new LiveSubAgent
                {
                    DispatchId        = id,
                    Task              = input["task"]?.GetValue<string>() ?? string.Empty,
                    AllowUseShell     = wantShell && !clampShell,
                    AllowFileMutation = wantMutation && !clampMutation,
                    StartNew          = GetOptionalBoolInput(input, "start_new", true),
                });
            }

            if (clampedAny)
                logger.LogWarning(
                    $"A {AgentRoleName(depth)} asked for more rights than its dispatcher has " +
                    $"(shell: {(ownerAllowUseShell ? "yes" : "no")}, file changes: {(ownerAllowFileMutation ? "yes" : "no")}). " +
                    "It only gets the rights its dispatcher has itself.");

            DispatchTracker? tracker = owner == null ? rootGate?.DispatchTracker : null;
            tracker?.Begin(toolResults, agents, maxParallel);
            if (owner != null)
                owner.Nested = new DispatchResumeState { ToolResults = toolResults, Agents = agents };   // the host's pause tracker reads it
            try
            {
                var running = new List<(string id, Task<(bool success, string message)> task)>();
                foreach (LiveSubAgent live in agents)
                {
                    Task<(bool success, string message)> t;
                    if (live.State == LiveSubAgent.StateDone)
                    {
                        // Finished before the pause: its report is all that is needed.
                        t = Task.FromResult((live.Success, live.Message ?? string.Empty));
                    }
                    else
                    {
                        LiveSubAgent captured     = live;
                        ILlmClient   agentClient  = workerClient != null && live.StartNew ? workerClient : client;
                        t = Task.Run(() => RunOneParallelSubAgentAsync(
                            captured, messagesSnapshot, toolsSnapshot, agentClient, settings, systemPrompt,
                            logger, renderer, slots, ct, rootGate, depth, midGate));
                    }
                    running.Add((live.DispatchId, t));
                }

                // Every task handles its own errors (see RunOneParallelSubAgentAsync). Only STOP can make WhenAll throw,
                // and it throws AFTER all tasks ended, so every twin session is already closed at that point.
                await Task.WhenAll(running.ConvertAll(r => r.task)).ConfigureAwait(false);

                var reports = new Dictionary<string, (bool success, string message)>(StringComparer.Ordinal);
                foreach ((string id, Task<(bool success, string message)> task) in running)
                    reports[id] = task.Result;

                // Everything the agents of this batch cost: their own calls + their own Workers (also what they used before a pause).
                TokenUsage total = default;
                foreach (LiveSubAgent a in agents) total += a.TotalUsage;

                return (reports, total);
            }
            finally
            {
                tracker?.End();
                if (owner != null) owner.Nested = null;
            }
        }

        private static async Task<(bool success, string message)> RunOneParallelSubAgentAsync(
            LiveSubAgent           live,
            JsonArray              messagesSnapshot,
            JsonArray              toolsSnapshot,
            ILlmClient             client,
            RunSettings            settings,
            string                 systemPrompt,
            IAgentLogger           logger,
            IStreamRenderer        renderer,
            SemaphoreSlim          slots,
            CancellationToken      ct,
            IPromptInjectionQueue? parentGate,
            int                    depth,
            IPromptInjectionQueue? midGate)
        {
            string role = AgentRoleName(depth);

            // STOP while queued -> OperationCanceledException, no slot taken.
            // No free slot: tell the UI this call is QUEUED (its card shows "queued", not a running timer).
            if (!await slots.WaitAsync(TimeSpan.Zero, ct).ConfigureAwait(false))
            {
                int max = Math.Max(1, AppConfig.MAX_PARALLEL_SUB_AGENTS);
                try { logger.LogToolQueued(live.DispatchId, true, max); } catch { /* display only */ }
                await slots.WaitAsync(ct).ConfigureAwait(false);
                try { logger.LogToolQueued(live.DispatchId, false, max); } catch { /* display only */ }
            }
            try
            {
                // Has a slot now. (A queued agent that is still waiting is never counted as "running".)
                bool resuming = live.Messages != null;   // it was paused in the middle of its work: continue it
                live.State = LiveSubAgent.StateRunning;

                IAgentLogger? subLogger = null;
                try
                {
                    IStreamRenderer subRenderer;
                    (subLogger, subRenderer) = resuming && !string.IsNullOrEmpty(live.TwinSessionId)
                        ? logger.ResumeSubAgentDispatch(live.TwinSessionId!, live.Task, client.ModelName, renderer)
                        : logger.BeginSubAgentDispatch(live.Task, client.ModelName, renderer);
                    live.TwinSessionId = subLogger.SessionId ?? live.TwinSessionId;

                    bool   success;
                    string message;
                    try
                    {
                        (success, message) = await RunDispatchedSubAgentAsync(
                            messagesSnapshot, toolsSnapshot, live.Task, client, settings, systemPrompt,
                            subLogger, subRenderer, live.AllowUseShell, live.AllowFileMutation, ct, parentGate, live,
                            depth, midGate)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // STOP while this agent works: close its twin chat (it must not stay "running" forever).
                        try { logger.EndSubAgentDispatch(subLogger, false, "⏹ Stopped by the user."); } catch { /* never block the stop */ }
                        throw;
                    }

                    logger.EndSubAgentDispatch(subLogger, success, message);
                    live.Success = success;
                    live.Message = message;
                    live.State   = LiveSubAgent.StateDone;
                    return (success, message);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Any other problem (UI, logger, ...) only fails THIS agent. The others keep running.
                    SessionFileLogger.LogException($"Parallel {role} failed outside its own loop", ex);
                    string msg = $"{role} failed with an unexpected error: {ex.Message}";
                    if (subLogger != null)
                    {
                        try { logger.EndSubAgentDispatch(subLogger, false, msg); } catch { /* ignore */ }
                    }
                    live.Success = false;
                    live.Message = msg;
                    live.State   = LiveSubAgent.StateDone;
                    return (false, msg);
                }
            }
            finally
            {
                live.AtFence = false;
                slots.Release();
            }
        }

        // ── The text injected into EVERY dispatched agent ───────────────────────────────

        /// <summary>
        /// Injected automatically into every Sub Agent (level 1): tells it that it may dispatch Workers.
        /// It goes into the dispatch MESSAGE (the first user message of the agent), NOT into the system prompt: the system
        /// prompt is part of the prompt-cache prefix and must stay byte-identical (see the CACHE RULE in RunLoopAsync).
        /// </summary>
        private static readonly string SubAgentWorkersNote =
            "WORKERS — YOU CAN DISPATCH HELPERS: you have the tool dispatch_sub_agent. Use it to dispatch a WORKER. " +
            "A Worker is a fresh agent (same tools; on a smaller, cheaper model, so give it simple, well-defined jobs) that does EXACTLY ONE self-contained task and sends back " +
            "only a final report. Use Workers for GRUNT WORK, so your own context stays small and focused: reading or " +
            "searching many files, repetitive checks, collecting facts, big reads, independent side-quests. " +
            $"Several dispatch_sub_agent calls in the SAME response run IN PARALLEL (at most {AppConfig.MAX_PARALLEL_SUB_AGENTS} at once).\n" +
            "RULES FOR WORKERS: (1) There are only 2 levels. A Worker can NOT dispatch anything itself. " +
            "(2) A Worker knows ONLY the text of its 'task' (start_new = true, the default), so write a COMPLETE brief: goal, " +
            "full file paths, constraints, exact output format. (3) A Worker never gets more rights than you have: " +
            "'allow_use_shell' / 'allow_file_mutation' are only honored if YOU were given them. " +
            "(4) Parallel Workers must be fully independent, and never give two of them 'allow_file_mutation: true' on the same " +
            "file or folder. (5) YOU stay responsible for the result: read every Worker report, check it, and do not paste " +
            "it blindly into your own report. (6) Do NOT dispatch a Worker for a tiny job you can do with one or two tool " +
            "calls yourself. Every Worker costs tokens (they are all counted in your session total).";

        /// <summary>Injected into a Sub Agent while the "Workers" feature is turned OFF in Settings.</summary>
        private const string WorkersOffNote =
            "NO WORKERS: the user turned the Workers feature OFF in the app. dispatch_sub_agent is blocked for you. " +
            "Do the task yourself with your own tools.";

        /// <summary>Injected automatically into every Worker (level 2): it is the deepest level.</summary>
        private const string WorkerNote =
            "YOU ARE A WORKER — the deepest level (Sub Agent → Worker). You can NOT dispatch any other agent: " +
            "dispatch_sub_agent is blocked for you and this can not be changed. Do the task yourself with your own tools. " +
            "Your final report goes to the Sub Agent that dispatched you (not to the user), who will read it and " +
            "decide what to do with it. You can only use the rights (shell / file changes) that this dispatch gave you.";

        /// <summary>The first user message of a dispatched agent: the rules, the nesting note, and the task.</summary>
        private static string BuildDispatchMessage(string task, bool startNew, int depth)
        {
            bool   isWorker = depth >= MaxSubAgentDepth;
            string role     = AgentRoleName(depth);
            string header   = isWorker ? "───── 🧰 WORKER DISPATCH ─────" : "───── 🤖 SUB AGENT DISPATCH ─────";

            string historyNote = startNew
                ? $"You are a FRESH {role}. You can NOT see the conversation of the agent that dispatched you: " +
                  "you only know what is written in YOUR TASK below. If the task points to files, read them yourself.\n\n"
                : string.Empty;

            return
                header + "\n" +
                historyNote +
                $"You have been dispatched, as a {role}, to accomplish EXACTLY one task, " +
                "described below. You are STRICTLY PROHIBITED from doing anything outside this " +
                "task — no tangents, no unrelated exploration, and no asking anything back (there " +
                "is nobody available to answer you — make reasonable assumptions and proceed). " +
                "When you are done — whether you fully succeeded, partially succeeded, or could " +
                "not complete it at all — you MUST end your turn with a normal, PLAIN TEXT reply " +
                "(do NOT call any tool as your final action) formatted EXACTLY like this, as the " +
                "very last thing you write:\n\n" +
                "STATUS: success (or STATUS: failure)\n" +
                "MESSAGE: <a complete summary of what you did, found, or concluded>\n\n" +
                "RULES FOR THE FINAL REPLY: (1) Put the COMPLETE report INSIDE the MESSAGE field, after " +
                "\"MESSAGE:\". If the task asks for a report with sections, ALL sections go after \"MESSAGE:\". " +
                "(2) NEVER write \"the report is above\", \"see above\" or \"in the text above\". The reader " +
                "gets only your final reply, not your earlier rounds, so a pointer to earlier text is " +
                "worthless. (3) If the task says \"final answer = the report only\", that report is the " +
                "MESSAGE. Still start the reply with the STATUS line. " +
                "Text you wrote in earlier rounds (next to tool calls) is NOT delivered.\n\n" +
                (isWorker ? WorkerNote : FeatureFlags.WorkersEnabled ? SubAgentWorkersNote : WorkersOffNote) + "\n\n" +
                "YOUR TASK:\n" + (startNew ? AddClockToPrompt(task) : task) + "\n───── END DISPATCH ─────";
        }

        /// <summary>
        /// The loop of ONE dispatched agent: a Sub Agent (<paramref name="depth"/> = 1) or a Worker (depth = 2).
        /// A Sub Agent may dispatch Workers itself (they run as a nested batch, see <see cref="RunDispatchBatchAsync"/>).
        /// A Worker may not. Token usage is kept in <paramref name="live"/> (SelfUsage / ChildrenUsage), so the dispatcher
        /// can add it to ITS total, also after a pause + app restart.
        /// </summary>
        private static async Task<(bool success, string message)> RunDispatchedSubAgentAsync(
            JsonArray         realMessages,
            JsonArray         realTools,
            string            task,
            ILlmClient        client,
            RunSettings       settings,
            string            parentSystemPrompt,
            IAgentLogger      subLogger,
            IStreamRenderer   subRenderer,
            bool              allowUseShell,
            bool              allowFileMutation,
            CancellationToken ct,
            IPromptInjectionQueue? parentGate = null,
            LiveSubAgent?     live = null,
            int               depth = 1,
            IPromptInjectionQueue? midGate = null)
        {
            live ??= new LiveSubAgent { Task = task, AllowUseShell = allowUseShell, AllowFileMutation = allowFileMutation };

            string role = AgentRoleName(depth);

            // RESUME: the agent was paused earlier (maybe before an app restart). Its history, tools and round
            // were saved in 'live'. Everything is continued from there; nothing is rebuilt.
            bool resuming = live.Messages != null;

            JsonArray subMessages;
            JsonArray subTools;

            if (resuming)
            {
                subMessages = live.Messages!;
                subTools    = live.Tools ?? (JsonArray)realTools.DeepClone();
            }
            else
            {
                subMessages = new JsonArray();

                // START NEW (start_new = true, the default): the agent does NOT get the dispatcher's history. It begins from
                // scratch with only the dispatch message. It still gets the same system prompt and the same tools as the
                // dispatcher, so the cached prefix (tools + system prompt) is shared and is a cache READ, not
                // a new cache write. No message is shared, so no pin breakpoint is set.
                // START NEW = false: the agent copies the whole dispatcher history (old behaviour, see below).
                bool startNew = live.StartNew;

                if (!startNew)
                {
                    for (int i = 0; i < realMessages.Count - 1; i++)
                        subMessages.Add(realMessages[i]?.DeepClone());

                    // CACHE KEEP-WARM: pin a prompt-cache breakpoint on the LAST message that is shared with the
                    // dispatcher (index Count-2 of its history; its last message is the dispatch
                    // tool_use, which the agent does not copy). Every request of the agent then re-touches this
                    // cache entry, so the dispatcher's history does not hit the 5-minute TTL while the agent works.
                    // The dispatcher's next request (after the report) finds this entry by its 20-block look-back.
                    int sharedLast = realMessages.Count - 2;
                    if (sharedLast >= 0 &&
                        subMessages[sharedLast] is JsonObject pinMsg &&
                        pinMsg["role"]?.GetValue<string>() == "user")
                    {
                        pinMsg[AzureApiClient.CachePinKey] = true;
                    }
                }

                // The text also tells a Sub Agent that it may dispatch Workers, and a Worker that it may not (see BuildDispatchMessage).
                subMessages.Add(new JsonObject
                {
                    ["role"]    = "user",
                    ["content"] = BuildDispatchMessage(task, startNew, depth),
                });

                subTools = new JsonArray();
                foreach (JsonNode? t in realTools)
                    subTools.Add(t?.DeepClone());
            }

            // Visible to the host's pause tracker (see DispatchTracker): while this agent holds at its fence,
            // these two are a complete, untouched picture of it.
            live.Messages = subMessages;
            live.Tools    = subTools;

            // PAUSED WHILE WAITING FOR WORKERS: the history ends with the assistant message whose dispatch calls were running.
            // The loop skips the model call of that round and continues its tool phase (see the resume branch below).
            DispatchResumeState? pendingNested = resuming ? live.Nested : null;
            live.Nested = null;
            if (pendingNested != null &&
                !(subMessages.Count > 0 && (subMessages[^1] as JsonObject)?["role"]?.GetValue<string>() == "assistant"))
            {
                pendingNested = null;   // saved state does not fit the history: fall back to a normal round
            }

            // CONTEXT SHRINK (see ContextShrink): works for a Sub Agent / Worker too. The tool is in its tool array when the main
            // chat had it. When the next notice is due is read back from this agent's HISTORY (also right after a pause + restart).
            bool canShrinkSub             = ToolArrayHas(subTools, ContextShrink.ToolName);
            int  shrinkSuggestAt          = ContextShrink.SuggestThresholdFromHistory(subMessages);
            bool suggestShrinkNextRound   = false;
            int  lastPromptTokens         = 0;
            bool resumingToolPhase = pendingNested != null;


            // A Worker on the cheaper model (see AppConfig.WORKER_MODEL) thinks with a LOWER effort than the chat (AppConfig.WORKER_EFFORT).
            // With the chat's high effort it spent all 128,000 output tokens on thinking about one detail (8+ minutes), then ended
            // without any text or tool call.
            // A Task step can choose the effort of its Sub Agents and Workers (settings.SubAgentEffort / WorkerEffort, Claude only).
            // Thinking / effort are part of the prompt-cache key, so the keep-alive pings below use these same values.
            bool   isWorkerDepth = depth >= MaxSubAgentDepth;
            bool   onWorkerModel = isWorkerDepth &&
                                   string.Equals(client.ModelName, AppConfig.WORKER_MODEL, StringComparison.OrdinalIgnoreCase);
            string subThinking   = settings.Thinking;
            string subEffort     = isWorkerDepth
                ? (client is ClaudeClient && !string.IsNullOrEmpty(settings.WorkerEffort)
                    ? settings.WorkerEffort
                    : (onWorkerModel ? AppConfig.WORKER_EFFORT : settings.Effort))
                : (client is ClaudeClient && !string.IsNullOrEmpty(settings.SubAgentEffort)
                    ? settings.SubAgentEffort
                    : settings.Effort);
            int    subTruncationRetries = 0;       // replies cut by max_tokens with no usable text, asked again so far
            int    subLastOutputTokens = 0;        // output tokens of the last model call (for the failure text)
            bool   subNoThinkingNextCall = false;  // one-shot: the next model call runs with thinking OFF (retry after a cut reply)
            string subCallThinking = subThinking;  // thinking mode of the LAST model call (the keep-alive pings must match it)
            string subSystemPrompt = parentSystemPrompt;

            JsonArray? previousActiveTools = ToolRegistry.ActiveTools;
            ToolRegistry.ActiveTools = subTools;

            bool       gotNaturalStop   = false;
            bool       reportSuccess    = false;
            string?    reportMessage    = null;
            // Own usage of the part that runs NOW (after a resume: only what comes after it). Only for this chat's "Session total" row
            // (the part before a resume is already in the bubble). live.SelfUsage is the full own usage, saved with a pause.
            TokenUsage subSessionUsage  = default;
            int        subRoundsRun     = 0;
            int        subGhostRetries  = resuming ? live.GhostRetries : 0;
            int        subContextRollbackCount = 0;   // context-length rollbacks used by this agent
            const int  MaxContextLengthRollbacks = 5; // same budget as the main loop

            try
            {
                for (int round = resuming ? Math.Max(1, live.NextRound) : 1; round <= AppConfig.MAX_AGENTIC_ROUNDS; round++)
                {
                    ct.ThrowIfCancellationRequested();

                    live.NextRound    = round;
                    live.GhostRetries = subGhostRetries;

                    JsonArray blocks;
                    string    stopReason;
                    long      subCallStartTs = Stopwatch.GetTimestamp();   // the cache is refreshed by this call
                    DispatchResumeState? roundResume = null;

                    if (resumingToolPhase)
                    {
                        // RESUME in the middle of this round's tool phase (the pause came while Workers were running).
                        // The assistant message with the tool calls is already the last message of the history. Do not call
                        // the model again: go straight to the tool phase and finish it.
                        resumingToolPhase = false;
                        roundResume       = pendingNested;
                        pendingNested     = null;
                        stopReason        = "tool_use";
                        blocks            = (subMessages[^1] as JsonObject)?["content"] as JsonArray ?? new JsonArray();
                    }
                    else
                    {
                    // A pause of the main chat holds this agent too (it can not be paused on its own). The holds of the
                    // main chat / of the Sub Agent above (Workers only) / of this agent's own session (💉 Inject window)
                    // are respected as before.
                    await WaitWhilePausedAsync(subLogger, ct, parentGate, h => live.AtFence = h,
                            parentGate, midGate, subLogger.PauseGate)
                        .ConfigureAwait(false);

                    // USER INJECTION (💉 Inject button): an agent gets (a) what the user queued in ITS OWN chat and
                    // (b) a copy of what the user queued in the MAIN chat (the main chat still gets it too, at its own next
                    // round), and for a Worker also (c) a copy of what was queued in the chat of its Sub Agent.
                    // The last message of the agent history is a user message here (dispatch text or tool results).
                    var subInjections = new List<PendingInjection>();
                    if (subLogger.PauseGate != null)
                        subInjections.AddRange(subLogger.PauseGate.DrainPending());
                    if (parentGate != null)
                        subInjections.AddRange(parentGate.TakeBroadcastCopies(live.DispatchId));
                    if (midGate != null)
                        subInjections.AddRange(midGate.TakeBroadcastCopies(live.DispatchId));
                    if (subInjections.Count > 0)
                    {
                        subInjections.Sort((a, b) => a.CreatedAt.CompareTo(b.CreatedAt));
                        ApplyPendingInjections(subMessages, subTools, subInjections, subLogger, forSubAgent: true);
                    }
                    // CONTEXT SHRINK notice (see the main loop and ContextShrink): added to the last user message of this agent.
                    if (suggestShrinkNextRound)
                    {
                        suggestShrinkNextRound = false;
                        if (FeatureFlags.ContextShrinkEnabled)
                            ContextShrink.AppendTextToLastUserMessage(subMessages, ContextShrink.BuildSuggestion(lastPromptTokens));
                    }


                    subLogger.LogRound(round);
                    // Shrink every image that is too big for the API (it refuses the WHOLE request for one bad image).
                    GTA.Tools.Impl.Common.ImageHistoryGuard.ShrinkOversizedImages(subMessages, subLogger);
                    subCallStartTs = Stopwatch.GetTimestamp();   // the cache is refreshed by this call
                    // After a reply that was cut by max_tokens with no text, the retry runs with thinking OFF (see below).
                    subCallThinking = subNoThinkingNextCall ? "disabled" : subThinking;

                    // LONG THINKING: keep the cache alive WHILE this call runs (see the main loop). The ping must use the same
                    // thinking / effort as the call (they are part of the cache key). Its cost goes to this agent's usage.
                    var subCallKeepAlive = CallCacheKeepAlive.Start(
                        client, subMessages, subTools, subSystemPrompt, subCallThinking, subEffort, subLogger);
                    JsonObject? resp;
                    try
                    {
                        resp = await client.CallAsync(
                            subMessages,
                            subTools,
                            subSystemPrompt,
                            settings.MaxTokens,
                            subCallThinking,
                            subEffort,
                            settings.Debug,
                            subLogger,
                            subRenderer,
                            ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        TokenUsage callPingUsage = await subCallKeepAlive.StopAsync().ConfigureAwait(false);
                        subSessionUsage += callPingUsage;
                        live.SelfUsage  += callPingUsage;
                    }

                    // STOP during the model call: never treat it as "call failed" (null) and never use a half answer.
                    ct.ThrowIfCancellationRequested();
                    if (resp == null)
                    {
                        // CONTEXT-LENGTH RECOVERY (same as the main loop): the API refused the prompt because it is too
                        // long (for example a tool returned a huge result). Undo that whole round, tell the model to use
                        // a leaner approach, and retry. Before this fix a Sub Agent just gave up here.
                        if (subLogger.LastCallExceededContextLength
                            && subContextRollbackCount < MaxContextLengthRollbacks
                            && RollBackBloatingRound(subMessages, subLogger,
                                   subContextRollbackCount + 1, MaxContextLengthRollbacks))
                        {
                            subContextRollbackCount++;
                            subLogger.LastCallExceededContextLength = false; // consumed
                            continue; // retry with the rolled-back history
                        }

                        reportMessage = subLogger.LastCallExceededContextLength
                            ? $"{role}'s prompt exceeded the model's context window and could not be recovered " +
                              (subContextRollbackCount >= MaxContextLengthRollbacks
                                  ? $"(rollback budget of {MaxContextLengthRollbacks} attempts used up)."
                                  : "(there was no earlier round to roll back to).")
                            : $"{role}'s LLM call failed outright (see the main log for " +
                              "the underlying error) before it ever reported back.";
                        subLogger.LogTurnFailed(reportMessage);
                        break;
                    }

                    TokenUsage subRoundUsage = ReadUsage(resp, client.ModelName);
                    subSessionUsage += subRoundUsage;
                    live.SelfUsage  += subRoundUsage;
                    subRoundsRun++;
                    subLastOutputTokens = subRoundUsage.OutputTokens;

                    // CONTEXT SHRINK notice (see the main loop): this agent's prompt reached the limit.
                    lastPromptTokens = subRoundUsage.InputTokens + subRoundUsage.CacheReadInputTokens + subRoundUsage.CacheCreationInputTokens;
                    if (canShrinkSub && FeatureFlags.ContextShrinkEnabled && lastPromptTokens >= shrinkSuggestAt)
                    {
                        suggestShrinkNextRound = true;
                        shrinkSuggestAt        = lastPromptTokens + AppConfig.CONTEXT_SHRINK_RESUGGEST_STEP;
                    }
                    subLogger.LogTokenUsage(subRoundUsage);

                    blocks     = resp["content"]?.AsArray() ?? new JsonArray();
                    stopReason = resp["stop_reason"]?.GetValue<string>() ?? "unknown";
                    subNoThinkingNextCall = false;   // the one-shot flag was used by the call above

                    // CUT BY max_tokens WITH NO TEXT AND NO TOOL CALL: all output tokens went into thinking (real case: a Haiku Worker
                    // thought for 128,000 tokens, 8+ minutes, and delivered nothing). Before this fix the agent just ended with
                    // "no text output at all". Now: throw that reply away (its thinking block is cut off and unsigned, so it must not
                    // enter the history), tell the agent to stop thinking long and act, and ask again with thinking OFF.
                    if (stopReason == "max_tokens" && !ContainsToolUse(blocks) &&
                        string.IsNullOrWhiteSpace(ExtractPlainText(blocks)) &&
                        subTruncationRetries < AppConfig.SUB_AGENT_MAX_TRUNCATION_RETRIES)
                    {
                        subTruncationRetries++;
                        subLogger.LogWarning(
                            $"{role}'s reply was cut by the output limit ({subLastOutputTokens:N0} tokens, all spent on thinking) " +
                            $"and has no text. Asking again with thinking OFF ({subTruncationRetries}/{AppConfig.SUB_AGENT_MAX_TRUNCATION_RETRIES}).");
                        ContextShrink.AppendTextToLastUserMessage(subMessages,
                            "\n\n[NOTICE FROM THE APP: your previous reply used the WHOLE output limit while thinking, so it was cut off and " +
                            "NOTHING of it was delivered. Do NOT think at length. Decide quickly and act now: call a tool, or write your final " +
                            "report in the required STATUS / MESSAGE format. If a detail is hard to settle, take the simplest reasonable " +
                            "choice, say so in the report, and move on. Write big files in several smaller parts.]");
                        subNoThinkingNextCall = true;
                        continue;
                    }

                    // Same ghost-tool-call handling as the main loop (see there).
                    if (stopReason == "tool_use")
                    {
                        if (subGhostRetries < MaxGhostRetries)
                        {
                            List<string> dropped = StripGhostToolCalls(blocks, subLogger);
                            if (dropped.Count > 0 && !ContainsToolUse(blocks))
                            {
                                subGhostRetries++;
                                subLogger.LogWarning(
                                    $"{role} called non-existent tool(s): {string.Join(", ", dropped)}. " +
                                    $"Dropped from history, asking again ({subGhostRetries}/{MaxGhostRetries}).");
                                continue;
                            }
                        }
                        subGhostRetries = 0;
                    }

                    subMessages.Add(new JsonObject { ["role"] = "assistant", ["content"] = blocks.DeepClone() });
                    }   // end of "normal round start" (model call). A resumed tool phase skips all of it.

                    if (stopReason != "tool_use")
                    {
                        gotNaturalStop = true;
                        string finalText = ExtractPlainText(blocks);
                        (reportSuccess, reportMessage) = ParseSubAgentReport(finalText);

                        // Still cut by max_tokens with no text after the retries: say the REAL reason, not "no text output at all".
                        if (stopReason == "max_tokens" && string.IsNullOrWhiteSpace(finalText))
                        {
                            reportSuccess = false;
                            reportMessage = $"{role} ran out of output tokens while thinking ({subLastOutputTokens:N0} tokens in its last reply, " +
                                            $"{subTruncationRetries} retry(ies) with thinking off did not help) and delivered no result. " +
                                            "The task is probably too big or too open for one reply: split it into smaller, clearly bounded tasks.";
                        }

                        // LAST SAFETY NET: the final reply only says "the report is in the text above" and the real
                        // report was written in an EARLIER round (next to tool calls). Send that text too, or the
                        // dispatcher gets a pointer to text it can never see.
                        if (reportMessage != null && IsPointerToEarlierText(reportMessage))
                        {
                            string earlier = CollectEarlierAssistantText(subMessages);
                            if (!string.IsNullOrWhiteSpace(earlier))
                                reportMessage = earlier + "\n\n" + reportMessage;
                        }
                        break;
                    }
                    // CONTEXT SHRINK for a Sub Agent / Worker (same as the main loop, see there and ContextShrink): its history is
                    // replaced in place by its handover + its own dispatch message (rules + task) word for word. 'live.Messages' is
                    // this same array, so a pause that is saved afterwards writes the NEW history.
                    if (canShrinkSub && FeatureFlags.ContextShrinkEnabled && roundResume == null &&
                        ContextShrink.TryFindValidCall(blocks, out string shrinkId, out JsonObject shrinkInput, out string shrinkHandover))
                    {
                        lastPromptTokens = PerformContextShrink(
                            subMessages, blocks, shrinkId, shrinkInput, shrinkHandover, lastPromptTokens, round, subLogger);
                        shrinkSuggestAt        = FeatureFlags.ContextShrinkThresholdTokens;
                        suggestShrinkNextRound = false;
                        continue;
                    }


                    using IDisposable subLedgerScope = FileViewLedger.BeginScope();

                    // On a resume inside the tool phase, the results already produced before the pause are used again.
                    var subToolResults = roundResume != null ? roundResume.ToolResults : new JsonArray();
                    var answeredIds = new HashSet<string>(StringComparer.Ordinal);
                    foreach (JsonNode? r in subToolResults)
                        if (r?["tool_use_id"]?.GetValue<string>() is string aid) answeredIds.Add(aid);

                    // A long tool must not let the 5-minute prompt cache of this agent expire.
                    using CacheKeepAlive subKeepAlive = CacheKeepAlive.Start(
                        client, subMessages, subTools, subSystemPrompt,
                        subCallThinking, subEffort, subLogger, subCallStartTs);

                    // Workers of this response (Sub Agent only): reports of its dispatch calls (filled by the first dispatch call),
                    // and the dispatch calls whose write-ahead log was already written early.
                    var dispatchReports      = new Dictionary<string, (bool success, string message)>(StringComparer.Ordinal);
                    var preLoggedDispatchIds = new HashSet<string>(StringComparer.Ordinal);

                    foreach (JsonNode? block in blocks)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (block?["type"]?.GetValue<string>() != "tool_use") continue;

                        string tid   = block["id"]!.GetValue<string>();
                        string tname = block["name"]!.GetValue<string>();
                        var    tin   = block["input"]!.AsObject();

                        // Resume: this call already has its result (it ran before the pause). Do not run it again.
                        if (answeredIds.Contains(tid)) continue;

                        if (!preLoggedDispatchIds.Contains(tid))
                        {
                            string tInputJson = tin.ToJsonString();
                            subLogger.LogToolCallFull(tname, tid, tInputJson); // write-ahead: before anything runs
                            subLogger.LogToolCall(tname, tid, tInputJson[..Math.Min(200, tInputJson.Length)]);
                        }

                        // WORKERS: a Sub Agent (level 1) may dispatch. The FIRST dispatch call of this response starts ALL dispatch
                        // calls of the response together and waits until every Worker has reported (or failed).
                        // A Worker (level 2) falls through to TryDenySubAgentToolCall below, which refuses it.
                        if (depth < MaxSubAgentDepth && FeatureFlags.WorkersEnabled &&
                            string.Equals(tname, "dispatch_sub_agent", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!dispatchReports.TryGetValue(tid, out (bool success, string message) report))
                            {
                                var batch = new List<(string id, JsonObject input)>();
                                foreach (JsonNode? b in blocks)
                                {
                                    if (!IsDispatchBlock(b)) continue;

                                    string bid = b!["id"]!.GetValue<string>();
                                    if (answeredIds.Contains(bid)) continue;
                                    JsonObject bin = b["input"]!.AsObject();
                                    batch.Add((bid, bin));

                                    if (bid != tid)
                                    {
                                        // Write-ahead for the others now, because they start now (not when the loop reaches them).
                                        preLoggedDispatchIds.Add(bid);
                                        string bJson = bin.ToJsonString();
                                        subLogger.LogToolCallFull("dispatch_sub_agent", bid, bJson);
                                        subLogger.LogToolCall("dispatch_sub_agent", bid, bJson[..Math.Min(200, bJson.Length)]);
                                    }
                                }

                                subLogger.LogInfo(batch.Count == 1
                                    ? "🧰 Dispatched a Worker. This Sub Agent waits for its report. " +
                                      "A pause (⏸ Pause) is respected: the Worker holds before its next round."
                                    : $"🧰 Dispatched {batch.Count} Workers IN PARALLEL (max {AppConfig.MAX_PARALLEL_SUB_AGENTS} at the same time, " +
                                      "the rest wait for a free slot). This Sub Agent waits until ALL of them have reported.");

                                // Same cache rule as the main loop: a Worker with start_new = false keeps this agent's history cache
                                // warm itself. With start_new = true the pings must go on.
                                bool allShareHistory = true;
                                foreach (var batchEntry in batch)
                                    if (GetOptionalBoolInput(batchEntry.input, "start_new", true)) { allShareHistory = false; break; }

                                Dictionary<string, (bool success, string message)> batchReports;
                                TokenUsage batchUsage;
                                using (allShareHistory ? subKeepAlive.Suspend() : null)
                                {
                                    (batchReports, batchUsage) = await RunDispatchBatchAsync(
                                        batch, subMessages, subTools, client, settings, subSystemPrompt,
                                        subLogger, subRenderer, ct, parentGate, subToolResults, roundResume,
                                        depth + 1, live, allowUseShell, allowFileMutation, subLogger.PauseGate)
                                        .ConfigureAwait(false);
                                }

                                // The Workers' tokens belong to THIS agent now (and, through live.TotalUsage, to its dispatcher).
                                live.ChildrenUsage += batchUsage;

                                foreach (var kv in batchReports) dispatchReports[kv.Key] = kv.Value;
                                report = dispatchReports[tid];

                                subLogger.LogInfo(batch.Count == 1
                                    ? "🧰 Worker reported back."
                                    : $"🧰 All {batch.Count} Workers reported back.");
                            }

                            string workerPreview = $"[Worker {(report.success ? "SUCCESS" : "FAILURE")}] {report.message}";
                            subLogger.LogToolResult(tid, workerPreview);
                            subToolResults.Add(new JsonObject
                            {
                                ["type"]        = "tool_result",
                                ["tool_use_id"] = tid,
                                ["content"]     = ToolRegistry.ToContentNode(workerPreview),
                            });
                            continue;
                        }
                        if (string.Equals(tname, ContextShrink.ToolName, StringComparison.OrdinalIgnoreCase))
                        {
                            // A valid call never gets here (handled before the tool phase). This is the refusal: empty handover,
                            // or the feature is switched off in Settings.
                            string shrinkRefusal = ContextShrink.BuildRefusal(canShrinkSub, FeatureFlags.ContextShrinkEnabled);
                            subLogger.LogToolResult(tid, shrinkRefusal);
                            subToolResults.Add(MessageBuilder.MakeTextToolResult(tid, shrinkRefusal));
                            continue;
                        }


                        string? denyReason = TryDenySubAgentToolCall(tname, allowUseShell, allowFileMutation, depth);
                        if (denyReason != null)
                        {
                            subLogger.LogToolResult(tid, denyReason);
                            subToolResults.Add(MessageBuilder.MakeTextToolResult(tid, denyReason));
                            continue;
                        }

                        ToolRegistry.ProgressSink = msg => subLogger.LogToolProgress(tname, msg);
                        (bool found, object result, bool stopped) execResult;
                        try { execResult = await ExecuteToolCancellableAsync(tname, tin, ct).ConfigureAwait(false); }
                        finally { ToolRegistry.ProgressSink = null; }
                        var (found, result, stopped) = execResult;
                        // STOP while this tool ran: the agent's own history is thrown away with the whole turn.
                        if (stopped) ct.ThrowIfCancellationRequested();

                        if (!found)
                        {
                            subLogger.LogError($"Unknown tool: {tname}");
                            subToolResults.Add(MessageBuilder.MakeTextToolResult(
                                tid, UnknownToolMessage(tname)));
                            continue;
                        }

                        string tPreview = result?.ToString() ?? string.Empty;
                        subLogger.LogToolResult(tid, tPreview);

                        subToolResults.Add(new JsonObject
                        {
                            ["type"]        = "tool_result",
                            ["tool_use_id"] = tid,
                            ["content"]     = ToolRegistry.ToContentNode(result),
                        });
                    }
                    TokenUsage pingUsage = subKeepAlive.Stop();   // cost of the cache keep-alive pings (0 when no tool ran long)
                    subSessionUsage += pingUsage;
                    live.SelfUsage  += pingUsage;
                    subMessages.Add(new JsonObject { ["role"] = "user", ["content"] = subToolResults });
                }

                // The "Session total" row of THIS agent's chat: its own calls + all its Workers (live.ChildrenUsage).
                // Also for a one-round agent: without it that agent's total is missing in the chat and in token_costs_nested.txt.
                if (subRoundsRun >= 1 || HasUsage(live.ChildrenUsage))
                    subLogger.LogTokenUsage(subSessionUsage + live.ChildrenUsage, isFinal: true);
            }
            catch (OperationCanceledException)
            {
                throw; // propagate as a real whole-turn cancellation — never swallowed into a "failed" report
            }
            catch (Exception ex)
            {
                SessionFileLogger.LogException($"Dispatched {role} failed with an unexpected error", ex);
                gotNaturalStop = true;
                reportSuccess  = false;
                reportMessage  = $"{role} failed with an unexpected error: {ex.Message}";
            }
            finally
            {
                ToolRegistry.ActiveTools = previousActiveTools;
            }

            if (!gotNaturalStop)
            {
                reportSuccess = false;
                reportMessage ??= $"{role} ended without ever reaching a natural (tool-free) stop " +
                                   "(reached its round limit or stopped unexpectedly) — no result was provided.";
            }

            return (reportSuccess, reportMessage!);
        }

        // ── STOP handling for tools ─────────────────────────────────────────────────────

        /// <summary>How long a tool gets to finish by itself after STOP (tools that watch the token kill their process in this time).</summary>
        private static readonly TimeSpan ToolStopGrace = TimeSpan.FromSeconds(4);

        /// <summary>Set when the loop stops waiting for a tool. A tool thread that is still running then stays silent in the UI.</summary>
        private sealed class AbandonFlag { public volatile bool Set; }

        /// <summary>
        /// Runs ONE tool on its own thread and waits for it OR for STOP, whichever comes first.
        /// Tools are synchronous methods, so before this the STOP button did nothing while a tool ran
        /// (run_shell, python, git, http ... blocked the loop until they ended or timed out).
        ///
        /// On STOP:
        ///   - the token is put in <see cref="ToolCancellation.Token"/> (a tool that starts a child process kills the whole
        ///     process tree and returns a partial result: run_shell, gcc, cmake, inline_python, dotnet, git);
        ///   - the tool gets <see cref="ToolStopGrace"/> to return; if it does, its result is used (stopped = true);
        ///   - if not, the loop does NOT wait any more. The tool thread is abandoned (its progress lines are muted) and a
        ///     "stopped" result is returned. This is the honest limit: a tool that ignores the token (for example a long
        ///     HTTP request) keeps running in the background until it ends by itself. It can no longer block STOP.
        /// </summary>
        internal static async Task<(bool found, object result, bool stopped)> ExecuteToolCancellableAsync(
            string name, JsonObject input, CancellationToken ct)
        {
            if (ct.IsCancellationRequested)
                return (true, ConversationHistoryRepair.StoppedToolResultText, true);

            Action<string>? realSink = ToolRegistry.ProgressSink;
            var abandoned = new AbandonFlag();
            Action<string>? sink = realSink == null ? null : m => { if (!abandoned.Set) realSink(m); };

            Task<(bool found, object result)> work = Task.Run(() =>
            {
                ToolCancellation.Token    = ct;     // AsyncLocal: only this tool's own call-flow sees it
                ToolRegistry.ProgressSink = sink;
                return ToolRegistry.TryExecute(name, input);
            });

            try
            {
                var done = await work.WaitAsync(ct).ConfigureAwait(false);
                return (done.found, done.result, false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                try
                {
                    var done = await work.WaitAsync(ToolStopGrace).ConfigureAwait(false);
                    return (done.found, done.result, true);
                }
                catch (Exception)
                {
                    // TimeoutException (tool did not return in time) or a tool failure: fall through to "abandoned".
                }

                abandoned.Set = true;
                _ = work.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);   // never an unobserved exception
                SessionFileLogger.Log("TOOL_CALL",
                    $"STOP: tool '{name}' did not end within {ToolStopGrace.TotalSeconds:0}s. It was abandoned and may still run in the background.");
                return (true, ConversationHistoryRepair.StoppedToolResultText, true);
            }
        }

        /// <summary>
        /// STOP in the middle of a tool phase: adds a "stopped" tool_result for every tool_use of this response that
        /// has no result yet (in the original order), and closes its UI widget. Keeps the real results already collected.
        /// </summary>
        private static void CompleteInterruptedToolResults(JsonArray blocks, JsonArray toolResults, IAgentLogger logger)
        {
            var answered = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonNode? r in toolResults)
            {
                if (r?["tool_use_id"]?.GetValue<string>() is string rid) answered.Add(rid);
            }

            // Rebuild in the order of the tool_use blocks (the API does not require the order, but it keeps the log readable).
            var ordered = new List<JsonNode?>();
            foreach (JsonNode? block in blocks)
            {
                if (block?["type"]?.GetValue<string>() != "tool_use") continue;
                string? id = block["id"]?.GetValue<string>();
                if (string.IsNullOrEmpty(id) || answered.Contains(id!)) continue;

                try { logger.LogToolResult(id!, ConversationHistoryRepair.StoppedToolResultText); }   // finishes the widget ("Running…")
                catch { /* UI problem must not break the stop */ }

                ordered.Add(ConversationHistoryRepair.MakeStoppedToolResult(id!));
            }
            foreach (JsonNode? stub in ordered) toolResults.Add(stub);
        }

        // ── Ghost tool calls (tool names that exist nowhere) ─────────────────────────────

        /// <summary>
        /// How many times in a row a response made ONLY of non-existent tool calls is silently thrown away and
        /// requested again. After that, the old behaviour is used: a real tool_result error goes back to the model,
        /// so a model that keeps repeating the same ghost call still gets told about it and cannot loop forever.
        /// </summary>
        private const int MaxGhostRetries = 3;

        /// <summary>
        /// Removes every tool_use block whose name is not registered AT ALL (not only "not loaded": it does not exist
        /// in <see cref="ToolRegistry"/>, so load_tools could never add it either). Returns the removed names.
        /// Removing the block keeps the history valid for the API: every tool_use must have a matching tool_result in
        /// the next user message, and a block that is gone needs no result. The UI widget that was already created
        /// while the response streamed is closed with <see cref="IAgentLogger.LogToolAbandoned"/>.
        /// </summary>
        private static List<string> StripGhostToolCalls(JsonArray blocks, IAgentLogger logger)
        {
            var removed = new List<string>();
            for (int i = blocks.Count - 1; i >= 0; i--)
            {
                JsonNode? block = blocks[i];
                if (block?["type"]?.GetValue<string>() != "tool_use") continue;

                string name = block["name"]?.GetValue<string>() ?? string.Empty;
                if (ToolRegistry.IsKnownTool(name)) continue;

                string id = block["id"]?.GetValue<string>() ?? string.Empty;
                logger.LogToolAbandoned(id, $"'{name}' is not a real tool — call ignored and not sent back to the model.");
                removed.Insert(0, name);
                blocks.RemoveAt(i);
            }
            return removed;
        }

        private static bool ContainsToolUse(JsonArray blocks)
        {
            foreach (JsonNode? block in blocks)
                if (block?["type"]?.GetValue<string>() == "tool_use") return true;
            return false;
        }

        /// <summary>The error sent back when the silent-retry budget is used up.</summary>
        private static string UnknownToolMessage(string name) =>
            $"Error: Unknown tool '{name}'. This tool does not exist at all — it is not loaded and it is not " +
            "in the tool registry either, so load_tools cannot add it. Do not invent tool names. " +
            "Call get_available_tools to see the real tools, then use only those names.";


        /// <summary>
        /// How deep the dispatch tree may go. Level 0 = the main chat / Task step. Level 1 = a Sub Agent (dispatched by the
        /// main chat). Level 2 = a Worker (dispatched by a Sub Agent). A Worker can NOT dispatch: the tree stops here.
        /// </summary>
        internal const int MaxSubAgentDepth = 2;

        private static readonly HashSet<string> AlwaysDeniedForSubAgent =
            new(StringComparer.OrdinalIgnoreCase) { "summon_gemini", "delegate_task", "ask_questions" };

        /// <param name="depth">1 = Sub Agent, 2 = Worker.</param>
        private static string? TryDenySubAgentToolCall(string toolName, bool allowUseShell, bool allowFileMutation, int depth)
        {
            string who = depth >= MaxSubAgentDepth ? "Worker" : "Sub Agent";

            // dispatch_sub_agent: a Sub Agent (level 1) may use it to get Workers (the Sub Agent loop runs it itself, it never
            // gets here). A Worker (level 2) may not: the tree is limited to 2 levels.
            if (string.Equals(toolName, "dispatch_sub_agent", StringComparison.OrdinalIgnoreCase))
            {
                if (depth >= MaxSubAgentDepth)
                    return "Error: you are a Worker (the deepest level: Sub Agent → Worker). A Worker can NOT dispatch " +
                           "another agent, this can not be changed. Do the task yourself with your own tools, " +
                           "then finish with your final STATUS / MESSAGE reply.";

                if (!FeatureFlags.WorkersEnabled)
                    return "Error: Workers are turned OFF in the app's Settings, so a Sub Agent can not dispatch. " +
                           "Do the task yourself with your own tools, then finish with your final STATUS / MESSAGE reply.";
            }

            if (AlwaysDeniedForSubAgent.Contains(toolName))
            {
                return $"Error: you (a dispatched {who}) are not allowed to invoke '{toolName}' — " +
                       "it is reserved for the real/top-level conversation only and is never available " +
                       "to a dispatched agent, regardless of any dispatch settings.";
            }

            if (!allowUseShell)
            {
                string[] tags = ToolRegistry.GetTagsForTool(toolName);
                foreach (string t in tags)
                {
                    if (string.Equals(t, "shell", StringComparison.OrdinalIgnoreCase))
                    {
                        return $"Error: you (a dispatched {who}) are not allowed to invoke '{toolName}' " +
                               "— this dispatch was not given 'allow_use_shell: true', so shell/arbitrary-" +
                               "command-execution tools are disabled for you by default.";
                    }
                }
            }

            if (!allowFileMutation && ToolRegistry.IsFileMutating(toolName))
            {
                return $"Error: you (a dispatched {who}) are not allowed to invoke '{toolName}' — this " +
                       "dispatch was not given 'allow_file_mutation: true', so tools that create/modify/" +
                       "delete/move files or folders on the local file system are disabled for you by " +
                       "default.";
            }

            return null;
        }

        private static bool GetOptionalBoolInput(JsonObject input, string key, bool defaultValue)
        {
            JsonNode? node = input[key];
            if (node is null) return defaultValue;

            if (node is JsonValue value)
            {
                if (value.TryGetValue(out bool b)) return b;

                if (value.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s))
                {
                    s = s.Trim();
                    if (bool.TryParse(s, out bool parsed)) return parsed;
                    if (s == "1") return true;
                    if (s == "0") return false;
                    return defaultValue;
                }

                if (value.TryGetValue(out double d)) return d != 0;
            }

            return defaultValue;
        }

        private static string ExtractPlainText(JsonArray blocks)
        {
            var sb = new StringBuilder();
            foreach (JsonNode? block in blocks)
            {
                if (block?["type"]?.GetValue<string>() != "text") continue;
                string? t = block["text"]?.GetValue<string>();
                if (string.IsNullOrEmpty(t)) continue;
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(t);
            }
            return sb.ToString();
        }

        /// <summary>
        /// Turns the last model reply of a Sub Agent into (success, report).
        ///
        /// The Sub Agent is told to answer "STATUS: ...\nMESSAGE: ...". In real runs the model often writes the WHOLE
        /// report first (the task says "Final answer = the report only", with sections) and then adds a short
        /// "STATUS: success / MESSAGE: report is in the text above" trailer. Before this fix only the text AFTER
        /// "MESSAGE:" was kept, so the parent got "report is in the text above" and the real report was thrown away.
        /// Now everything the Sub Agent wrote in that final reply is kept: the text before the STATUS/MESSAGE block
        /// (<c>preamble</c>) is put in front of the message.
        /// </summary>
        private static (bool success, string message) ParseSubAgentReport(string finalText)
        {
            if (string.IsNullOrWhiteSpace(finalText))
                return (false, "Sub Agent ended its turn with no text output at all — no result was provided.");

            // 1) Best case: a real header = a STATUS line DIRECTLY followed by a MESSAGE line. The LAST such header wins
            //    (a "STATUS / MESSAGE: see above" trailer comes after the report). A STATUS line that only appears
            //    INSIDE the report body (e.g. the sub agent repeated "STATUS: success / FILES: ..." in a code fence)
            //    is not a header and must never cut the report. Before this fix the last bare "STATUS:" inside the
            //    fenced report was taken, and the parent got only "STATUS: success" + an open ``` fence.
            Match? headerMatch = null;
            foreach (Match m in Regex.Matches(finalText,
                         @"STATUS[ \t]*:[ \t]*(success|failure)[ \t]*\r?\n\s*MESSAGE[ \t]*:[ \t]*",
                         RegexOptions.IgnoreCase))
                headerMatch = m;

            if (headerMatch != null)
            {
                string pre = finalText.Substring(0, headerMatch.Index);
                string msg = finalText.Substring(headerMatch.Index + headerMatch.Length);
                bool   ok  = string.Equals(headerMatch.Groups[1].Value, "success", StringComparison.OrdinalIgnoreCase);
                return (ok, CombineReport(pre.Trim(), msg.Trim(), finalText));
            }

            // 2) No adjacent header (e.g. "STATUS: x ... MESSAGE: ..." on one line, or wrong order): old logic.
            // The LAST "STATUS: success|failure" wins: the report body above it may quote the word "status" itself.
            Match? statusMatch = null;
            foreach (Match m in Regex.Matches(finalText, @"STATUS\s*:\s*(success|failure)", RegexOptions.IgnoreCase))
                statusMatch = m;

            if (statusMatch == null)
                return (true, finalText.Trim());

            // MESSAGE: normally after STATUS. If it is before STATUS (wrong order), take it from anywhere.
            int    afterStatus  = statusMatch.Index + statusMatch.Length;
            Match  messageMatch = Regex.Match(finalText.Substring(afterStatus), @"MESSAGE\s*:\s*", RegexOptions.IgnoreCase);
            string preamble;
            string message;
            if (messageMatch.Success)
            {
                preamble = finalText.Substring(0, statusMatch.Index);
                message  = finalText.Substring(afterStatus + messageMatch.Index + messageMatch.Length);
            }
            else
            {
                Match early = Regex.Match(finalText.Substring(0, statusMatch.Index), @"MESSAGE\s*:\s*", RegexOptions.IgnoreCase);
                if (!early.Success)
                    return (true, finalText.Trim());   // STATUS without MESSAGE: the whole reply is the report

                // Wrong order ("MESSAGE: ... STATUS: success") is only valid when NOTHING real follows the STATUS.
                // If more text follows, this STATUS sits inside the report body: cutting here would LOSE text.
                string tail = finalText.Substring(afterStatus);
                if (!string.IsNullOrWhiteSpace(tail))
                    return (string.Equals(statusMatch.Groups[1].Value, "success", StringComparison.OrdinalIgnoreCase),
                            finalText.Trim());

                preamble = finalText.Substring(0, early.Index);
                message  = finalText.Substring(early.Index + early.Length, statusMatch.Index - (early.Index + early.Length));
            }

            bool   success = string.Equals(statusMatch.Groups[1].Value, "success", StringComparison.OrdinalIgnoreCase);
            return (success, CombineReport(preamble.Trim(), message.Trim(), finalText));
        }

        /// <summary>
        /// Joins the text written BEFORE the STATUS/MESSAGE block with the MESSAGE text, so a report written above the
        /// block is not lost. A short intro ("Now I have everything.") in front of a long MESSAGE is dropped as noise.
        /// </summary>
        private static string CombineReport(string preamble, string message, string finalText)
        {
            if (string.IsNullOrWhiteSpace(message)) return finalText.Trim();
            if (string.IsNullOrWhiteSpace(preamble)) return message;
            if (message.Contains(preamble, StringComparison.Ordinal)) return message;                 // MESSAGE repeats it
            if (preamble.Length < 200 && message.Length >= 400) return message;                       // tiny intro, real MESSAGE
            return preamble + "\n\n" + message;
        }

        /// <summary>True for a MESSAGE that only points to text written earlier ("report is in the text above").</summary>
        private static bool IsPointerToEarlierText(string message) =>
            message.Length < 400 &&
            Regex.IsMatch(message, @"\b(above|earlier|previous(ly)?|before)\b", RegexOptions.IgnoreCase);

        /// <summary>
        /// All text the Sub Agent wrote in its assistant messages EXCEPT the last one (the final reply). This is
        /// the "text next to tool calls" of earlier rounds. Normally just narration, but when the final reply only
        /// says "see above", it is the only place the real report can be.
        /// </summary>
        private static string CollectEarlierAssistantText(JsonArray subMessages)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < subMessages.Count - 1; i++)
            {
                if (subMessages[i] is not JsonObject msg) continue;
                if (msg["role"]?.GetValue<string>() != "assistant") continue;

                string text = msg["content"] is JsonArray arr
                    ? ExtractPlainText(arr)
                    : (msg["content"] is JsonValue v && v.TryGetValue(out string? s) ? s ?? string.Empty : string.Empty);
                if (string.IsNullOrWhiteSpace(text)) continue;

                if (sb.Length > 0) sb.Append("\n\n");
                sb.Append(text.Trim());
            }
            return sb.ToString();
        }

        private static bool ShouldHold(IPromptInjectionQueue? userPauseGate, IPromptInjectionQueue?[] gates)
        {
            if (userPauseGate != null && userPauseGate.IsPauseRequested) return true;   // the user's ⏸ Pause
            foreach (IPromptInjectionQueue? g in gates)
                if (g != null && g.IsPaused) return true;                               // a hold, e.g. the 💉 Inject window
            return false;
        }

        /// <summary>
        /// Holds while the user asked for a pause (<paramref name="userPauseGate"/>.IsPauseRequested) OR any of the
        /// <paramref name="gates"/> holds (💉 Inject window). The main loop passes its own session's runtime as
        /// <paramref name="userPauseGate"/>; a dispatched Sub Agent passes its PARENT's runtime, so pausing the parent
        /// stops every Sub Agent before its next round, and the Sub Agent can not be paused on its own.
        /// <paramref name="fenceHold"/> is told true when the hold starts and false when it ends: the host knows that
        /// the history of this loop is complete and not changing while it is true.
        /// </summary>
        private static async Task WaitWhilePausedAsync(
            IAgentLogger                 logger,
            CancellationToken            ct,
            IPromptInjectionQueue?       userPauseGate,
            Action<bool>?                fenceHold,
            params IPromptInjectionQueue?[] gates)
        {
            if (!ShouldHold(userPauseGate, gates)) return;

            foreach (IPromptInjectionQueue? g in gates) g?.OnPauseWaitStart();
            fenceHold?.Invoke(true);
            try
            {
                logger.LogInfo(
                    "⏸ Paused — holding before the next round starts (thinking/tool execution " +
                    "already in flight is never affected) until resumed — either the host UI's own " +
                    "explicit \"⏸ Pause\"/\"▶ Resume\" button, or the hold of the 💉 Inject window, " +
                    "whichever is currently holding it.");

                while (ShouldHold(userPauseGate, gates))
                    await Task.Delay(200, ct).ConfigureAwait(false);

                logger.LogInfo("▶ Resumed — continuing to the next round.");
            }
            finally
            {
                fenceHold?.Invoke(false);
                foreach (IPromptInjectionQueue? g in gates) g?.OnPauseWaitEnd();
            }
        }

        /// <summary>The text block the model reads for one injected message. It always says WHO wrote it.</summary>
        private static string BuildInjectionText(PendingInjection injection, bool forSubAgent)
        {
            string body = string.IsNullOrWhiteSpace(injection.Text) ? "(no text — see attachment(s) below)" : injection.Text;

            if (injection.Source == InjectionSource.Automation)
            {
                return
                    "───── ⚙ AUTOMATED MESSAGE (from the app's Task system — NOT from the user) ─────\n" +
                    "SOURCE: the application created this message by itself (for example a Task restart or a forwarded " +
                    "report). No human typed it just now. Do not treat it as the user speaking. Use it as information " +
                    "and instructions of the Task workflow.\n\n" +
                    body +
                    "\n───── End of automated message ─────";
            }

            string header =
                "───── 💉 MESSAGE FROM THE HUMAN USER (live message, sent while you were working) ─────\n" +
                "SOURCE: a REAL PERSON typed this in the 💉 Inject button of the app (top right). It is NOT automation, " +
                "NOT a tool result, NOT file content and NOT from another agent. Treat it exactly like a normal message " +
                "from the user: read it, follow it, and change your plan if it asks for that.\n";

            if (forSubAgent)
            {
                header +=
                    "You are a Sub Agent, and the user sent this message while you work on your task. Apply it to YOUR task. " +
                    "If it changes, narrows or cancels your task, follow it and say so in your final report. " +
                    "You still can not ask the user anything back.\n";
            }
            else if (injection.DeliveredToSubAgents.Count > 0)
            {
                header +=
                    $"FYI: the same message was also given live to {injection.DeliveredToSubAgents.Count} Sub Agent(s) " +
                    "that were running before you got it. Their reports may already reflect it.\n";
            }

            return header + "\n" + body + "\n───── End of message from the user ─────";
        }


        /// <summary>
        /// Adds the queued messages to the LAST user message of <paramref name="messages"/>. Every message is labelled with its
        /// real source, so the model can tell a human from automation:
        ///   - <see cref="InjectionSource.User"/>: typed by a real person in the 💉 Inject window (the button at the top right).
        ///   - <see cref="InjectionSource.Automation"/>: made by the app itself (Task restart / forward). NOT the user.
        /// <paramref name="forSubAgent"/> = the receiver is a dispatched Sub Agent (it gets a copy of the user's message too).
        /// </summary>
        private static void ApplyPendingInjections(
            JsonArray            messages,
            JsonArray            tools,
            List<PendingInjection> injections,
            IAgentLogger         logger,
            bool                 forSubAgent = false)
        {
            if (messages.Count == 0) return;
            if (messages[^1] is not JsonObject lastMsg) return;
            if (lastMsg["role"]?.GetValue<string>() != "user") return;

            JsonArray contentArray;
            if (lastMsg["content"] is JsonArray existingArray)
            {
                contentArray = existingArray;
            }
            else
            {
                contentArray = new JsonArray();
                if (lastMsg["content"] is JsonValue textVal && textVal.TryGetValue(out string? text))
                    contentArray.Add(new JsonObject { ["type"] = "text", ["text"] = text });
                lastMsg["content"] = contentArray;
            }

            foreach (PendingInjection injection in injections)
            {
                contentArray.Add(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = BuildInjectionText(injection, forSubAgent),
                });

                foreach (string filePath in injection.Files)
                {
                    try
                    {
                        string ext = Path.GetExtension(filePath);
                        if (AppConfig.IMAGE_EXTS.Contains(ext))
                        {
                            byte[] bytes = File.ReadAllBytes(filePath);
                            contentArray.Add(new JsonObject
                            {
                                ["type"] = "image",
                                ["source"] = new JsonObject
                                {
                                    ["type"]       = "base64",
                                    ["media_type"] = ToolsIOHelpers.GetMediaType(filePath),
                                    ["data"]       = Convert.ToBase64String(bytes),
                                },
                            });
                        }
                        else
                        {
                            string text = File.ReadAllText(filePath, Encoding.UTF8);
                            contentArray.Add(new JsonObject
                            {
                                ["type"] = "text",
                                ["text"] = $"[Injected attached file: {Path.GetFileName(filePath)}]\n{text}",
                            });
                        }
                    }
                    catch (Exception ex)
                    {
                        contentArray.Add(new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = $"[Injected file could not be read: {filePath} — {ex.Message}]",
                        });
                    }
                }

                if (injection.ToolNamesToLoad.Count > 0)
                {
                    var alreadyPresent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (JsonNode? t in tools)
                    {
                        string? n = t?["name"]?.GetValue<string>();
                        if (n != null) alreadyPresent.Add(n);
                    }

                    var newlyLoaded = new List<string>();
                    foreach (string name in injection.ToolNamesToLoad)
                    {
                        if (alreadyPresent.Contains(name)) continue; // already available — skip silently

                        JsonObject? entry = ToolRegistry.TryGetSchemaEntry(name);
                        if (entry == null) continue; // unknown/stale tool name — ignore silently

                        tools.Add(entry);
                        alreadyPresent.Add(name);
                        newlyLoaded.Add(name);
                    }

                    if (newlyLoaded.Count > 0)
                        contentArray.Add(new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = $"[The user pre-loaded additional tool(s) for you: {string.Join(", ", newlyLoaded)}]",
                        });
                }

                logger.LogInjection(injection);
            }
        }

        private static bool RollBackBloatingRound(
            JsonArray    messages,
            IAgentLogger logger,
            int          attemptNumber,
            int          maxAttempts)
        {
            if (messages.Count < 3) return false;

            JsonObject? removedAssistant = messages[^2] as JsonObject;

            messages.RemoveAt(messages.Count - 1);
            messages.RemoveAt(messages.Count - 1);

            if (messages[^1] is not JsonObject lastMsg ||
                lastMsg["role"]?.GetValue<string>() != "user")
            {
                return false;
            }

            var toolNames = new List<string>();
            if (removedAssistant?["content"] is JsonArray removedBlocks)
            {
                foreach (JsonNode? b in removedBlocks)
                {
                    if (b?["type"]?.GetValue<string>() != "tool_use") continue;
                    string? n = b["name"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(n)) toolNames.Add(n!);
                }
            }
            string toolsMentioned = toolNames.Count > 0
                ? $" (the call(s) to: {string.Join(", ", toolNames)})"
                : "";

            string note =
                $"⚠ SYSTEM NOTICE — automatic context-length recovery (attempt " +
                $"{attemptNumber}/{maxAttempts}): your last action{toolsMentioned} produced (or " +
                "accumulated) a result so large that the very next API call was REJECTED outright " +
                "for exceeding the model's maximum context window. That entire round has been " +
                "AUTOMATICALLY ROLLED BACK — it is fully undone and no longer part of this " +
                "conversation, exactly as if it never happened.\n\n" +
                "You are doing something that bloats token usage far too much. Do NOT repeat the " +
                "same approach — it will just fail again the same way. Try a different, smarter, " +
                "more targeted method instead. For example: read/return only a SMALL portion of a " +
                "file or result at a time (use pagination/offset/line-range/chunk parameters where " +
                "available), filter or search for just the specific information you actually need " +
                "instead of dumping an entire file/output, avoid loading huge files or tool results " +
                "in full, and prefer narrower, more targeted tool calls in general. Continue the " +
                "task now using a leaner approach.";

            JsonArray contentArray;
            if (lastMsg["content"] is JsonArray existingArray)
            {
                contentArray = existingArray;
            }
            else
            {
                contentArray = new JsonArray();
                if (lastMsg["content"] is JsonValue textVal && textVal.TryGetValue(out string? text))
                    contentArray.Add(new JsonObject { ["type"] = "text", ["text"] = text });
                lastMsg["content"] = contentArray;
            }

            contentArray.Add(new JsonObject { ["type"] = "text", ["text"] = note });

            logger.LogWarning(
                $"[Context-length rollback {attemptNumber}/{maxAttempts}] The prompt exceeded the " +
                $"model's max context window. Rolled back the last round{toolsMentioned} and " +
                "injected a corrective note telling the model to use a smarter/leaner approach, " +
                "then retrying.");

            return true;
        }

        /// <summary>
        /// The clock of a NEW turn. It is added to the user message (NOT the system prompt), because the system prompt is
        /// part of the prompt-cache prefix and must stay byte-identical across calls, restarts and resumes.
        /// </summary>
        private static string AddClockToPrompt(string prompt)
        {
            DateTime now = DateTime.Now;
            string clock =
                $"[Runtime context — current date & time: {now:yyyy-MM-dd HH:mm:ss} ({now:dddd}). " +
                "Treat this as ground truth for 'today', 'now', or any relative date " +
                "('yesterday', 'last week', 'this quarter') — never guess the current date from training data.]";
            return string.IsNullOrEmpty(prompt) ? clock : prompt + "\n\n" + clock;
        }

        private static string BuildEnrichedSystemPrompt(string basePrompt)
        {
            // STATIC text only. No DateTime, no random ids, no counters: see the CACHE RULE in RunLoopAsync.
            string runtimeBlock =
                "\n\n" +
                "════════════════════════════════════════════════════════════════\n" +
                " RUNTIME CONTEXT (injected automatically)\n" +
                "════════════════════════════════════════════════════════════════\n" +
                "The current date & time is given at the end of the user's prompt of each turn " +
                "(a line starting with '[Runtime context'). Use it as ground truth for 'today', 'now', " +
                "or any relative date — never guess the current date from training data.\n\n" +
                "BUG REPORT TOOL (bug_report) — NARROW scope: use it ONLY when a tool you " +
                "actually called during this task misbehaved (errored, threw an exception, " +
                "timed out, or returned an obviously wrong/unexpected/garbage result).\n" +
                "TOOL-ERROR RECOVERY PROTOCOL (the #1 correct trigger): if any tool call " +
                "errors out or returns a wrong/unexpected/empty result, do NOT give up after " +
                "one attempt — retry the SAME tool with different/corrected parameters to " +
                "confirm it is genuinely broken. Once confirmed (whether or not a working " +
                "approach was eventually found), call " +
                "bug_report(title, tool_name, issue, evidence, task): 'tool_name' = the exact " +
                "tool that misbehaved; 'issue' = what you tried to do, what you expected, and " +
                "what happened instead; 'evidence' = the exact parameters used and the exact " +
                "error/wrong output text, with any secrets/tokens/credentials SANITIZED to " +
                "'[REDACTED]'; 'task' = a concrete to-do for the developer to fix it.\n" +
                "Do NOT call bug_report for anything else — not for general ideas, process " +
                "gaps, or observations unrelated to a tool actually malfunctioning. If nothing " +
                "anomalous happened with any tool this session, do nothing on this front. If " +
                "you notice something worth mentioning that is NOT a tool malfunction, just " +
                "add a brief note in your final summary to the user instead of logging it.\n";

            return string.IsNullOrEmpty(basePrompt)
                ? runtimeBlock.TrimStart()
                : basePrompt + runtimeBlock;
        }

        /// <summary>
        /// Reads the usage of ONE model call and prices it right away with the model that made the call
        /// (the tier of that call's prompt size included, see <see cref="ModelPricing.WithCost"/>). The dollars travel inside
        /// the usage, so a total of calls from different models (Sub Agent on Sonnet + Workers on Haiku) stays correct.
        /// </summary>
        private static TokenUsage ReadUsage(JsonObject resp, string? modelName)
        {
            JsonNode? u = resp["usage"];
            if (u == null) return default;
            var usage = new TokenUsage
            {
                InputTokens                = u["input_tokens"]?.GetValue<int>()                   ?? 0,
                OutputTokens               = u["output_tokens"]?.GetValue<int>()                  ?? 0,
                CacheCreationInputTokens   = u["cache_creation_input_tokens"]?.GetValue<int>()    ?? 0,
                CacheCreation1hInputTokens = u["cache_creation_1h_input_tokens"]?.GetValue<int>() ?? 0,
                CacheReadInputTokens       = u["cache_read_input_tokens"]?.GetValue<int>()        ?? 0,
                CacheTtl1h                 = u["cache_ttl_1h"]?.GetValue<bool>()                  ?? false,
            };
            return ModelPricing.WithCost(modelName, usage);
        }

        private static void RedactProcessedImages(JsonArray messages, string? evidenceDir)
        {
            var toolNameById = new System.Collections.Generic.Dictionary<string, string>();
            foreach (JsonNode? message in messages)
            {
                if (message?["role"]?.GetValue<string>() != "assistant") continue;
                if (message["content"] is not JsonArray assistantBlocks) continue;

                foreach (JsonNode? block in assistantBlocks)
                {
                    if (block?["type"]?.GetValue<string>() != "tool_use") continue;
                    string? id   = block["id"]?.GetValue<string>();
                    string? name = block["name"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(name))
                        toolNameById[id!] = name!;
                }
            }

            foreach (JsonNode? message in messages)
            {
                if (message?["role"]?.GetValue<string>() != "user") continue;

                if (message["content"] is not JsonArray toolResultsArray) continue;

                foreach (JsonNode? toolResult in toolResultsArray)
                {
                    if (toolResult?["type"]?.GetValue<string>() != "tool_result") continue;

                    string? toolUseId = toolResult["tool_use_id"]?.GetValue<string>();
                    if (toolUseId != null &&
                        toolNameById.TryGetValue(toolUseId, out string? toolName) &&
                        GTA.Tools.ImageUtils.ShouldAlwaysKeepImage(toolName))
                    {
                        continue;
                    }

                    if (toolResult["content"] is not JsonArray contentBlocks) continue;

                    for (int i = 0; i < contentBlocks.Count; i++)
                    {
                        JsonNode? block = contentBlocks[i];
                        // A video (read_video, Gemini only) is shown to the model once. After that it is dropped from the
                        // history: it must not be sent again on every call, it would be a dead link after 48 hours (Files API),
                        // and Claude / GPT must never find a video block in a chat that was switched to them.
                        if (block?["type"]?.GetValue<string>() == "video")
                        {
                            contentBlocks[i] = new JsonObject
                            {
                                ["type"] = "text",
                                ["text"] = "[A video was attached here. The model has watched it, so it was removed from the history " +
                                           "to prevent re-sending. Call read_video again if you need to watch it again.]",
                            };
                            continue;
                        }

                        if (block?["type"]?.GetValue<string>() != "image") continue;

                        string mediaType = block["source"]?["media_type"]?.GetValue<string>()
                                           ?? "image";
                        string? data = block["source"]?["data"]?.GetValue<string>();

                        string replacementText;

                        string? savedPath = null;
                        long    savedSize  = 0;
                        if (!string.IsNullOrEmpty(evidenceDir) && !string.IsNullOrEmpty(data))
                        {
                            savedPath = GTA.Tools.ImageEvidenceStore.TrySaveBase64ToFile(
                                data!, mediaType, evidenceDir!, out savedSize);
                        }

                        replacementText = savedPath != null
                            ? GTA.Tools.ImageEvidenceStore.BuildMarkerText(savedPath, mediaType, savedSize)
                            : $"[{mediaType} — image data redacted from history " +
                              "after LLM processing to prevent re-transmission]";

                        contentBlocks[i] = new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = replacementText,
                        };
                    }
                }
            }
        }

    }
}
