using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using GTA.Core;

namespace GTA.App;

public partial class LlmChatWindow
{

    public void AppendLog(string message, bool toFile = true)
    {
        if (toFile) SessionFileLogger.Log(message);

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() =>
            {
                _logQueue.Enqueue($"[{DateTime.Now:HH:mm:ss}] {message}");
                while (_logQueue.Count > MaxLogLines) _logQueue.Dequeue();
            });
            return;
        }
        _logQueue.Enqueue($"[{DateTime.Now:HH:mm:ss}] {message}");
        while (_logQueue.Count > MaxLogLines) _logQueue.Dequeue();
    }

    public void NotifyScreenshot(string path) =>
        AppendLog($"Screenshot saved → {path}");

    public void AddStatusLine(ChatSession session, string text)
    {
        if (text.StartsWith("⚠") || text.StartsWith("✗"))
            SessionFileLogger.Log("STATUS", text);
        else
            SessionFileLogger.LogVerbose("STATUS", text);

        // Remember failures for the remote API (first line + later lines, capped). Reset at the start of the next turn.
        if (text.StartsWith("✗"))
        {
            string? prev = session.Runtime.LastTurnErrorText;
            string  next = prev == null ? text : prev + " | " + text;
            session.Runtime.LastTurnErrorText = next.Length > 800 ? next[..800] : next;
        }
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => AddStatusLineCore(session, text));
            return;
        }
        AddStatusLineCore(session, text);
    }

    private void AddStatusLineCore(ChatSession session, string text)
    {
        var statusBlock = new TextBlock
        {
            Text         = text,
            FontSize     = 11,
            FontFamily   = new FontFamily("Consolas, Courier New, monospace"),
            Foreground   = ColMuted,
            Opacity      = 0.85,
            Margin       = new Thickness(4, 1, 4, 1),
            TextWrapping = TextWrapping.Wrap,
        };

        var runtime = session.Runtime;

        if (runtime.CurrentRoundContentPanel != null)
        {
            var log = runtime.CurrentRoundContentPanel.Children;
            log.Add(statusBlock);
            // MEMORY: the raw log of one round is a debugging view that is never saved; keep only its newest lines.
            const int MaxRoundLogLines = 60;
            if (log.Count > MaxRoundLogLines)
                log.RemoveRange(0, log.Count - MaxRoundLogLines);
        }
        else if (runtime.CurrentTurnContentPanel != null)
            runtime.CurrentTurnContentPanel.Children.Add(statusBlock);
        else
            runtime.MessagesPanel?.Children.Add(statusBlock);

        ScrollToBottom(session);
    }

    public void SetConnectingState(ChatSession session, bool connecting, Action? cancelCurrentAttempt)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SetConnectingState(session, connecting, cancelCurrentAttempt));
            return;
        }

        var runtime = session.Runtime;
        runtime.CurrentCancelAttempt = connecting ? cancelCurrentAttempt : null;

        if (runtime.CurrentRoundStopwatch != null)
        {
            if (connecting)
                runtime.CurrentRoundStopwatch.Start(); // idempotent — resumes if already running
            else
                runtime.CurrentRoundStopwatch.Stop();
        }

        if (ReferenceEquals(session, _current))
            RefreshChromeForActiveSession();
    }

    private void RefreshChromeForActiveSession()
    {
        var session = _current;

        // "running" = the big button is ⏹ Stop. A chat that is PAUSED still runs (its loop holds at the end of a round),
        // and a chat that is only paused in the pause file (after an app start) counts as running too: it can be stopped.
        var  owner   = session == null ? null : ResolvePauseOwner(session);
        bool running = session != null &&
                       (IsSessionRunning(session) || (owner != null && owner.Runtime.RestoredPause != null));

        // While paused (or while the global ⏸ Pause is on) NO new chat message can be sent: the input box, ➤ Send and ⑂ Fork
        // are disabled. (Queueing a message for the next round is done in the 💉 Inject window.)
        // A chat that does not run (e.g. an INTERRUPTED one) is never "paused": the pause only touches what runs.
        bool paused       = running && (owner?.IsPaused ?? false);
        bool sendBlocked  = !running && _globalPauseRequested;

        _inputBox.IsEnabled        = !running && !sendBlocked;
        _sendButton.IsEnabled      = !sendBlocked;
        _forkSendButton.IsEnabled  = !sendBlocked;
        _sendButton.Content        = running ? "⏹" : "➤";
        ToolTip.SetTip(_sendButton, running
            ? (paused ? "Stop — throws the paused work away" : "Stop")
            : (sendBlocked ? "Everything is paused. Click ▶ Resume at the top right first." : null));

        UiTheme.StyleButton(_sendButton,
            running ? ColRunningRed : ColAccent,
            Brushes.White);

        // Retry only works while a connection attempt is in flight. A paused chat holds BETWEEN rounds, so it is inactive.
        bool canRetryNow = running && session?.Runtime.CurrentCancelAttempt != null;
        _retryButton.IsEnabled = canRetryNow;
        UiTheme.StyleButton(_retryButton,
            canRetryNow ? ColRetryAmber : ColDisabled,
            canRetryNow ? Brushes.White : ColMuted,
            disabledBackground: ColDisabled,
            disabledForeground: ColMuted);

        _sessionPauseState = -1;   // force a repaint of the ⏸ / ▶ button below
        RefreshPauseButtonLabel();
    }

    public void AddTokenUsageBanner(ChatSession session, TokenUsage usage, bool isFinal)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => AddTokenUsageBanner(session, usage, isFinal));
            return;
        }

        var runtime = session.Runtime;

        // The agentic loop is done: the last round ends now, and the whole turn ends now ("Session total" shows start + duration).
        if (isFinal)
        {
            DateTimeOffset endedAt = DateTimeOffset.Now;
            CloseCurrentRound(session, endedAt);
            if (runtime.CurrentTurnMessage != null)
                runtime.CurrentTurnMessage.TurnEndedAt = endedAt;
        }

        // A turn that was resumed after an app restart continues in the same bubble: the loop only knows the usage of
        // the part AFTER the resume, so the part before it (saved in the bubble) is added to the final total.
        if (isFinal) usage = runtime.TurnUsageBase + usage;

        runtime.CurrentTurnUsageTotal = isFinal ? usage : runtime.CurrentTurnUsageTotal + usage;

        if (runtime.CurrentTurnMessage != null)
        {
            runtime.CurrentTurnMessage.ModelName = runtime.CurrentTurnModelName;
            runtime.CurrentTurnMessage.Usage     = runtime.CurrentTurnUsageTotal;
            runtime.CurrentTurnMessage.CostUsd   = ModelPricing.TryComputeCost(
                runtime.CurrentTurnModelName, runtime.CurrentTurnUsageTotal, out double totalCostUsd)
                ? totalCostUsd
                : (double?)null;
        }

        double? rowCostUsd = ModelPricing.TryComputeCost(runtime.CurrentTurnModelName, usage, out double c)
            ? c
            : (double?)null;
        if (isFinal)
            AppendSessionTokenCostToFile(session, runtime.CurrentTurnModelName, usage, rowCostUsd);

        var roundRecord = runtime.CurrentRoundRecord;
        if (!isFinal && roundRecord != null)
        {
            // Per-round numbers live in the hover popup of the round number (and are saved with the chat).
            roundRecord.Usage          = usage;
            roundRecord.CostUsd        = rowCostUsd;
            roundRecord.ElapsedSeconds = runtime.CurrentRoundStopwatch?.Elapsed.TotalSeconds;

            // Cache break (read clearly below what the previous round left in the cache): the round number turns red.
            var turnRounds = runtime.CurrentTurnMessage?.Rounds;
            if (turnRounds != null)
                DisplayRound.UpdateCacheBreak(turnRounds, turnRounds.IndexOf(roundRecord), runtime.CurrentTurnModelName);

            if (runtime.CurrentRoundBadge != null)
            {
                ToolTip.SetTip(runtime.CurrentRoundBadge, BuildRoundTooltip(roundRecord));
                ApplyRoundTtlMark(runtime.CurrentRoundBadge, roundRecord);   // amber pill when 1h cache TTL was used
                ApplyRoundCacheBreakMark(runtime.CurrentRoundBadge, roundRecord);   // red pill when the prompt cache broke
            }
        }
        else
        {
            var row = BuildTokenUsageRow(usage, isFinal, rowCostUsd, isFinal ? runtime.CurrentTurnMessage : null, isFinal ? session : null);
            if (runtime.CurrentTurnContentPanel != null)
                runtime.CurrentTurnContentPanel.Children.Add(row);
            else
                runtime.MessagesPanel?.Children.Add(row);
        }

        ScrollToBottom(session);
    }

    /// <summary>
    /// A batch of dispatched Sub Agents finished (each one already includes its own Workers). Adds their tokens to the running total
    /// of this turn and to the saved message, so the "Session total" = this chat + all Sub Agents + all Workers, and a pause that
    /// is saved afterwards keeps it. The per-round numbers (the round's hover popup) are NOT touched. Safe to call from any thread.
    /// </summary>
    public void AddDispatchedUsage(ChatSession session, TokenUsage usage)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => AddDispatchedUsage(session, usage));
            return;
        }

        var runtime = session.Runtime;
        runtime.CurrentTurnUsageTotal = runtime.CurrentTurnUsageTotal + usage;

        if (runtime.CurrentTurnMessage != null)
        {
            runtime.CurrentTurnMessage.ModelName = runtime.CurrentTurnModelName;
            runtime.CurrentTurnMessage.Usage     = runtime.CurrentTurnUsageTotal;
            runtime.CurrentTurnMessage.CostUsd   = ModelPricing.TryComputeCost(
                runtime.CurrentTurnModelName, runtime.CurrentTurnUsageTotal, out double totalCostUsd)
                ? totalCostUsd
                : (double?)null;
        }
    }

    // ── Cache keep-alive: visible note on the round ───────────────────────────────

    private static readonly SolidColorBrush KaOkBg      = new(Color.FromArgb(38,  70, 200, 120));
    private static readonly SolidColorBrush KaOkBorder  = new(Color.FromArgb(150, 90, 210, 140));
    private static readonly SolidColorBrush KaOkFg      = new(Color.FromRgb(130, 225, 165));
    private static readonly SolidColorBrush KaWarnBg    = new(Color.FromArgb(45,  235, 170, 50));
    private static readonly SolidColorBrush KaWarnBorder= new(Color.FromArgb(160, 240, 185, 80));
    private static readonly SolidColorBrush KaWarnFg    = new(Color.FromRgb(245, 200, 100));
    private static readonly SolidColorBrush KaBadBg     = new(Color.FromArgb(45,  230, 80, 80));
    private static readonly SolidColorBrush KaBadBorder = new(Color.FromArgb(160, 240, 110, 110));
    private static readonly SolidColorBrush KaBadFg     = new(Color.FromRgb(245, 140, 140));

    /// <summary>
    /// One-line text of the keep-alive result of a round. Used by the visible note AND the round's hover popup.
    /// Returns null when the round had no keep-alive ping at all.
    /// </summary>
    internal static string? BuildKeepAliveText(DisplayRound r)
    {
        if (r.KeepAlivePings <= 0 && r.KeepAliveFailures <= 0) return null;

        string text = r.KeepAlivePings > 0
            ? $"♻ Cache kept warm · {r.KeepAlivePings} ping{(r.KeepAlivePings == 1 ? "" : "s")} · " +
              $"read {r.KeepAliveReadTokens:N0} tokens · ${r.KeepAliveCostUsd:0.0000}"
            : "⚠ Cache keep-alive did not work";

        if (r.KeepAliveFailures > 0)
            text += $" · ⚠ {r.KeepAliveFailures} ping problem{(r.KeepAliveFailures == 1 ? "" : "s")}" +
                    (string.IsNullOrEmpty(r.KeepAliveLastError) ? "" : $" — last: {r.KeepAliveLastError}");
        return text;
    }

    /// <summary>
    /// Called (from any thread) after EACH cache keep-alive ping. Shows a green note under the long-running tool
    /// ("♻ Cache kept warm · 2 pings · read 116,391 tokens · $0.0117"), turns it amber/red when a ping failed or read
    /// nothing from the cache, colours the round number, and adds the same line to the round's hover popup.
    /// The numbers are saved with the chat (DisplayRound). The ping cost is NOT in the round's $ (it is in the session total).
    /// </summary>
    public void AddCacheKeepAliveNote(ChatSession session, int pingNumber, bool ok, TokenUsage usage, string? error)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => AddCacheKeepAliveNote(session, pingNumber, ok, usage, error));
            return;
        }

        var runtime = session.Runtime;
        var record  = runtime.CurrentRoundRecord;
        if (record == null) return;

        // A ping that worked but read NOTHING from the cache did not help: the cache was already gone, or the prefix differs.
        // The ping that makes the 1-hour entry (Claude waits for Gemini) is a success even when it read little or nothing.
        bool madeOneHour = ok && error != null && error.StartsWith(CacheKeepAliveNotes.OneHourCreated, StringComparison.Ordinal);
        bool hit = ok && (usage.CacheReadInputTokens > 0 || madeOneHour);

        if (ok)
        {
            record.KeepAliveReadTokens += usage.CacheReadInputTokens;
            if (ModelPricing.TryComputeCost(runtime.CurrentTurnModelName, usage, out double pingCost))
                record.KeepAliveCostUsd += pingCost;
        }
        if (hit)
        {
            record.KeepAlivePings++;

            // A failed ping before this one, now fixed by the immediate retry: keep the story in the line ("... → RECOVERED ...").
            if (!madeOneHour && !string.IsNullOrEmpty(error) && !string.IsNullOrEmpty(record.KeepAliveLastError))
                record.KeepAliveLastError += " → " + error;
        }
        else
        {
            record.KeepAliveFailures++;
            // The caller (CacheKeepAlive) says exactly WHY: network error, cache expired after a failed ping, ping too late, ...
            record.KeepAliveLastError = ok
                ? (error ?? "the ping found nothing in the cache (it expired, or the history changed)")
                : error;
        }

        string text = BuildKeepAliveText(record) ?? "";
        bool allBad  = record.KeepAlivePings == 0;
        bool someBad = record.KeepAliveFailures > 0;

        var bg     = allBad ? KaBadBg     : someBad ? KaWarnBg     : KaOkBg;
        var border = allBad ? KaBadBorder : someBad ? KaWarnBorder : KaOkBorder;
        var fg     = allBad ? KaBadFg     : someBad ? KaWarnFg     : KaOkFg;

        var note = runtime.CurrentKeepAliveNote;
        if (note == null)
        {
            note = new Border
            {
                CornerRadius        = new CornerRadius(6),
                BorderThickness     = new Thickness(1),
                Padding             = new Thickness(8, 3, 8, 3),
                Margin              = new Thickness(0, 2, 0, 2),
                HorizontalAlignment = HorizontalAlignment.Left,
                Child               = new TextBlock
                {
                    FontSize     = 11,
                    FontFamily   = new FontFamily("Consolas, Courier New, monospace"),
                    TextWrapping = TextWrapping.Wrap,
                },
            };
            runtime.CurrentKeepAliveNote = note;

            if (runtime.CurrentRoundItemsPanel != null)
                runtime.CurrentRoundItemsPanel.Children.Add(note);
            else if (runtime.CurrentTurnContentPanel != null)
                runtime.CurrentTurnContentPanel.Children.Add(note);
            else
                runtime.MessagesPanel?.Children.Add(note);
        }

        note.Background  = bg;
        note.BorderBrush = border;
        if (note.Child is TextBlock tb)
        {
            tb.Text       = text;
            tb.Foreground = fg;
        }
        ToolTip.SetTip(note,
            "Cache keep-alive: while a long tool runs (or the model thinks for a long time), a tiny request is sent every few minutes. " +
            "It reads the cached history, so the 5-minute cache does not expire and the next round does not " +
            "have to write the whole history again.");

        if (runtime.CurrentRoundBadge != null)
        {
            ToolTip.SetTip(runtime.CurrentRoundBadge, BuildRoundTooltip(record));
            ApplyRoundKeepAliveMark(runtime.CurrentRoundBadge, record);   // green round number
        }

        ScrollToBottom(session);
    }

    /// <summary>
    /// Adds up the assistant turns of a chat from the first one UP TO AND INCLUDING <paramref name="upTo"/> (every turn already
    /// includes its own rounds, its Sub Agents and Workers, and every round before AND after a context_shrink of that turn).
    /// "Up to" matters: when an old chat is reloaded, the row of turn 2 must not include turn 3. The turn that is just being
    /// finished is included: its message already carries the final usage when this is called.
    /// Returns the number of turns that had usage. Cost = sum of the turn costs that are known (an unpriced turn adds 0).
    /// </summary>
    internal static int SumChatUsage(ChatSession chat, ChatMessage upTo, out TokenUsage total, out double? totalCostUsd)
    {
        total        = default;
        totalCostUsd = null;
        int turns    = 0;
        foreach (ChatMessage m in chat.Messages)
        {
            if (m.Role == "assistant" && m.Usage.HasValue)
            {
                total += m.Usage.Value;
                turns++;
                if (m.CostUsd.HasValue) totalCostUsd = (totalCostUsd ?? 0) + m.CostUsd.Value;
            }
            if (ReferenceEquals(m, upTo)) break;
        }
        return turns;
    }

    /// <summary>
    /// The chip row of the tokens. For the FINAL row ("Session total") of a finished turn a second line shows when the
    /// agentic loop started and how long it took in total (paused time is not counted). <paramref name="turn"/> may be null.
    /// "Session total" is the total of THIS TURN (one prompt of the user, including all rounds before and after a context shrink).
    /// When <paramref name="chat"/> is given and the chat has 2+ finished turns, a third line shows the "Chat total" of ALL turns:
    /// a shrink happens in the middle of a long chat, and the cost of everything that built the big context before it
    /// would otherwise be nowhere in the last row.
    /// </summary>
    internal static Control BuildTokenUsageRow(TokenUsage usage, bool isFinal, double? costUsd, ChatMessage? turn = null,
                                               ChatSession? chat = null)
    {
        string label = isFinal ? "Session total" : "Tokens";

        var labelBlock = new TextBlock
        {
            Text              = "📊 " + label,
            FontSize          = 10,
            FontFamily        = new FontFamily("Consolas, Courier New, monospace"),
            Foreground        = ColMuted,
            Opacity           = 0.85,
            VerticalAlignment = VerticalAlignment.Center,
            Margin            = new Thickness(0, 0, 3, 0),
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing     = 4,
            Margin      = new Thickness(2, 3, 2, 0),
        };
        row.Children.Add(labelBlock);
        FillTokenChips(row, usage, costUsd);

        var both = new StackPanel { Orientation = Orientation.Vertical, Spacing = 0 };
        both.Children.Add(row);

        double? totalSeconds = isFinal && turn != null ? TurnTotalSeconds(turn) : null;
        if (totalSeconds != null)
        {
            // Second line: when the whole agentic run started + how long it took.
            var timeRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing     = 4,
                Margin      = new Thickness(2, 3, 2, 0),
            };
            timeRow.Children.Add(new TextBlock
            {
                Text              = "⏱ Total time",
                FontSize          = 10,
                FontFamily        = new FontFamily("Consolas, Courier New, monospace"),
                Foreground        = ColMuted,
                Opacity           = 0.85,
                VerticalAlignment = VerticalAlignment.Center,
                Margin            = new Thickness(0, 0, 3, 0),
            });
            timeRow.Children.Add(MakeTokenChip("Started", FormatStamp(turn!.Timestamp),            Color.FromRgb(120, 195, 205)));
            timeRow.Children.Add(MakeTokenChip("Took",    FormatDuration(totalSeconds.Value),      Color.FromRgb(185, 155, 240)));
            double paused = TurnPausedSeconds(turn);
            if (paused >= 1)
                timeRow.Children.Add(MakeTokenChip("Pause", FormatDuration(paused) + " not counted", Color.FromRgb(150, 150, 170)));
            both.Children.Add(timeRow);
        }

        // Third line: the whole chat (all turns). Only when it differs from the row above (2+ turns).
        if (isFinal && chat != null && turn != null)
        {
            int chatTurns = SumChatUsage(chat, turn, out TokenUsage chatUsage, out double? chatCost);
            if (chatTurns >= 2)
            {
                var chatRow = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing     = 4,
                    Margin      = new Thickness(2, 3, 2, 0),
                };
                chatRow.Children.Add(new TextBlock
                {
                    Text              = $"🧾 Chat total ({chatTurns} turns)",
                    FontSize          = 10,
                    FontFamily        = new FontFamily("Consolas, Courier New, monospace"),
                    Foreground        = ColMuted,
                    Opacity           = 0.85,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin            = new Thickness(0, 0, 3, 0),
                });
                FillTokenChips(chatRow, chatUsage, chatCost);
                both.Children.Add(chatRow);
            }
        }

        // Nothing but the first line: return it as it was (no extra wrapper panel). The row must lose its parent first.
        if (both.Children.Count == 1)
        {
            both.Children.Clear();
            return row;
        }
        return both;
    }

    // ── Time helpers (round popup + "Session total" row) ──────────────────────────

    /// <summary>"yy-MM-dd HH:mm" in local time, e.g. "26-11-20 12:31".</summary>
    internal static string FormatStamp(DateTimeOffset t) =>
        t.ToLocalTime().ToString("yy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>"4.2s", "3m 07s", "1h 05m 12s".</summary>
    internal static string FormatDuration(double seconds)
    {
        if (seconds < 0) seconds = 0;
        if (seconds < 60) return $"{seconds:F1}s";
        var t = TimeSpan.FromSeconds(Math.Round(seconds));
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}h {t.Minutes:D2}m {t.Seconds:D2}s"
            : $"{t.Minutes}m {t.Seconds:D2}s";
    }

    /// <summary>Seconds this turn spent paused (a pause widget that was resumed): the time between ⏸ and ▶, also across an app restart.</summary>
    internal static double TurnPausedSeconds(ChatMessage m)
    {
        double paused = 0;
        foreach (var p in m.PauseMarkers)
            if (p.ResumedAt.HasValue)
                paused += Math.Max(0, (p.ResumedAt.Value - p.PausedAt).TotalSeconds);
        return paused;
    }

    /// <summary>
    /// Total time the agentic loop needed for this turn: start (the bubble's timestamp) to end, minus the time it was
    /// paused. Null while the turn runs and for chats saved before this feature.
    /// </summary>
    internal static double? TurnTotalSeconds(ChatMessage m)
    {
        if (!m.TurnEndedAt.HasValue) return null;
        double total = (m.TurnEndedAt.Value - m.Timestamp).TotalSeconds - TurnPausedSeconds(m);
        return Math.Max(0, total);
    }

    /// <summary>
    /// Fixes the duration of the current round (model call + tools) at <paramref name="end"/> and refreshes its hover popup.
    /// Does nothing when there is no round or its duration is already known.
    /// </summary>
    private void CloseCurrentRound(ChatSession session, DateTimeOffset end)
    {
        var runtime = session.Runtime;
        var rec     = runtime.CurrentRoundRecord;
        if (rec == null || rec.DurationSeconds.HasValue) return;

        if (end < rec.Timestamp) end = rec.Timestamp;
        rec.DurationSeconds = (end - rec.Timestamp).TotalSeconds;
        rec.IsLive          = false;

        if (runtime.CurrentRoundBadge != null)
            ToolTip.SetTip(runtime.CurrentRoundBadge, BuildRoundTooltip(rec));
    }

    private static void FillTokenChips(Panel host, TokenUsage usage, double? costUsd)
    {
        host.Children.Add(MakeTokenChip("In",  $"{usage.InputTokens:N0}",  Color.FromRgb(160, 160, 190)));
        host.Children.Add(MakeTokenChip("Out", $"{usage.OutputTokens:N0}", Color.FromRgb(100, 200, 140)));

        if (usage.CacheReadInputTokens > 0)
            host.Children.Add(MakeTokenChip("Read", $"{usage.CacheReadInputTokens:N0}", Color.FromRgb(90, 160, 220)));

        if (usage.CacheCreationInputTokens > 0)
        {
            // Show the 1-hour part when there is one: it is billed at the higher CacheWrite1h price.
            string writeText = usage.CacheCreation1hInputTokens <= 0
                ? $"{usage.CacheCreationInputTokens:N0}"
                : usage.CacheCreation1hInputTokens >= usage.CacheCreationInputTokens
                    ? $"{usage.CacheCreationInputTokens:N0} (1h)"
                    : $"{usage.CacheCreationInputTokens:N0} (1h {usage.CacheCreation1hInputTokens:N0})";
            host.Children.Add(MakeTokenChip("Write", writeText, Color.FromRgb(210, 160, 80)));
        }

        if (usage.CacheTtl1h)
            host.Children.Add(MakeTokenChip("TTL", "1h", Color.FromRgb(245, 195, 90)));

        host.Children.Add(MakeTokenChip(
            "$", costUsd.HasValue ? $"{costUsd.Value:0.0000}" : "N/A",
            Color.FromRgb(230, 200, 90)));
    }

    private static Border MakeTokenChip(string key, string value, Color accent)
    {
        var tb = new TextBlock
        {
            FontSize          = 10,
            FontFamily        = new FontFamily("Consolas, Courier New, monospace"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        tb.Inlines!.Add(new Avalonia.Controls.Documents.Run(key + " ")
        {
            Foreground = new SolidColorBrush(Color.FromArgb(150, accent.R, accent.G, accent.B)),
        });
        tb.Inlines.Add(new Avalonia.Controls.Documents.Run(value)
        {
            Foreground = new SolidColorBrush(accent),
            FontWeight = FontWeight.SemiBold,
        });

        return new Border
        {
            Background      = new SolidColorBrush(Color.FromArgb(26, accent.R, accent.G, accent.B)),
            BorderBrush     = new SolidColorBrush(Color.FromArgb(70, accent.R, accent.G, accent.B)),
            BorderThickness = new Thickness(1),
            CornerRadius    = new CornerRadius(8),
            Padding         = new Thickness(6, 0, 6, 0),
            Child           = tb,
        };
    }

    private static readonly object _tokenCostFileLock = new();

    private static void AppendSessionTokenCostToFile(ChatSession session, string? modelName, TokenUsage usage, double? costUsd)
    {
        try
        {
            string logsDir = System.IO.Path.Combine(AppContext.BaseDirectory, "logs");
            Directory.CreateDirectory(logsDir);
            // A Sub Agent / Worker chat is already INSIDE the session total of the chat that dispatched it (that total = main chat +
            // all Sub Agents + all their Workers). Its line goes to a file of its own, so summing token_costs.txt
            // (publish\logs\Calc-DailyCost.ps1) does not count the same tokens twice. A Gemini session is NOT part of any total.
            bool insideParentTotal = session.ParentSessionId != null &&
                                     !(session.Title ?? string.Empty).StartsWith(GeminiTitlePrefix, StringComparison.Ordinal);
            string filePath = System.IO.Path.Combine(logsDir, insideParentTotal ? "token_costs_nested.txt" : "token_costs.txt");

            string costText = costUsd.HasValue ? $"${costUsd.Value:0.0000}" : "N/A";
            string modelText = string.IsNullOrWhiteSpace(modelName) ? "(unknown)" : modelName;
            string line =
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Session=\"{session.Title}\" (id={session.Id}) " +
                $"Model={modelText} " +
                $"In={usage.InputTokens:N0} Out={usage.OutputTokens:N0} " +
                $"Write$={usage.CacheCreationInputTokens:N0} (1h={usage.CacheCreation1hInputTokens:N0}) Cache✓={usage.CacheReadInputTokens:N0} " +
                $"Cost={costText}";

            lock (_tokenCostFileLock)
            {
                File.AppendAllText(filePath, line + Environment.NewLine, System.Text.Encoding.UTF8);
            }
        }
        catch
        {
        }
    }

    private void BeginSessionTurn(ChatSession session)
    {
        session.Runtime.IsProcessing = true;

        if (ReferenceEquals(session, _current))
            RefreshChromeForActiveSession();

        ShowProcessingBadge(session);
    }

    private void FinishSessionTurn(ChatSession session)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => FinishSessionTurn(session));
            return;
        }

        // Turn over (done, stopped or failed): the round that was open ends now (no-op when the final total already closed it).
        CloseCurrentRound(session, DateTimeOffset.Now);

        session.Runtime.ClearAfterTurnFinished();

        // The turn is over: a pause request / saved pause of it is pointless now (the entry leaves the pause file).
        ClearPauseState(session);

        // The turn is over (success, stop or error): clear the "killed mid-turn" marker and persist.
        session.TurnInProgress = false;
        ConversationPersistence.AppendJournal(session.Id, "TURN END",
            $"Turn finished (LastTurnHadError={session.Runtime.LastTurnHadError}).");
        ConversationPersistence.SaveSession(session);

        BumpSessionToTopAndRefreshTime(session);

        if (ReferenceEquals(session, _current))
            RefreshChromeForActiveSession();

        ShowDoneBadgeIfInactive(session);

        NotifyTurnFinishedIfWindowInactive(session);

        // MEMORY: a turn just ended — the heap is full of its garbage (big JSON strings, widgets). Compact it.
        MemoryGovernor.Request("turn finished");
    }
    /// <summary>
    /// Saves the WHOLE session (session.json overwritten) and returns only when the file is written. Called from the
    /// agent loop thread before the first tool of every round runs. The loop thread is blocked meanwhile, so nothing
    /// mutates the conversation history while the UI thread serializes it. Never throws; gives up after 30 s.
    /// </summary>
    public void CheckpointSessionBlocking(ChatSession session, string reason)
    {
        try
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                ConversationPersistence.SaveSession(session);
                return;
            }

            using var done = new System.Threading.ManualResetEventSlim(false);
            Dispatcher.UIThread.Post(() =>
            {
                try { ConversationPersistence.SaveSession(session); }
                finally { done.Set(); }
            });

            if (!done.Wait(TimeSpan.FromSeconds(30)))
                SessionFileLogger.Log("PERSISTENCE", $"Checkpoint ({reason}) timed out after 30 s for '{session.Title}'.");
        }
        catch (Exception ex)
        {
            SessionFileLogger.LogException($"Checkpoint ({reason}) failed for '{session.Title}'", ex);
        }
    }


    /// <summary>
    /// Pop-up card when a chat turn is DONE.
    /// - A STEP of a Task ("Task 1", "Task 2", ...): ALWAYS toasts, one card per step, also when the window is in front.
    /// - A normal chat: toasts when the window is in the background / minimized, or when the finished chat is not the one on screen.
    /// - Sub Agent / Worker chats: no toast (their parent chat toasts when it is done).
    /// </summary>
    private void NotifyTurnFinishedIfWindowInactive(ChatSession session)
    {
        try
        {
            bool failed = session.Runtime.LastTurnHadError;

            if (session.ParentTaskId != null)
            {
                string title0 = session.Title ?? "Task step";
                int colon = title0.IndexOf(':');
                string label = colon > 0 ? title0.Substring(0, colon).Trim() : "Task step";   // "Task 1" / "Sub-Task 2"
                string rest  = colon > 0 ? title0.Substring(colon + 1).Trim() : title0;
                ChatSession? parentTask = _sessions.FirstOrDefault(x => x.Id == session.ParentTaskId);
                string body = parentTask != null && !string.IsNullOrWhiteSpace(parentTask.Title)
                    ? $"{parentTask.Title}\n{rest}"
                    : rest;

                ToastNotifier.ShowToast(
                    failed ? $"{label} finished with an error" : $"{label} finished — DONE",
                    body,
                    failed ? ToastKind.Error : ToastKind.Success,
                    () => ShowSessionFromToast(session),
                    "LLM Task");
                return;
            }

            bool isChild = session.ParentSessionId != null &&
                           !(session.Title ?? string.Empty).StartsWith(GeminiTitlePrefix, StringComparison.Ordinal);
            if (isChild) return;

            bool isFocused = IsActive && WindowState != WindowState.Minimized;
            if (isFocused && ReferenceEquals(session, _current)) return;

            string title = failed ? "Chat finished with an error" : "Chat finished — DONE";
            string text  = string.IsNullOrWhiteSpace(session.Title)
                ? (failed ? "The assistant stopped because of an error." : "The assistant finished responding.")
                : session.Title;

            ToastNotifier.ShowToast(title, text, failed ? ToastKind.Error : ToastKind.Success,
                () => ShowSessionFromToast(session));
        }
        catch (Exception ex)
        {
            SessionFileLogger.Log("ToastNotifier", "NotifyTurnFinished failed: " + ex.Message);
        }
    }

    /// <summary>Pop-up card when a whole Task is DONE (all steps ran), cancelled or failed. Always shown.</summary>
    private void NotifyTaskFinished(ChatSession session, bool wasCancelled, bool hadError)
    {
        try
        {
            string title = wasCancelled ? "Task cancelled"
                         : hadError     ? "Task finished with an error"
                                        : "Task finished — DONE";
            ToastKind kind = wasCancelled ? ToastKind.Info : hadError ? ToastKind.Error : ToastKind.Success;
            string body = string.IsNullOrWhiteSpace(session.Title) ? "Task" : session.Title;

            ToastNotifier.ShowToast(title, body, kind, () => ShowSessionFromToast(session), "LLM Task");
        }
        catch (Exception ex)
        {
            SessionFileLogger.Log("ToastNotifier", "NotifyTaskFinished failed: " + ex.Message);
        }
    }

    /// <summary>Click on a toast: bring this window to the front and open the chat / Task.</summary>
    private void ShowSessionFromToast(ChatSession session)
    {
        try
        {
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();

            if (_sidebarRows.TryGetValue(session.Id, out var refs))
                SwitchSession(session, refs.Item);
        }
        catch (Exception ex)
        {
            SessionFileLogger.Log("ToastNotifier", "ShowSessionFromToast failed: " + ex.Message);
        }
    }

    public void ScrollToBottom() => _messagesScroll.ScrollToEnd();

    public void ScrollToBottom(ChatSession session)
    {
        if (ReferenceEquals(session, _current) && _stickToBottom)
            _messagesScroll.ScrollToEnd();
    }

    public void SendMessageExternal(string message)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SendMessageExternal(message));
            return;
        }
        _inputBox.Text = message;
        SendCurrentMessage();
    }

    public void SendMessageExternalWithFiles(string message, List<string> files)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SendMessageExternalWithFiles(message, files));
            return;
        }

        _pendingAttachments.Clear();
        foreach (var f in files)
            if (File.Exists(f)) _pendingAttachments.Add(f);

        RefreshAttachmentStrip();
        _inputBox.Text = message;
        SendCurrentMessage();
    }
}
