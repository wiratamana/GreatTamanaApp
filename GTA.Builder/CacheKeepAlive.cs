using System;
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using GTA.Core;

namespace GTA.Builder
{
    /// <summary>
    /// Keeps the prompt cache of the conversation alive while the tools of ONE round run.
    ///
    /// Problem: the cache lives 5 minutes. A tool that runs longer (cmake, tests, a long CLI) lets it expire, and the
    /// next request must write the whole history again (expensive).
    /// Fix: a background loop sends a tiny "ping" (see <see cref="ILlmClient.KeepCacheWarmAsync"/>) when the last
    /// cache touch is older than CACHE_KEEPALIVE_INTERVAL_SECONDS. A ping is a cache READ (cheap) and restarts the timer.
    /// A tool that finishes in a short time never causes a ping, so normal rounds cost nothing extra.
    ///
    /// GEMINI WAIT (1-hour mode): when this response calls summon_gemini, Claude waits for a long time (often an hour or
    /// more). Pinging every 4 minutes for that long costs a lot. So the FIRST ping is sent at once with the 1-hour TTL
    /// (<see cref="ILlmClient.KeepCacheWarmOneHourAsync"/>). It reads the history that is already cached and WRITES the
    /// part that was not cached yet (the last user message) as a 1-hour entry. That entry covers the whole prefix. If the
    /// usage shows that a 1h entry was made, the loop pings only every CACHE_1H_KEEPALIVE_INTERVAL_SECONDS (50 min).
    /// If it was not made (API ignores the TTL, nothing new to write, ...), the loop stays with the normal 5-minute pings.
    /// The chat's own calls are never changed: they stay on the 5-minute cache. When the Gemini wait ends, this object is
    /// stopped, and the next round starts again in the normal 5-minute mode.
    ///
    /// Use: create after the model answered with tool_use (the history then ends with the assistant message),
    /// call <see cref="Stop"/> after the tools are done and add the returned usage to the session total.
    /// </summary>
    internal sealed class CacheKeepAlive : IDisposable
    {
        private readonly ILlmClient   _client;
        private readonly JsonArray    _messages;
        private readonly JsonArray    _tools;
        private readonly string       _systemPrompt;
        private readonly string       _thinking;
        private readonly string       _effort;
        private readonly IAgentLogger _logger;
        private readonly bool         _waitingForGemini;   // this tool phase includes summon_gemini = a very long wait

        private readonly CancellationTokenSource _cts = new();
        private readonly object _lock = new();

        // Scheduling base: the next ping is due CACHE_KEEPALIVE_INTERVAL_SECONDS after this. Moved forward by a real call, a
        // ping that worked, a Sub Agent, or a ping that failed for a NON-temporary reason (so it is not repeated at once).
        private long       _lastTouchTimestamp;

        // The truth: when was the cache REALLY refreshed last? A FAILED ping never moves this. It is only used to tell the
        // user how old the cache is ("cache last refreshed 501 s ago").
        private long       _lastRefreshTimestamp;

        /// <summary>How long the normal (5-minute) prompt cache lives without a touch.</summary>
        private const int  CacheLifetimeSeconds    = 300;
        /// <summary>How long a 1-hour cache entry lives without a touch.</summary>
        private const int  CacheLifetimeOneHourSeconds = 3600;
        /// <summary>After this many FAILED pings in a row (each already tried up to 3 sends) the loop waits a few seconds between pings.</summary>
        private const int  MaxImmediateFailedPings = 3;
        private const int  FailureBackoffSeconds   = 10;
        /// <summary>The 1h upgrade is given up (stay with 5-minute pings) after this many failed tries.</summary>
        private const int  MaxUpgradeFailures      = 3;

        private int        _suspended;            // > 0 => do not ping (e.g. a Sub Agent keeps the cache warm itself)
        private TokenUsage _usage;
        private int        _pings;
        private bool       _stopped;
        private volatile bool _oneHourModeActive; // set by the loop while the 1h mode runs, read by Stop() for the "back to 5 min" note

        private CacheKeepAlive(
            ILlmClient client, JsonArray messages, JsonArray tools, string systemPrompt,
            string thinking, string effort, IAgentLogger logger, long lastTouchTimestamp, bool waitingForGemini)
        {
            _client             = client;
            _messages           = messages;
            _tools              = tools;
            _systemPrompt       = systemPrompt;
            _thinking           = thinking;
            _effort             = effort;
            _logger             = logger;
            _waitingForGemini   = waitingForGemini;
            _lastTouchTimestamp   = lastTouchTimestamp;
            _lastRefreshTimestamp = lastTouchTimestamp;
        }

        /// <param name="lastTouchTimestamp">
        /// <see cref="Stopwatch.GetTimestamp"/> taken right BEFORE the LLM call that produced the tool_use
        /// (that call is what last refreshed the cache).
        /// </param>
        /// <param name="waitingForGemini">
        /// True when this tool phase includes a summon_gemini call (detected by the caller from the tool_use blocks).
        /// Turns on the 1-hour mode described in the class comment. False = normal 5-minute pings.
        /// </param>
        public static CacheKeepAlive Start(
            ILlmClient client, JsonArray messages, JsonArray tools, string systemPrompt,
            string thinking, string effort, IAgentLogger logger, long lastTouchTimestamp,
            bool waitingForGemini = false)
        {
            var ka = new CacheKeepAlive(client, messages, tools, systemPrompt, thinking, effort, logger, lastTouchTimestamp, waitingForGemini);

            // The global 1h setting (cache_ttl = 1h) already survives a normal long tool, so no ping is needed then.
            // A Gemini wait can be longer than one hour, so there the loop runs anyway (in the 1h interval).
            bool enabled = AppConfig.CACHE_KEEPALIVE
                           && client.SupportsCacheKeepAlive
                           && (!client.UsesOneHourCacheTtl || waitingForGemini);
            if (enabled)
                _ = Task.Run(() => ka.LoopAsync(ka._cts.Token));

            return ka;
        }

        /// <summary>Pause pinging until the returned object is disposed (used while a Sub Agent runs and keeps the cache warm itself).</summary>
        public IDisposable Suspend()
        {
            Interlocked.Increment(ref _suspended);
            return new Resume(this);
        }

        private sealed class Resume : IDisposable
        {
            private CacheKeepAlive? _owner;
            public Resume(CacheKeepAlive owner) => _owner = owner;
            public void Dispose()
            {
                CacheKeepAlive? o = Interlocked.Exchange(ref _owner, null);
                if (o == null) return;
                long now = Stopwatch.GetTimestamp();
                Volatile.Write(ref o._lastTouchTimestamp,   now); // the Sub Agent just used the cache
                Volatile.Write(ref o._lastRefreshTimestamp, now);
                Interlocked.Decrement(ref o._suspended);
            }
        }

        private async Task LoopAsync(CancellationToken ct)
        {
            try
            {
                int normalInterval = _client.CacheKeepAliveIntervalSeconds;
                int longInterval   = AppConfig.CACHE_1H_KEEPALIVE_INTERVAL_SECONDS;

                // ── 1-hour mode (Claude waits for Gemini) ─────────────────────────
                bool configIsOneHour = _client.UsesOneHourCacheTtl;
                // The chat itself already writes 1h entries (global setting): nothing to upgrade, just ping rarely.
                bool oneHourMode = _waitingForGemini && configIsOneHour;
                // Otherwise: the FIRST ping makes the 1h entry. Only when the client can do it and the user did not switch it off.
                bool needUpgrade = _waitingForGemini && !configIsOneHour
                                   && AppConfig.CACHE_GEMINI_WAIT_1H && _client.SupportsOneHourCacheKeepAlive;
                int  upgradeFailures = 0;

                if (_waitingForGemini)
                {
                    _oneHourModeActive = oneHourMode && !configIsOneHour;
                    _logger.LogInfo(needUpgrade
                        ? "[cache keep-alive] Claude is waiting for Gemini: making a 1-hour cache entry with the first ping."
                        : oneHourMode
                            ? "[cache keep-alive] Claude is waiting for Gemini: the chat already uses the 1-hour cache, pinging every " +
                              $"{longInterval / 60} min."
                            : "[cache keep-alive] Claude is waiting for Gemini: the 1-hour mode is off or not available, using normal 5-minute pings.");
                }

                int     attempts            = 0;      // ping number shown in the GUI / log
                int     consecutiveFailures = 0;      // failed pings in a row (each one already tried up to 3 sends)
                long    lastAttemptTs       = 0;      // when the last ping was started (for the back-off)
                string? lastFailure         = null;   // reason of the last failed ping, explains a later "cache expired"

                while (!ct.IsCancellationRequested)
                {
                    // Keep-alive was switched off meanwhile (3 rejected pings in a row): nothing more to do.
                    if (!_client.SupportsCacheKeepAlive) break;

                    // The API rejected the 1h TTL meanwhile: give the upgrade up, continue with 5-minute pings.
                    if (needUpgrade && !_client.SupportsOneHourCacheKeepAlive)
                    {
                        needUpgrade = false;
                        _logger.LogCacheMode(false, "the API does not accept the 1-hour cache TTL. Staying with normal 5-minute pings while Gemini works.");
                    }

                    int intervalSeconds = oneHourMode ? longInterval : normalInterval;
                    int lifetimeSeconds = oneHourMode ? CacheLifetimeOneHourSeconds : CacheLifetimeSeconds;

                    double sinceTouch = Stopwatch.GetElapsedTime(Volatile.Read(ref _lastTouchTimestamp)).TotalSeconds;
                    // The 1h upgrade ping is sent AT ONCE (no waiting for an interval).
                    double wait       = needUpgrade ? 0 : intervalSeconds - sinceTouch;

                    // Many failures in a row (network really down): stop hammering, try again every few seconds.
                    if (consecutiveFailures >= MaxImmediateFailedPings)
                        wait = Math.Max(wait, FailureBackoffSeconds - Stopwatch.GetElapsedTime(lastAttemptTs).TotalSeconds);

                    // Short sleeps: a Suspend()/resume or a Stop() is noticed within seconds.
                    if (wait > 0 || Volatile.Read(ref _suspended) > 0)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(wait, 1, 5)), ct).ConfigureAwait(false);
                        continue;
                    }

                    attempts++;
                    bool isUpgradePing = needUpgrade;

                    // Seconds since the cache was REALLY refreshed (real call start, successful ping, Sub Agent). Needed to
                    // explain a result to the user.
                    double gapSeconds = Stopwatch.GetElapsedTime(Volatile.Read(ref _lastRefreshTimestamp)).TotalSeconds;

                    lastAttemptTs = Stopwatch.GetTimestamp();
                    TokenUsage? u = (isUpgradePing || oneHourMode)
                        ? await _client.KeepCacheWarmOneHourAsync(
                              _messages, _tools, _systemPrompt, _thinking, _effort, _logger, ct).ConfigureAwait(false)
                        : await _client.KeepCacheWarmAsync(
                              _messages, _tools, _systemPrompt, _thinking, _effort, _logger, ct).ConfigureAwait(false);

                    // The tool finished while the ping was in flight: nothing to report.
                    if (ct.IsCancellationRequested) break;

                    string? note = null;   // text for the GUI: the reason of a failure, or why a ping that "worked" did not help

                    if (u.HasValue)
                    {
                        // Price the ping with the model of THIS client (a Worker pings on its own, cheaper model).
                        u = ModelPricing.WithCost(_client.ModelName, u.Value);
                        long now = Stopwatch.GetTimestamp();
                        Volatile.Write(ref _lastTouchTimestamp,   now);
                        Volatile.Write(ref _lastRefreshTimestamp, now);   // a ping that worked refreshed the cache (read OR write)

                        lock (_lock)
                        {
                            if (!_stopped) { _usage += u.Value; _pings++; }
                        }

                        if (isUpgradePing)
                        {
                            // The result of the 1h upgrade ping decides the mode for the rest of the wait.
                            needUpgrade = false;
                            note = HandleUpgradeResult(u.Value, ref oneHourMode, longInterval);
                        }
                        else if (u.Value.CacheReadInputTokens == 0)
                        {
                            // The ping worked but found NOTHING in the cache. Say exactly why.
                            note = ExplainEmptyCacheRead(gapSeconds, lastFailure, u.Value.CacheCreationInputTokens, lifetimeSeconds);
                            _logger.LogWarning($"[cache keep-alive] ping #{attempts}: {note}");
                        }
                        else if (consecutiveFailures > 0)
                        {
                            note = $"RECOVERED: the next ping worked and the cache survived ({gapSeconds:0} s since its last refresh, it lives {lifetimeSeconds} s)";
                            _logger.LogInfo(
                                $"[cache keep-alive] ping #{attempts} worked after {consecutiveFailures} failed ping(s) in a row. " +
                                $"The cache survived ({gapSeconds:0} s since its last refresh, it lives {lifetimeSeconds} s).");
                        }

                        _oneHourModeActive = oneHourMode && !configIsOneHour;   // global 1h setting: nothing to "switch back"
                        consecutiveFailures = 0;
                        lastFailure         = null;
                        if (isUpgradePing) upgradeFailures = 0;
                    }
                    else
                    {
                        consecutiveFailures++;
                        string reason      = _client.LastKeepAliveError ?? "no ping was sent (see the log)";
                        bool   retryAtOnce = _client.LastKeepAliveFailureWasTransient;
                        lastFailure = reason;

                        if (isUpgradePing)
                        {
                            upgradeFailures++;
                            if (!retryAtOnce || upgradeFailures >= MaxUpgradeFailures)
                            {
                                // Not a temporary problem, or it keeps failing: no 1h mode. The 5-minute cache is still alive
                                // (it was refreshed by the real call a moment ago), so go on with the normal pings.
                                needUpgrade = false;
                                _logger.LogCacheMode(false,
                                    $"could not make the 1-hour cache entry ({ShortReason(reason)}). Staying with normal 5-minute pings while Gemini works.");
                            }
                        }

                        if (retryAtOnce)
                        {
                            // IMPORTANT: do NOT restart the interval here. The cache was NOT refreshed, so waiting a full interval
                            // (4 minutes) after a failed ping let the 5-minute cache expire. The loop tries again at once
                            // (the back-off above only starts after MaxImmediateFailedPings failures in a row).
                            note = $"{reason} | cache last refreshed {gapSeconds:0} s ago (it lives {lifetimeSeconds} s) | trying again at once";
                        }
                        else
                        {
                            // A real rejection (HTTP 4xx) or an unknown error: an immediate repeat would fail the same way.
                            // Restart the interval so it is not repeated every 5 seconds.
                            Volatile.Write(ref _lastTouchTimestamp, Stopwatch.GetTimestamp());
                            note = $"{reason} | cache last refreshed {gapSeconds:0} s ago (it lives {lifetimeSeconds} s) | no immediate retry (not a temporary error)";
                        }
                    }

                    // Tell the GUI (a visible "cache kept warm" note on the round). Never let a UI problem break the loop.
                    try
                    {
                        _logger.LogCacheKeepAlive(attempts, u.HasValue, u ?? default, note);
                    }
                    catch { /* ignore */ }
                }
            }
            catch (OperationCanceledException) { /* tool finished */ }
            catch (Exception ex)
            {
                try { _logger.LogWarning($"[cache keep-alive] loop stopped: {ex}"); } catch { /* never break the run */ }
            }
        }

        /// <summary>
        /// Looks at the usage of the 1h upgrade ping and decides: did a 1-hour entry really get made?
        /// CacheCreation1hInputTokens &gt; 0 = yes. Then the mode is switched on (<paramref name="oneHourMode"/>).
        /// Otherwise the loop stays with 5-minute pings. Returns the text for the GUI and tells the user in the chat.
        /// </summary>
        private string HandleUpgradeResult(TokenUsage usage, ref bool oneHourMode, int longIntervalSeconds)
        {
            long wrote1h = usage.CacheCreation1hInputTokens;

            if (wrote1h > 0)
            {
                oneHourMode = true;
                string msg =
                    $"Claude waits for Gemini, so the cache was extended to 1 hour. This ping read {usage.CacheReadInputTokens:N0} tokens " +
                    $"and wrote {wrote1h:N0} tokens as a 1-hour entry. Next ping in {longIntervalSeconds / 60} min instead of every " +
                    $"{AppConfig.CACHE_KEEPALIVE_INTERVAL_SECONDS / 60} min. When Gemini is done, the chat goes back to the normal 5-minute cache.";
                _logger.LogCacheMode(true, msg);
                return CacheKeepAliveNotes.OneHourCreated + msg;
            }

            oneHourMode = false;
            string why = usage.CacheReadInputTokens > 0
                ? "the whole history was already cached for 5 minutes, so there was nothing new to write as a 1-hour entry"
                : "the API did not report any 1-hour cache write";
            string text =
                $"no 1-hour entry was made ({why}; read {usage.CacheReadInputTokens:N0}, wrote {usage.CacheCreationInputTokens:N0} tokens). " +
                "Staying with normal 5-minute pings while Gemini works.";
            _logger.LogCacheMode(false, text);
            return text;
        }

        /// <summary>
        /// Why did a ping that WORKED read nothing from the cache? Three different reasons, each with its own text:
        /// a failed ping before it left the cache unrefreshed / the ping came too late / the history really changed.
        /// </summary>
        internal static string ExplainEmptyCacheRead(double gapSeconds, string? lastFailure, int writtenTokens, int lifetimeSeconds)
        {
            string wrote = writtenTokens > 0 ? $" This ping wrote it again ({writtenTokens:N0} tokens)." : "";

            if (lastFailure != null)
                return $"the cache EXPIRED: the ping before this one FAILED ({ShortReason(lastFailure)}), so the cache was not " +
                       $"refreshed for {gapSeconds:0} s (it lives {lifetimeSeconds} s).{wrote}";

            if (gapSeconds >= lifetimeSeconds)
                return $"the cache EXPIRED: {gapSeconds:0} s passed since its last refresh (it lives {lifetimeSeconds} s) " +
                       $"and no ping failed, so this ping was too late.{wrote}";

            return $"the ping found NOTHING in the cache although only {gapSeconds:0} s passed since its last refresh " +
                   $"(it lives {lifetimeSeconds} s). The history or the tool list probably changed, or the server dropped the cache.{wrote}";
        }

        /// <summary>First part of a failure text (before the " [send 3/3, ..." details), cut to a readable length.</summary>
        internal static string ShortReason(string reason)
        {
            int cut = reason.IndexOf(" [send ", StringComparison.Ordinal);
            string s = cut > 0 ? reason[..cut] : reason;
            return s.Length <= 160 ? s : s[..160] + "…";
        }

        /// <summary>Stop pinging. Returns the usage of all pings so far (add it to the session total). Safe to call twice.</summary>
        public TokenUsage Stop()
        {
            lock (_lock)
            {
                if (!_stopped)
                {
                    _stopped = true;
                    try { _cts.Cancel(); } catch { /* ignore */ }
                    if (_pings > 0)
                        _logger.LogInfo($"[cache keep-alive] {_pings} ping(s) kept the cache warm during this tool phase.");

                    // The Gemini wait is over: tell the user the cache is back to the normal 5-minute mode. (The next round's
                    // own call writes the normal 5-minute cache again. Nothing is switched back in the API: the 1h entry just ages out.)
                    if (_oneHourModeActive)
                    {
                        _oneHourModeActive = false;
                        try
                        {
                            _logger.LogCacheMode(false,
                                "Gemini is done. The chat is back to the normal 5-minute cache and 5-minute pings, until the next Gemini wait.");
                        }
                        catch { /* never break the run */ }
                    }
                }
                return _usage;
            }
        }

        public void Dispose() => Stop();
    }
}
