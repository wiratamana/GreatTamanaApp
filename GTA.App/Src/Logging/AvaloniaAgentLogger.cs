using System;
using GTA.Core;
using GTA.Tools;
using Avalonia.Threading;

namespace GTA.App;

public sealed class AvaloniaAgentLogger : IAgentLogger
{
    private readonly LlmChatWindow _window;
    private readonly ChatSession   _session;

    private string? _lastToolName;

    // True once the whole chat was saved in the current round (reset by LogRound); see LogToolCallFull.
    private bool _checkpointedThisRound;

    public AvaloniaAgentLogger(LlmChatWindow window, ChatSession session)
    {
        _window  = window  ?? throw new ArgumentNullException(nameof(window));
        _session = session ?? throw new ArgumentNullException(nameof(session));
    }

    public void LogInfo   (string message) => Post(message);

    // Warnings and errors also go to journal.txt. Before, an API error (for example "prompt is too long") was only shown
    // in the UI and the session log, so the journal of a failed turn looked clean and nobody could find the reason.
    public void LogWarning(string message)
    {
        ConversationPersistence.AppendJournal(_session.Id, "WARNING", message);
        Post($"⚠  {message}");
    }

    public void LogError(string message)
    {
        ConversationPersistence.AppendJournal(_session.Id, "ERROR", message);
        Post($"✗  {message}");
    }

    /// <summary>
    /// The model call failed for good and the turn ends without an answer (the loop just returns, no exception).
    /// Writes it to the journal and marks the turn as failed. LastTurnHadError was always false for this case before,
    /// so a Task step with such a failure was shown as "done" and the next steps ran on an unfinished result.
    /// </summary>
    public void LogTurnFailed(string reason)
    {
        ConversationPersistence.AppendJournal(_session.Id, "TURN FAILED", reason);
        _session.Runtime.LastTurnHadError = true;
    }

    /// <summary>A cache keep-alive ping finished: always write it to the session log, and show it in the chat (see AddCacheKeepAliveNote).</summary>
    public void LogCacheKeepAlive(int pingNumber, bool ok, TokenUsage usage, string? error)
    {
        string line = ok
            ? $"ping #{pingNumber} ok | read={usage.CacheReadInputTokens:N0} write={usage.CacheCreationInputTokens:N0} uncached-in={usage.InputTokens:N0} out={usage.OutputTokens:N0}" +
              (string.IsNullOrEmpty(error) ? "" : $" | {error}")
            : $"ping #{pingNumber} FAILED | {error}";
        SessionFileLogger.Log("KEEPALIVE", line);
        // Also in journal.txt: before, a cache that expired during a long tool left no trace there.
        ConversationPersistence.AppendJournal(_session.Id, "KEEPALIVE", line);
        _window.AddCacheKeepAliveNote(_session, pingNumber, ok, usage, error);
    }

    /// <summary>Keep-alive switched between the 5-minute and the 1-hour mode (Claude waits for Gemini): status line + journal + session log.</summary>
    public void LogCacheMode(bool oneHour, string detail)
    {
        string text = (oneHour ? "⏳ 1h cache: " : "⏱ 5 min cache: ") + detail;
        SessionFileLogger.Log("KEEPALIVE", text);
        ConversationPersistence.AppendJournal(_session.Id, "CACHE MODE", text);
        Post(text);
    }

    /// <summary>Creates a foldable "Round N" section in the chat window.</summary>
    public void LogRound(int round)
    {
        _checkpointedThisRound = false;
        ConversationPersistence.AppendJournal(_session.Id, $"ROUND {round}", "model call starts");

        if (Dispatcher.UIThread.CheckAccess())
            _window.BeginRoundSection(_session, round);
        else
            Dispatcher.UIThread.Post(() => _window.BeginRoundSection(_session, round));
    }

    public void OnConnectionWait(bool connecting, Action? cancelCurrentAttempt = null)
    {
        if (Dispatcher.UIThread.CheckAccess())
            _window.SetConnectingState(_session, connecting, cancelCurrentAttempt);
        else
            Dispatcher.UIThread.Post(() => _window.SetConnectingState(_session, connecting, cancelCurrentAttempt));
    }

    /// <summary>Suppressed (no status line — the renderer's OnBlockStart("tool_use") already creates a foldable tool-call widget that shows the tool name).</summary>
    public void LogToolCall(string toolName, string inputPreview) => _lastToolName = toolName;

    public void LogToolCall(string toolName, string toolId, string inputPreview)
    {
        _lastToolName = toolName;

        // Called right BEFORE the tool executes.
        // 1) Route this tool's live output to ITS OWN widget. All widgets of a response already exist here, so the
        //    "current panel" would otherwise be the LAST widget of the batch. Posted in order with the progress lines.
        _window.ActivateToolProgress(_session, toolId);

        // 2) The live Edit/Remove card reads the lines that are about to be deleted, so it can show them in red.
        FileToolCard.SnapshotBeforeExecute(toolId);
    }
    /// <summary>
    /// Write-ahead log, called right before the tool executes: the complete tool input goes to the journal and, once
    /// per round before the FIRST tool runs, the WHOLE chat is saved (session.json overwritten).
    /// </summary>
    public void LogToolCallFull(string toolName, string toolId, string fullInputJson)
    {
        const int MaxJournalInput = 20000;
        string input = fullInputJson.Length > MaxJournalInput
            ? fullInputJson[..MaxJournalInput] + $"… (+{fullInputJson.Length - MaxJournalInput} chars)"
            : fullInputJson;
        ConversationPersistence.AppendJournal(_session.Id, $"TOOL CALL {toolName} id={toolId}", input);

        if (!_checkpointedThisRound)
        {
            _checkpointedThisRound = true;
            _window.CheckpointSessionBlocking(_session, $"before tool '{toolName}'");
        }
    }


    /// <summary>A parallel Sub Agent / Gemini call waits for a free slot (queued) or got one: the tool card shows it.</summary>
    public void LogToolQueued(string toolId, bool queued, int maxParallel)
    {
        ConversationPersistence.AppendJournal(_session.Id, queued ? "TOOL QUEUED" : "TOOL DEQUEUED",
            $"id={toolId} (max {maxParallel} parallel)");
        _window.SetToolQueued(_session, toolId, queued, maxParallel);   // posts to the UI thread itself
    }

    public void LogToolProgress(string toolName, string message)
    {
        if (Dispatcher.UIThread.CheckAccess())
            _window.AppendToolProgressLine(_session, message);
        else
            Dispatcher.UIThread.Post(() => _window.AppendToolProgressLine(_session, message));
    }

    /// <summary>Legacy, non-id-aware overload — kept only to satisfy the IAgentLogger interface contract.</summary>
    public void LogToolResult(string fullResult)
    {
        const int MaxPreview = 500;
        string preview = fullResult.Length > MaxPreview
            ? fullResult[..MaxPreview] + $"… (+{fullResult.Length - MaxPreview} chars)"
            : fullResult;
        SessionFileLogger.LogVerbose("TOOL_RESULT", SecretRedactor.Redact(preview));
    }

    /// <summary>Bug 3/4 fix: Set the FULL result on the tool-call widget identified by toolId.</summary>
    public void LogToolResult(string toolId, string fullResult)
    {
        string? toolName = _lastToolName;
        _lastToolName = null;

        string redacted;
        try
        {
            string evidenceDir = ConversationPersistence.EvidenceDir(_session.Id);
            redacted = ImageEvidenceStore.SaveAndRedact(fullResult, evidenceDir, toolName, forDisplay: true);
        }
        catch (Exception ex)
        {
            SessionFileLogger.LogException($"Evidence save/redact failed for tool '{toolName}'", ex);
            redacted = fullResult; // never let evidence-saving break the chat
        }

        const int MaxPreview = 500;
        string preview = redacted.Length > MaxPreview
            ? redacted[..MaxPreview] + $"… (+{redacted.Length - MaxPreview} chars)"
            : redacted;
        SessionFileLogger.LogVerbose("TOOL_RESULT", SecretRedactor.Redact(preview));
        // Journal: result right after the tool ends (capped; the full result is in session.json).
        const int MaxJournalResult = 4000;
        string journalResult = redacted.Length > MaxJournalResult
            ? redacted[..MaxJournalResult] + $"… (+{redacted.Length - MaxJournalResult} chars, full text in session.json)"
            : redacted;
        ConversationPersistence.AppendJournal(_session.Id, $"TOOL RESULT {toolName ?? "?"} id={toolId}", journalResult);


        _window.SetToolResult(_session, toolId, redacted);      // update live UI widget
        _window.CompleteLastToolRecord(_session, redacted);     // Task 1 fix: persist in history
    }

    public void LogToolAbandoned(string toolId, string reason)
    {
        SessionFileLogger.Log("TOOL_ABANDONED", $"{toolId}: {reason}");
        ConversationPersistence.AppendJournal(_session.Id, "TOOL ABANDONED", $"id={toolId} reason={reason}");

        if (Dispatcher.UIThread.CheckAccess())
            _window.MarkToolAbandoned(_session, toolId, reason);
        else
            Dispatcher.UIThread.Post(() => _window.MarkToolAbandoned(_session, toolId, reason));
    }

    /// <summary>Suppressed: stop-reason details ("end_turn", "tool_use") are internal API details and add noise without helping the user.</summary>
    public void LogStopReason(string reason) { /* suppressed */ }

    public void LogInjection(PendingInjection injection)
    {
        if (Dispatcher.UIThread.CheckAccess())
            _window.AddInjectionWidget(_session, injection);
        else
            Dispatcher.UIThread.Post(() => _window.AddInjectionWidget(_session, injection));
    }

    /// <summary>Display a styled token-usage banner inside the active turn bubble.</summary>
    public void LogTokenUsage(TokenUsage usage, bool isFinal = false)
    {
        // Per-round token lines are verbose-only (noise); the final per-turn total is
        // always logged (and also appended to logs/token_costs.txt).
        if (isFinal)
            SessionFileLogger.Log("TOKENS",
                $"Session total — " +
                $"In={usage.InputTokens:N0}  Out={usage.OutputTokens:N0}  " +
                $"CacheWrite={usage.CacheCreationInputTokens:N0} (1h={usage.CacheCreation1hInputTokens:N0})  CacheRead={usage.CacheReadInputTokens:N0}");
        else
            SessionFileLogger.LogVerbose("TOKENS",
                $"Turn — " +
                $"In={usage.InputTokens:N0}  Out={usage.OutputTokens:N0}  " +
                $"CacheWrite={usage.CacheCreationInputTokens:N0} (1h={usage.CacheCreation1hInputTokens:N0})  CacheRead={usage.CacheReadInputTokens:N0}");
        _window.AddTokenUsageBanner(_session, usage, isFinal);
    }

    /// <summary>A batch of Sub Agents (with their Workers) finished: its tokens are part of this chat's session total.</summary>
    public void LogDispatchedUsage(TokenUsage usage) => _window.AddDispatchedUsage(_session, usage);

    /// <summary>The history was just replaced (context shrink): save the whole chat now and wait until the file is written.</summary>
    public void CheckpointHistory(string reason) => _window.CheckpointSessionBlocking(_session, reason);

    public bool LastCallExceededContextLength { get; set; }

    /// <summary>This session's pause gate. A dispatched sub agent checks it before every round.</summary>
    public IPromptInjectionQueue? PauseGate => _session.Runtime;

    /// <summary>
    /// The twin session (and its own task text) of every sub agent that is running right now, keyed by the logger
    /// BeginSubAgentDispatch returned for it. A dictionary (not one field), because sub agents run in PARALLEL.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<IAgentLogger, (ChatSession Twin, string Task, string Provider)> _subAgentDispatches = new();
    /// <summary>The id of the session this logger writes to (a Sub Agent's logger: its twin). The pause file remembers it.</summary>
    public string? SessionId => _session.Id;

    /// <summary>Value of <c>DisplaySubAgentDispatch.Provider</c> for a Worker (a helper dispatched by a Sub Agent, level 2).</summary>
    internal const string WorkerProvider = "worker";

    /// <summary>
    /// True when this logger writes into the chat of a dispatched Sub Agent (a twin session), not into a normal chat or a Task step.
    /// An agent dispatched from such a chat is a WORKER (the dispatch tree has 2 levels: Sub Agent → Worker).
    /// </summary>
    private bool IsSubAgentSession => _session.ParentSessionId != null;

    /// <summary>
    /// A Sub Agent that was paused (maybe before an app restart) continues: re-attach to its EXISTING twin session
    /// instead of creating a new one. Falls back to a normal new dispatch when the twin is gone.
    /// </summary>
    public (IAgentLogger logger, IStreamRenderer renderer) ResumeSubAgentDispatch(
        string twinSessionId, string task, string modelName, IStreamRenderer mainRenderer)
    {
        ChatSession? twin = null;
        using var doneSignal = new System.Threading.ManualResetEventSlim(false);

        void DoWork()
        {
            try
            {
                twin = _window.RestoreSubAgentTwinSession(twinSessionId, modelName);
                if (twin != null)
                {
                    _session.Runtime.BeginSubAgentRun();
                    _window.RefreshInjectButtonLabel();
                }
            }
            finally
            {
                doneSignal.Set();
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
            DoWork();
        else
            Dispatcher.UIThread.Post(DoWork);

        doneSignal.Wait();

        if (twin == null)
            return BeginSubAgentDispatch(task, modelName, mainRenderer);   // twin is gone: start a fresh twin

        var subLogger = new AvaloniaAgentLogger(_window, twin);
        _subAgentDispatches[subLogger] = (twin, task, IsSubAgentSession ? WorkerProvider : "");
        return (subLogger, new AvaloniaStreamRenderer(_window, twin));
    }


    public (IAgentLogger logger, IStreamRenderer renderer) BeginSubAgentDispatch(
        string task, string modelName, IStreamRenderer mainRenderer)
    {
        ChatSession? twin = null;
        using var doneSignal = new System.Threading.ManualResetEventSlim(false);

        void DoWork()
        {
            try
            {
                _session.Runtime.BeginSubAgentRun(); // info only — does NOT touch any pause/hold
                _window.RefreshInjectButtonLabel();

                // This logger writes into a Sub Agent's own chat → the new agent is a WORKER (level 2), nested under it.
                twin = _window.CreateSubAgentTwinSession(_session, task, modelName, worker: IsSubAgentSession);
            }
            finally
            {
                doneSignal.Set(); // never leave the caller waiting forever, also when the UI code throws
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
            DoWork();
        else
            Dispatcher.UIThread.Post(DoWork);

        doneSignal.Wait();

        if (twin == null)
            throw new InvalidOperationException("The Sub Agent's twin session could not be created.");

        var subLogger = new AvaloniaAgentLogger(_window, twin);
        _subAgentDispatches[subLogger] = (twin, task, IsSubAgentSession ? WorkerProvider : "");
        return (subLogger, new AvaloniaStreamRenderer(_window, twin));
    }
    /// <summary>
    /// summon_gemini: opens the twin chat session of a Gemini session (nested under this chat, like a Sub Agent) and returns
    /// the logger + the Gemini renderer that write into it. Closed with <see cref="EndSubAgentDispatch"/>, which shows the
    /// "✨ Gemini report" card in this chat.
    /// </summary>
    public (IAgentLogger logger, IGeminiStreamRenderer renderer) BeginGeminiSummon(string task, string modelName)
    {
        ChatSession? twin = null;
        using var doneSignal = new System.Threading.ManualResetEventSlim(false);

        void DoWork()
        {
            try
            {
                _session.Runtime.BeginSubAgentRun();   // info only — does NOT touch any pause/hold
                _window.RefreshInjectButtonLabel();

                twin = _window.CreateSubAgentTwinSession(_session, task, modelName, gemini: true);
            }
            finally
            {
                doneSignal.Set();   // never leave the caller waiting forever, also when the UI code throws
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
            DoWork();
        else
            Dispatcher.UIThread.Post(DoWork);

        doneSignal.Wait();

        if (twin == null)
            throw new InvalidOperationException("The Gemini session's twin chat could not be created.");

        var subLogger = new AvaloniaAgentLogger(_window, twin);
        _subAgentDispatches[subLogger] = (twin, task, "gemini");
        return (subLogger, new GeminiStreamRenderer(_window, twin));
    }

    public void EndSubAgentDispatch(IAgentLogger subLogger, bool success, string message)
    {
        if (!_subAgentDispatches.TryRemove(subLogger, out var dispatch)) return;

        var (twin, task, provider) = dispatch;

        using var doneSignal = new System.Threading.ManualResetEventSlim(false);

        void DoWork()
        {
            try
            {
                _window.FinishSubAgentTwinSession(twin, success, message);
                _window.AddSubAgentDispatchWidget(_session, twin.Id, task, success, message, provider);

                _session.Runtime.EndSubAgentRun();   // BUG FIX: used to call Resume() and wipe the inject popup's pause
                _window.RefreshInjectButtonLabel();
            }
            finally
            {
                doneSignal.Set();
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
            DoWork();
        else
            Dispatcher.UIThread.Post(DoWork);

        doneSignal.Wait();
    }

    private void Post(string msg)
    {
        if (Dispatcher.UIThread.CheckAccess())
            _window.AddStatusLine(_session, msg);
        else
            Dispatcher.UIThread.Post(() => _window.AddStatusLine(_session, msg));
    }
}
