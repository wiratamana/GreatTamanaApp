using System;
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using GTA.Core;

namespace GTA.Builder
{
    /// <summary>
    /// Keeps the prompt cache of the conversation alive WHILE ONE MODEL CALL IS RUNNING.
    ///
    /// Problem (real case): the model thought for 5 min 34 s (round took 6 min 36 s). The cache entry that this call
    /// wrote at its START was 6 minutes old when the next round began, and the cache lives only 5 minutes. So the next
    /// round had to write the WHOLE history again (expensive, and slow). <see cref="CacheKeepAlive"/> only covers the
    /// TOOL phase of a round, not the model call itself.
    ///
    /// Fix: while the call runs, a background loop sends a tiny ping (see <see cref="ILlmClient.KeepCacheWarmDuringCallAsync"/>)
    /// when the last cache touch is older than CACHE_KEEPALIVE_INTERVAL_SECONDS. The ping has the same cache key as the
    /// running call, so it READS the entry that call wrote (cheap) and restarts its 5-minute timer.
    /// A call that finishes in a short time never causes a ping, so normal rounds cost nothing extra.
    ///
    /// Use: <c>var ka = CallCacheKeepAlive.Start(...)</c> right before the model call, then
    /// <c>usage += await ka.StopAsync()</c> right after it (in a finally block). The messages array must NOT change while
    /// the call runs (it does not: the loop only adds messages after the call returned, and StopAsync waits for the loop).
    /// </summary>
    internal sealed class CallCacheKeepAlive
    {
        private readonly ILlmClient   _client;
        private readonly JsonArray    _messages;
        private readonly JsonArray    _tools;
        private readonly string       _systemPrompt;
        private readonly string       _thinking;
        private readonly string       _effort;
        private readonly IAgentLogger _logger;

        private readonly CancellationTokenSource _cts = new();
        private readonly object _lock = new();

        private Task       _loopTask = Task.CompletedTask;
        private long       _callStartTimestamp;
        private TokenUsage _usage;
        private int        _pings;
        private bool       _stopped;

        private const int CacheLifetimeSeconds    = 300;
        private const int MaxImmediateFailedPings = 3;
        private const int FailureBackoffSeconds   = 10;

        private CallCacheKeepAlive(
            ILlmClient client, JsonArray messages, JsonArray tools, string systemPrompt,
            string thinking, string effort, IAgentLogger logger, long callStartTimestamp)
        {
            _client             = client;
            _messages           = messages;
            _tools              = tools;
            _systemPrompt       = systemPrompt;
            _thinking           = thinking;
            _effort             = effort;
            _logger             = logger;
            _callStartTimestamp = callStartTimestamp;
        }

        /// <param name="messages">The EXACT history that is sent to the model call (ends with a user message).</param>
        /// <param name="thinking">Thinking / effort of that call (must be the same values, they are part of the cache key).</param>
        public static CallCacheKeepAlive Start(
            ILlmClient client, JsonArray messages, JsonArray tools, string systemPrompt,
            string thinking, string effort, IAgentLogger logger)
        {
            var ka = new CallCacheKeepAlive(client, messages, tools, systemPrompt, thinking, effort, logger, Stopwatch.GetTimestamp());

            // The global 1h setting (cache_ttl = 1h) already survives a long call, so no ping is needed then.
            bool enabled = AppConfig.CACHE_KEEPALIVE
                           && client.SupportsCacheKeepAlive
                           && !AppConfig.CACHE_TTL_1H;
            if (enabled)
                ka._loopTask = Task.Run(() => ka.LoopAsync(ka._cts.Token));

            return ka;
        }

        private async Task LoopAsync(CancellationToken ct)
        {
            try
            {
                int interval = AppConfig.CACHE_KEEPALIVE_INTERVAL_SECONDS;

                int     attempts            = 0;
                int     consecutiveFailures = 0;
                long    lastAttemptTs       = 0;
                long    lastTouchTs         = _callStartTimestamp;   // when the cache was last refreshed (call start, or a ping that worked)
                bool    announced           = false;
                string? lastFailure         = null;

                while (!ct.IsCancellationRequested)
                {
                    if (!_client.SupportsCacheKeepAlive) break;

                    double sinceTouch = Stopwatch.GetElapsedTime(lastTouchTs).TotalSeconds;
                    double wait       = interval - sinceTouch;

                    if (consecutiveFailures >= MaxImmediateFailedPings)
                        wait = Math.Max(wait, FailureBackoffSeconds - Stopwatch.GetElapsedTime(lastAttemptTs).TotalSeconds);

                    // Short sleeps: a Stop() is noticed within seconds.
                    if (wait > 0)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(wait, 1, 5)), ct).ConfigureAwait(false);
                        continue;
                    }

                    attempts++;
                    if (!announced)
                    {
                        announced = true;
                        _logger.LogInfo(
                            $"[cache keep-alive] the model call is running for {Stopwatch.GetElapsedTime(_callStartTimestamp).TotalSeconds:0} s " +
                            "(long thinking). Pinging so the 5-minute cache does not expire before the call ends.");
                    }

                    double gapSeconds = sinceTouch;
                    lastAttemptTs = Stopwatch.GetTimestamp();

                    TokenUsage? u = await _client.KeepCacheWarmDuringCallAsync(
                        _messages, _tools, _systemPrompt, _thinking, _effort, _logger, ct).ConfigureAwait(false);

                    // The call finished while the ping was in flight: nothing to report.
                    if (ct.IsCancellationRequested) break;

                    string? note = null;

                    if (u.HasValue)
                    {
                        u = ModelPricing.WithCost(_client.ModelName, u.Value);
                        lastTouchTs = Stopwatch.GetTimestamp();

                        lock (_lock)
                        {
                            _usage += u.Value;   // always counted, even when Stop was just called: the money was spent
                            _pings++;
                        }

                        if (u.Value.CacheReadInputTokens == 0)
                        {
                            note = CacheKeepAlive.ExplainEmptyCacheRead(gapSeconds, lastFailure, u.Value.CacheCreationInputTokens, CacheLifetimeSeconds);
                            _logger.LogWarning($"[cache keep-alive] ping #{attempts} (during the model call): {note}");
                        }
                        else if (consecutiveFailures > 0)
                        {
                            note = $"RECOVERED: the next ping worked and the cache survived ({gapSeconds:0} s since its last refresh, it lives {CacheLifetimeSeconds} s)";
                            _logger.LogInfo(
                                $"[cache keep-alive] ping #{attempts} worked after {consecutiveFailures} failed ping(s) in a row. " +
                                $"The cache survived ({gapSeconds:0} s since its last refresh, it lives {CacheLifetimeSeconds} s).");
                        }

                        consecutiveFailures = 0;
                        lastFailure         = null;
                    }
                    else
                    {
                        consecutiveFailures++;
                        string reason      = _client.LastKeepAliveError ?? "no ping was sent (see the log)";
                        bool   retryAtOnce = _client.LastKeepAliveFailureWasTransient;
                        lastFailure = reason;

                        if (retryAtOnce)
                        {
                            // The cache was NOT refreshed: do not wait a full interval, try again at once.
                            note = $"{reason} | cache last refreshed {gapSeconds:0} s ago (it lives {CacheLifetimeSeconds} s) | trying again at once";
                        }
                        else
                        {
                            lastTouchTs = Stopwatch.GetTimestamp();   // a repeat would fail the same way: restart the interval
                            note = $"{reason} | cache last refreshed {gapSeconds:0} s ago (it lives {CacheLifetimeSeconds} s) | no immediate retry (not a temporary error)";
                        }
                    }

                    try { _logger.LogCacheKeepAlive(attempts, u.HasValue, u ?? default, note); }
                    catch { /* never let a UI problem break the loop */ }
                }
            }
            catch (OperationCanceledException) { /* the call finished */ }
            catch (Exception ex)
            {
                try { _logger.LogWarning($"[cache keep-alive] loop (during the model call) stopped: {ex}"); } catch { /* never break the run */ }
            }
        }

        /// <summary>
        /// Stop pinging and wait (max 3 s) until the loop is really gone, so it can not read the history while the caller
        /// changes it. Returns the usage of all pings (add it to the session total). Safe to call twice.
        /// </summary>
        public async Task<TokenUsage> StopAsync()
        {
            bool first;
            lock (_lock)
            {
                first    = !_stopped;
                _stopped = true;
            }

            if (first)
            {
                try { _cts.Cancel(); } catch { /* ignore */ }
                try { await _loopTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
                catch { /* cancelled, timed out or failed: nothing to do */ }

                if (_pings > 0)
                    _logger.LogInfo($"[cache keep-alive] {_pings} ping(s) kept the cache warm during the model call.");
            }

            lock (_lock) return _usage;
        }
    }
}
