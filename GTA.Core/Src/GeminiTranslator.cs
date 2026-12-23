using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace GTA.Core
{

    public sealed class GeminiTranslator : ILlmClient
    {
        // ── Gemini safety cap (generous — matches the other backends' bookkeeping-only caps) ──
        private const int GEMINI_MAX_OUTPUT = 1_000_000;

        // ── API root — streaming streamGenerateContent endpoint ───────────────
        private const string API_ROOT = "https://generativelanguage.googleapis.com/v1beta/models/";

        // ─────────────────────────────────────────────────────────────────────

        private readonly string _model;

        /// <param name="model">Model sent to the API (without the "models/" prefix). Null / empty = <see cref="AppConfig.GEMINI_MODEL"/>.</param>
        public GeminiTranslator(string? model = null)
        {
            string m = string.IsNullOrWhiteSpace(model) ? AppConfig.GEMINI_MODEL : model.Trim();
            _model = m.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? m.Substring(7) : m;
        }

        /// <inheritdoc/>
        public string ProviderName => "Gemini";

        /// <inheritdoc/>
        /// <remarks>Matches the section name expected in model_pricing.ini.</remarks>
        public string ModelName => _model;

        /// <inheritdoc/>
        public async Task<JsonObject?> CallAsync(
            JsonArray         messages,
            JsonArray         tools,
            string            systemPrompt,
            int               maxTokens,
            string            thinking,   // "adaptive" | "disabled" → thinkingConfig.thinkingBudget
            string            effort,     // none/low/medium/high/xhigh/max → thinkingBudget token count
            bool              debug,
            IAgentLogger      logger,
            IStreamRenderer   renderer,
            CancellationToken ct = default)
        {
            logger.LastCallExceededContextLength = false;
            long callStartTs = Stopwatch.GetTimestamp();   // for the cache-miss report (idle time since the previous answer)

            string url = BuildUrl();

            // ── Translate to Gemini format ─────────────────────────────────────
            JsonArray geminiContentsOriginal = TranslateMessages(messages);
            JsonArray geminiTools            = TranslateTools(tools);
            int       safeTokens             = Math.Min(maxTokens, GEMINI_MAX_OUTPUT);
            int       thinkingBudget         = ResolveThinkingBudget(thinking, effort);

            JsonArray activeContents = geminiContentsOriginal;

            string? partialTextToMerge = null;

            // ── Manual "Retry" support (UI) — mirrors GptTranslator/AzureApiClient ──
            CancellationTokenSource? liveAttemptCts      = null;
            bool                     manualRetryRequested = false;
            void CancelLiveAttempt()
            {
                manualRetryRequested = true;
                try { liveAttemptCts?.Cancel(); } catch { /* already cancelled/disposed */ }
            }

            for (int attempt = 1; attempt <= AppConfig.MAX_RETRIES; attempt++)
            {
                if (attempt > 1)
                    await Task.Delay(AppConfig.RETRY_DELAY_MS, ct);

                GeminiStreamResult? streamResult = null;

                try
                {
                    string payloadJson = BuildPayload(
                        activeContents, geminiTools, systemPrompt, safeTokens, thinkingBudget).ToJsonString();

                    HttpClient client = _sharedProxyClient.Value; // shared/reused — do NOT dispose

                    HttpResponseMessage? response = null;

                    logger.OnConnectionWait(true, CancelLiveAttempt);
                    try
                    {
                        for (int connectAttempt = 1; connectAttempt <= AppConfig.MAX_CONNECT_RETRIES; connectAttempt++)
                        {
                            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            attemptCts.CancelAfter(TimeSpan.FromSeconds(AppConfig.GEMINI_HEADERS_TIMEOUT_SECONDS));
                            liveAttemptCts = attemptCts;

                            try
                            {
                                using var request = new HttpRequestMessage(HttpMethod.Post, url);
                                request.Headers.TryAddWithoutValidation("x-goog-api-key", AppConfig.GEMINI_API_KEY);
                                request.Content =
                                    new StringContent(payloadJson, Encoding.UTF8, "application/json");

                                response = await client.SendAsync(
                                    request, HttpCompletionOption.ResponseHeadersRead, attemptCts.Token);
                                break; // headers received (success or non-2xx) — stop retrying connect
                            }
                            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                            {
                                bool wasManualRetry = manualRetryRequested;
                                manualRetryRequested = false;

                                if (connectAttempt >= AppConfig.MAX_CONNECT_RETRIES)
                                {
                                    logger.LogError($"[Gemini] Giving up after {connectAttempt} connect attempts, each exceeding the {AppConfig.GEMINI_HEADERS_TIMEOUT_SECONDS}s headers-wait timeout.");
                                    throw new TimeoutException(
                                        $"[Gemini] SendAsync exceeded the {AppConfig.GEMINI_HEADERS_TIMEOUT_SECONDS}s headers-wait timeout on all {connectAttempt} attempts.");
                                }
                                logger.LogInfo(wasManualRetry
                                    ? $"[Gemini][ManualRetry] User clicked Retry — cancelling and starting a fresh connection (connect attempt {connectAttempt}/{AppConfig.MAX_CONNECT_RETRIES})."
                                    : $"[Gemini] Retry because SendAsync exceeded the {AppConfig.GEMINI_HEADERS_TIMEOUT_SECONDS}s headers-wait timeout (connect attempt {connectAttempt}/{AppConfig.MAX_CONNECT_RETRIES}).");
                                if (!wasManualRetry)
                                    await Task.Delay(AppConfig.CONNECT_RETRY_DELAY_MS, ct);
                            }
                        }
                    }
                    finally
                    {
                        liveAttemptCts = null;
                        logger.OnConnectionWait(false);
                    }

                    if (response is null)
                        throw new InvalidOperationException("[Gemini] SendAsync produced no response and threw no exception — unexpected state.");

                    if (!response.IsSuccessStatusCode)
                    {
                        string raw = await response.Content.ReadAsStringAsync(ct);

                        bool isTransient = response.StatusCode is
                            HttpStatusCode.ServiceUnavailable or   // 503
                            HttpStatusCode.BadGateway          or  // 502
                            HttpStatusCode.GatewayTimeout      or  // 504
                            (HttpStatusCode)429;                   // Too Many Requests

                        if (!isTransient || attempt >= AppConfig.MAX_RETRIES)
                        {
                            string errMsg = TryExtractError(raw);
                            // See LlmCallDiagnostics — lets AgenticLoop tell "prompt too
                            // long" apart from any other unrecoverable error.
                            logger.LastCallExceededContextLength =
                                LlmCallDiagnostics.LooksLikeContextLengthError(errMsg);
                            logger.LogError($"[Gemini] HTTP {(int)response.StatusCode}: {errMsg}");
                            logger.LogError("[Gemini] Non-retriable error. Giving up.");
                            return null;
                        }

                        logger.LogWarning(
                            $"[Gemini] [Retry {attempt}/{AppConfig.MAX_RETRIES}] HTTP {(int)response.StatusCode}");

                        // Fresh HTTP-level failure before any content streamed —
                        // retry the exact original request, no partial to merge.
                        activeContents     = geminiContentsOriginal;
                        partialTextToMerge = null;
                        continue;
                    }

                    using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    streamCts.CancelAfter(TimeSpan.FromSeconds(AppConfig.STREAM_TIMEOUT_SECONDS));
                    using System.IO.Stream stream = await response.Content.ReadAsStreamAsync(streamCts.Token);

                    streamResult = await GeminiStreamParser.ParseAsync(
                        stream, debug, renderer, streamCts.Token,
                        onActivity: () => streamCts.CancelAfter(TimeSpan.FromSeconds(AppConfig.STREAM_TIMEOUT_SECONDS)));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    if (debug || attempt >= AppConfig.MAX_RETRIES)
                    {
                        logger.LogError($"[Gemini] {ex.Message}");
                        if (ex.InnerException != null)
                            logger.LogError($"[Gemini] Inner: {ex.InnerException.Message}");
                    }
                }

                // ── Success ───────────────────────────────────────────────────────
                if (streamResult != null && !streamResult.WasInterrupted)
                {
                    JsonArray finalBlocks = streamResult.ContentBlocks;
                    if (partialTextToMerge != null)
                        MergePartialText(finalBlocks, partialTextToMerge);

                    int freshInputTokens = Math.Max(0, streamResult.InputTokens - streamResult.CachedTokens);

                    // PROMPT-CACHE HEALTH: the next call must read (about) the whole previous prompt from Google's cache.
                    // When it does not, say WHY (our prefix changed, or Google did not find the entry). Never throws.
                    CheckCacheHealth(activeContents, geminiTools, systemPrompt, streamResult, attempt, callStartTs, logger);

                    if (debug)
                        logger.LogInfo(
                            $"[Gemini] in={freshInputTokens} " +
                            $"out={streamResult.CandidatesTokens + streamResult.ThoughtsTokens} " +
                            $"cached={streamResult.CachedTokens} " +
                            $"thinkingBudget={thinkingBudget}");

                    return new JsonObject
                    {
                        ["stop_reason"] = streamResult.StopReason,
                        ["content"]     = finalBlocks,
                        ["usage"] = new JsonObject
                        {
                            ["input_tokens"]                = freshInputTokens,
                            ["output_tokens"]               = streamResult.CandidatesTokens + streamResult.ThoughtsTokens,
                            ["cache_creation_input_tokens"] = 0, // N/A for Gemini via this endpoint
                            ["cache_read_input_tokens"]     = streamResult.CachedTokens,
                        },
                    };
                }

                // ── Error / interrupted — decide retry strategy ────────────────────
                if (attempt >= AppConfig.MAX_RETRIES)
                {
                    logger.LogError($"[Gemini] Max retries ({AppConfig.MAX_RETRIES}) reached. Giving up.");
                    return null;
                }

                bool hasPartial = streamResult != null && streamResult.ContentBlocks.Count > 0;

                if (hasPartial)
                {
                    logger.LogWarning(
                        $"[Gemini] [Retry {attempt}/{AppConfig.MAX_RETRIES}] stream cut, continuing");

                    JsonArray partialBlocks = streamResult!.ContentBlocks;
                    partialTextToMerge = ExtractPartialText(partialBlocks);

                    JsonArray modelParts = ContentBlocksToGeminiParts(partialBlocks);
                    var contModelMsg = new JsonObject { ["role"] = "model", ["parts"] = modelParts };

                    var pendingToolNames = partialBlocks
                        .Where(b => b?["type"]?.GetValue<string>() == "tool_use")
                        .Select(b => b!["name"]?.GetValue<string>() ?? "")
                        .Where(n => !string.IsNullOrEmpty(n))
                        .ToList();

                    var pendingToolIds = partialBlocks
                        .Where(b => b?["type"]?.GetValue<string>() == "tool_use")
                        .Select(b => b!["id"]?.GetValue<string>() ?? "")
                        .Where(id => !string.IsNullOrEmpty(id))
                        .ToList();
                    foreach (string abandonedId in pendingToolIds)
                        logger.LogToolAbandoned(abandonedId,
                            "connection interrupted mid-call before this tool actually ran; " +
                            "retried automatically.");

                    var contUserParts = new JsonArray();
                    foreach (string name in pendingToolNames)
                    {
                        contUserParts.Add(new JsonObject
                        {
                            ["functionResponse"] = new JsonObject
                            {
                                ["name"]     = name,
                                ["response"] = new JsonObject
                                {
                                    ["result"] = "This tool call was interrupted by a network error " +
                                                 "before it could run and was NOT executed. Please " +
                                                 "retry it (or continue) now."
                                },
                            },
                        });
                    }
                    contUserParts.Add(new JsonObject
                    {
                        ["text"] = "Your response was interrupted by a network error. " +
                                   "Please continue exactly from where you left off, " +
                                   "without repeating anything you already said."
                    });

                    JsonArray contContents = geminiContentsOriginal.DeepClone().AsArray();
                    contContents.Add(contModelMsg);
                    contContents.Add(new JsonObject { ["role"] = "user", ["parts"] = contUserParts });
                    activeContents = contContents;
                }
                else
                {
                    // Error before any content arrived (e.g. proxy reset on new
                    // connection) — retry the exact same request from scratch.
                    logger.LogWarning(
                        $"[Gemini] [Retry {attempt}/{AppConfig.MAX_RETRIES}] connection error, retrying");
                    activeContents     = geminiContentsOriginal;
                    partialTextToMerge = null;
                }
            }

            return null;
        }
        // ═════════════════════════════════════════════════════════════════════
        //  PROMPT-CACHE HEALTH (diagnostics only, it never changes a request)
        //
        //  Real case (session 6bd6ee1f, rounds 38 and 39): 262k of 272k prompt tokens were billed at the full price, only the
        //  system prompt + tool declarations (10,251 tokens) came from the cache, two rounds in a row, 6 s after a perfect hit.
        //  Nothing in the log said why. Now every miss is explained: did OUR prefix change (system prompt, tools, which
        //  message), or was it byte-identical (= Google did not find its cache entry)? Plus idle time, new connections,
        //  keep-alive pings and the raw usage block from Google.
        // ═════════════════════════════════════════════════════════════════════

        private const int CACHE_MISS_MIN_TOKENS = 20_000;

        private static int s_connectionsOpened;
        private static int s_pingsSent;

        private sealed class PrefixFingerprint
        {
            public string   SystemHash = "";
            public string   ToolsHash  = "";
            public string[] Content = Array.Empty<string>();
            public string[] Brief   = Array.Empty<string>();
            public int      PromptTokens;
            public long     EndTs;
            public int      Connections;
            public int      Pings;
        }

        // One entry per conversation (key = hash of the FIRST message): Sub Agents and Workers may share this client object
        // while they run, and their history must not be compared with the main chat.
        private readonly ConcurrentDictionary<string, PrefixFingerprint> _lastPrompt = new(StringComparer.Ordinal);

        private static string ShortHash(string text) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 6);

        private void CheckCacheHealth(
            JsonArray          contents,
            JsonArray          tools,
            string             systemPrompt,
            GeminiStreamResult sr,
            int                attempt,
            long               callStartTs,
            IAgentLogger       logger)
        {
            try
            {
                if (contents.Count == 0 || sr.InputTokens <= 0) return;

                var fp = new PrefixFingerprint
                {
                    SystemHash   = ShortHash(systemPrompt ?? ""),
                    ToolsHash    = ShortHash(tools.ToJsonString()),
                    Content      = new string[contents.Count],
                    Brief        = new string[contents.Count],
                    PromptTokens = sr.InputTokens,
                    EndTs        = Stopwatch.GetTimestamp(),
                    Connections  = Volatile.Read(ref s_connectionsOpened),
                    Pings        = Volatile.Read(ref s_pingsSent),
                };
                for (int i = 0; i < contents.Count; i++)
                {
                    string js = contents[i]?.ToJsonString() ?? "";
                    fp.Content[i] = ShortHash(js);
                    fp.Brief[i]   = $"#{i} ({contents[i]?["role"]?.GetValue<string>() ?? "?"}, {js.Length:N0} chars)";
                }

                string key = fp.Content[0];
                _lastPrompt.TryGetValue(key, out PrefixFingerprint? prev);
                if (_lastPrompt.Count > 32) _lastPrompt.Clear();
                _lastPrompt[key] = fp;

                if (prev == null || prev.PromptTokens < CACHE_MISS_MIN_TOKENS || sr.CachedTokens >= prev.PromptTokens / 2)
                    return;

                bool sysSame   = prev.SystemHash == fp.SystemHash;
                bool toolsSame = prev.ToolsHash  == fp.ToolsHash;
                int  common    = Math.Min(prev.Content.Length, fp.Content.Length);
                int  firstDiff = -1;
                for (int i = 0; i < common; i++)
                {
                    if (prev.Content[i] != fp.Content[i]) { firstDiff = i; break; }
                }

                string ourPart;
                if (!sysSame || !toolsSame)
                    ourPart = $"OUR PREFIX CHANGED: system prompt {(sysSame ? "same" : "CHANGED")}, tool declarations " +
                              $"{(toolsSame ? "same" : "CHANGED (a tool was loaded or changed, so a miss is expected here)")}.";
                else if (firstDiff >= 0)
                    ourPart = $"OUR PREFIX CHANGED: message {fp.Brief[firstDiff]} is not the same as in the previous request " +
                              $"(it was {prev.Brief[firstDiff]}). Nothing after it can come from the cache. Something edited the history in place.";
                else
                    ourPart = $"Our prefix did NOT change: the system prompt, the tool declarations and the first {common} messages are " +
                              "byte-identical to the previous request. So Google did not find its cache entry (evicted, or the call reached a server without it).";

                double idle     = Stopwatch.GetElapsedTime(prev.EndTs, callStartTs).TotalSeconds;
                int    newConns = fp.Connections - prev.Connections;
                int    pings    = fp.Pings - prev.Pings;
                double pct      = 100.0 * sr.CachedTokens / prev.PromptTokens;

                string msg =
                    $"Gemini cache miss: read {sr.CachedTokens:N0} of ~{prev.PromptTokens:N0} context tokens from cache ({pct:0}%), " +
                    $"so ~{Math.Max(0, sr.InputTokens - sr.CachedTokens):N0} tokens were billed at the full input price. " +
                    $"Idle since the previous answer: {idle:0}s | new connections since then: {newConns} | " +
                    $"keep-alive pings since then: {pings} | send attempt: {attempt}. {ourPart}" +
                    (string.IsNullOrEmpty(sr.RawUsageJson) ? "" : $" Usage block from Google: {sr.RawUsageJson}");

                logger.LogWarning(msg);
                SessionFileLogger.Log("GEMINI_CACHE", msg);
            }
            catch
            {
                // Diagnostics must never break a call.
            }
        }

        // ═════════════════════════════════════════════════════════════════════
        //  CACHE KEEP-ALIVE (same job as for Claude, see CacheKeepAlive / CallCacheKeepAlive in GTA.Builder)
        //
        //  Google's implicit prompt cache is dropped after a few minutes without a touch. A long thinking phase
        //  (5+ minutes, no request goes out) or a long tool therefore threw the whole history away and the next round paid
        //  the full price again. A ping is a tiny NON-streaming request (maxOutputTokens = 1) with exactly the same prefix
        //  (contents, system prompt, tools, thinking config) as the real call. It READS the cached prefix, and that
        //  restarts the timer.
        // ═════════════════════════════════════════════════════════════════════

        private const int KEEPALIVE_TIMEOUT_SECONDS = 120;
        private const int KEEPALIVE_MAX_SEND_ATTEMPTS = 3;

        private volatile string? _lastKeepAliveError;
        private volatile bool    _lastKeepAliveTransient;
        private volatile bool    _keepAliveDisabled;
        private int              _keepAliveClientErrors;

        /// <inheritdoc/>
        public bool SupportsCacheKeepAlive =>
            !_keepAliveDisabled && !string.IsNullOrWhiteSpace(AppConfig.GEMINI_API_KEY);

        /// <inheritdoc/>
        /// <remarks>Shorter than Claude's 240 s: real sessions lost the Gemini cache after only 169 s and 272 s of idle time.</remarks>
        public int CacheKeepAliveIntervalSeconds =>
            Math.Min(AppConfig.CACHE_KEEPALIVE_INTERVAL_SECONDS, AppConfig.GEMINI_KEEPALIVE_MAX_INTERVAL_SECONDS);

        /// <inheritdoc/>
        /// <remarks>Gemini has no 1-hour cache mode: the Claude setting cache_ttl = 1h must not switch its pings off.</remarks>
        public bool UsesOneHourCacheTtl => false;

        /// <inheritdoc/>
        public string? LastKeepAliveError => _lastKeepAliveError;

        /// <inheritdoc/>
        public bool LastKeepAliveFailureWasTransient => _lastKeepAliveTransient;

        /// <inheritdoc/>
        /// <remarks>
        /// Tool phase: the history ends with the assistant message that holds the unanswered functionCall(s). That message
        /// is dropped, so the ping has the prefix of the call that just ended (the cache entry that has to stay alive).
        /// </remarks>
        public Task<TokenUsage?> KeepCacheWarmAsync(
            JsonArray         messages,
            JsonArray         tools,
            string            systemPrompt,
            string            thinking,
            string            effort,
            IAgentLogger      logger,
            CancellationToken ct = default)
        {
            JsonArray contents = TranslateMessages(messages);
            while (contents.Count > 0 && contents[^1]?["role"]?.GetValue<string>() == "model")
                contents.RemoveAt(contents.Count - 1);

            return PingAsync(contents, tools, systemPrompt, thinking, effort, ct);
        }

        /// <inheritdoc/>
        /// <remarks>Long model call: <paramref name="messages"/> is the exact history of the running call (ends with a user message).</remarks>
        public Task<TokenUsage?> KeepCacheWarmDuringCallAsync(
            JsonArray         messages,
            JsonArray         tools,
            string            systemPrompt,
            string            thinking,
            string            effort,
            IAgentLogger      logger,
            CancellationToken ct = default)
            => PingAsync(TranslateMessages(messages), tools, systemPrompt, thinking, effort, ct);

        private async Task<TokenUsage?> PingAsync(
            JsonArray         contents,
            JsonArray         tools,
            string            systemPrompt,
            string            thinking,
            string            effort,
            CancellationToken ct)
        {
            _lastKeepAliveError     = null;
            _lastKeepAliveTransient = false;

            if (string.IsNullOrWhiteSpace(AppConfig.GEMINI_API_KEY))
            {
                _lastKeepAliveError = "gemini_api_key is empty in Config\\init.ini.";
                return null;
            }

            if (contents.Count == 0 || contents[^1]?["role"]?.GetValue<string>() != "user")
            {
                _lastKeepAliveError = "nothing to ping (the history does not end with a user message).";
                return null;
            }

            string payloadJson;
            try
            {
                payloadJson = BuildPayload(
                    contents, TranslateTools(tools), systemPrompt, 1, ResolveThinkingBudget(thinking, effort)).ToJsonString();
            }
            catch (Exception ex)
            {
                _lastKeepAliveError = $"could not build the ping: {ex.Message}";
                return null;
            }

            string url = $"{API_ROOT}{_model}:generateContent";

            for (int send = 1; send <= KEEPALIVE_MAX_SEND_ATTEMPTS; send++)
            {
                (TokenUsage? usage, string? error, int status, bool timedOut) = await PingOnceAsync(url, payloadJson, ct).ConfigureAwait(false);

                if (usage.HasValue)
                {
                    _keepAliveClientErrors  = 0;
                    _lastKeepAliveError     = null;
                    _lastKeepAliveTransient = false;
                    return usage;
                }

                // Worth sending again AT ONCE: network / proxy / TLS error, 408, 5xx. Not 429 (sending again makes it worse),
                // not other 4xx, and not a ping that already burned its own 120 s timeout.
                bool transient = !timedOut && (status is 408 or 500 or 502 or 503 or 504 || status == 0);

                _lastKeepAliveError     = $"{error} [send {send}/{KEEPALIVE_MAX_SEND_ATTEMPTS}, HTTP {status}]";
                // The loop may also retry at once after a timeout (the cache was not refreshed), so a timeout counts as temporary for it.
                _lastKeepAliveTransient = timedOut || transient;

                if (status is >= 400 and < 500 and not 408 and not 429)
                {
                    // The API rejected the ping itself: repeating it is pointless. 3 rejections in a row switch pings off.
                    if (Interlocked.Increment(ref _keepAliveClientErrors) >= 3)
                        _keepAliveDisabled = true;
                    break;
                }

                SessionFileLogger.Log("GEMINI",
                    $"Keep-alive ping failed on send {send}/{KEEPALIVE_MAX_SEND_ATTEMPTS}: {error} (HTTP {status})" +
                    (transient && send < KEEPALIVE_MAX_SEND_ATTEMPTS ? " - sending again at once" : ""));

                if (!transient) break;
            }

            return null;
        }

        private static async Task<(TokenUsage? Usage, string? Error, int Status, bool TimedOut)> PingOnceAsync(
            string url, string payloadJson, CancellationToken ct)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(KEEPALIVE_TIMEOUT_SECONDS));
            Interlocked.Increment(ref s_pingsSent);   // only used to explain a prompt-cache miss

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url);
                request.Headers.TryAddWithoutValidation("x-goog-api-key", AppConfig.GEMINI_API_KEY);
                request.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");

                using HttpResponseMessage response = await _sharedProxyClient.Value
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);

                string raw    = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                int    status = (int)response.StatusCode;

                if (!response.IsSuccessStatusCode)
                    return (null, $"HTTP {status}: {TryExtractError(raw)}", status, false);

                JsonNode? node  = JsonNode.Parse(raw);
                JsonNode? usage = node?["usageMetadata"];
                if (usage == null)
                    return (null, "ping response contained no usageMetadata", status, false);

                int prompt     = usage["promptTokenCount"]?.GetValue<int>()        ?? 0;
                int cached     = usage["cachedContentTokenCount"]?.GetValue<int>() ?? 0;
                int candidates = usage["candidatesTokenCount"]?.GetValue<int>()    ?? 0;
                int thoughts   = usage["thoughtsTokenCount"]?.GetValue<int>()      ?? 0;

                return (new TokenUsage
                {
                    InputTokens          = Math.Max(0, prompt - cached),
                    OutputTokens         = candidates + thoughts,
                    CacheReadInputTokens = cached,
                }, null, status, false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;   // the tool / call finished (or STOP): the keep-alive loop ends
            }
            catch (OperationCanceledException)
            {
                return (null, $"ping timed out after {KEEPALIVE_TIMEOUT_SECONDS}s", 0, true);
            }
            catch (Exception ex)
            {
                return (null, ex.InnerException?.Message ?? ex.Message, 0, false);
            }
        }

        private static int ResolveThinkingBudget(string thinking, string effort)
        {
            if (string.Equals(thinking, "disabled", StringComparison.OrdinalIgnoreCase))
                return 0;

            string e = (effort ?? AppConfig.GEMINI_DEFAULT_EFFORT).ToLowerInvariant();
            return e switch
            {
                "none" => 0,          // explicit "no reasoning effort" — thinking off
                _      => -1,         // dynamic — model decides its own budget per-request
            };
        }

        private static JsonArray TranslateMessages(JsonArray claudeMessages)
        {
            var result = new JsonArray();

            foreach (JsonNode? msg in claudeMessages)
            {
                if (msg == null) continue;

                string    role    = msg["role"]?.GetValue<string>() ?? "";
                JsonNode? content = msg["content"];

                if (role == "user")
                {
                    // A user message that holds tool_result blocks is NOT always "only tool results":
                    // the loop appends text / image blocks to the SAME message (a message the user typed
                    // while tools were running, the "[User pressed STOP]" note, the "retry" text that
                    // ConversationHistoryRepair merges in, injected files ...). Such a message must still
                    // produce ONE functionResponse per tool_result. If the tool_results are lost, Gemini
                    // sees a functionCall turn without its functionResponse and the chat is dead.
                    if (HasToolResult(content))
                    {
                        JsonArray parts = TranslateUserTurnWithToolResults(content!.AsArray());
                        if (parts.Count > 0)
                            result.Add(new JsonObject { ["role"] = "user", ["parts"] = parts });
                    }
                    else
                    {
                        result.Add(new JsonObject
                        {
                            ["role"]  = "user",
                            ["parts"] = TranslateUserParts(content),
                        });
                    }
                }
                else if (role == "assistant")
                {
                    JsonArray parts;

                    if (content is JsonArray blocks)
                    {
                        parts = ContentBlocksToGeminiParts(blocks);
                    }
                    else if (content is JsonValue strVal &&
                             strVal.TryGetValue<string>(out string? strContent))
                    {
                        parts = new JsonArray { new JsonObject { ["text"] = strContent ?? "" } };
                    }
                    else
                    {
                        parts = new JsonArray();
                    }

                    if (parts.Count > 0)
                        result.Add(new JsonObject { ["role"] = "model", ["parts"] = parts });
                }
                // Any other role is skipped (defensive).
            }

            return result;
        }

        private static JsonArray ContentBlocksToGeminiParts(JsonArray blocks)
        {
            var parts = new JsonArray();

            foreach (JsonNode? block in blocks)
            {
                string btype = block?["type"]?.GetValue<string>() ?? "";
                switch (btype)
                {
                    case "text":
                    {
                        string? txtSig = block!["thought_signature"]?.GetValue<string>();
                        var textPart = new JsonObject { ["text"] = block["text"]?.GetValue<string>() ?? "" };
                        if (!string.IsNullOrEmpty(txtSig))
                            textPart["thoughtSignature"] = txtSig;
                        parts.Add(textPart);
                        break;
                    }

                    case "tool_use":
                    {
                        string toolName = block!["name"]?.GetValue<string>() ?? "";
                        JsonNode? args  = block["input"]?.DeepClone() ?? new JsonObject();
                        string? sig     = block["thought_signature"]?.GetValue<string>();

                        var partObj = new JsonObject
                        {
                            ["functionCall"] = new JsonObject
                            {
                                ["name"] = toolName,
                                ["args"] = args,
                            },
                        };
                        if (!string.IsNullOrEmpty(sig))
                            partObj["thoughtSignature"] = sig;

                        parts.Add(partObj);
                        break;
                    }

                    // "thinking" blocks are intentionally skipped — Gemini has no
                    // equivalent replay mechanism wired up here.
                }
            }

            return parts;
        }

        /// <summary>
        /// read_video returns a block { type:"video", source:{ type:"file_uri"|"base64", media_type, uri|data, fps?, start_offset_sec?, end_offset_sec? } }.
        /// A function response can only carry text, so each video goes into the same user turn as an extra fileData or inlineData part
        /// (verified against Gemini generateContent: functionResponse parts first, then the video part, with videoMetadata).
        /// </summary>
        private static void CollectVideoParts(JsonNode? toolResultContent, JsonArray into)
        {
            if (toolResultContent is not JsonArray blocks) return;

            foreach (JsonNode? b in blocks)
            {
                if (b?["type"]?.GetValue<string>() != "video") continue;

                JsonNode? src     = b["source"];
                string?   srcType = src?["type"]?.GetValue<string>();
                string    mime    = src?["media_type"]?.GetValue<string>() ?? "video/mp4";

                JsonObject part;
                if (srcType == "base64")
                {
                    string? data = src?["data"]?.GetValue<string>();
                    if (string.IsNullOrEmpty(data)) continue;

                    part = new JsonObject
                    {
                        ["inlineData"] = new JsonObject
                        {
                            ["mimeType"] = mime,
                            ["data"]     = data,
                        },
                    };
                }
                else
                {
                    string? uri = src?["uri"]?.GetValue<string>();
                    if (string.IsNullOrEmpty(uri)) continue;

                    part = new JsonObject
                    {
                        ["fileData"] = new JsonObject
                        {
                            ["mimeType"] = mime,
                            ["fileUri"]  = uri,
                        },
                    };
                }
                var meta = new JsonObject();
                if (TryNumber(src?["fps"],              out double fps))   meta["fps"]         = fps;
                if (TryNumber(src?["start_offset_sec"], out double start)) meta["startOffset"] = SecondsText(start);
                if (TryNumber(src?["end_offset_sec"],   out double end))   meta["endOffset"]   = SecondsText(end);
                if (meta.Count > 0) part["videoMetadata"] = meta;

                into.Add(part);
            }
        }

        private static bool TryNumber(JsonNode? node, out double value)
        {
            value = 0;
            return node is JsonValue v && v.TryGetValue(out value);
        }

        private static string SecondsText(double seconds) =>
            seconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "s";

        /// <summary>Recover the original function name from a tool_use.id minted by this translator (see GeminiStreamParser).</summary>
        private static string RecoverNameFromToolUseId(string toolUseId)
        {
            int sep = toolUseId.IndexOf("__", StringComparison.Ordinal);
            return sep >= 0 && sep + 2 <= toolUseId.Length ? toolUseId[(sep + 2)..] : toolUseId;
        }

        /// <summary>True when the content array holds at least one tool_result block (it may hold text / image blocks too).</summary>
        private static bool HasToolResult(JsonNode? content)
        {
            if (content is not JsonArray arr || arr.Count == 0) return false;
            return arr.Any(n => n?["type"]?.GetValue<string>() == "tool_result");
        }

        /// <summary>
        /// One user turn that contains tool_result blocks (and maybe extra text / image blocks).
        /// Order of the parts: ALL functionResponse parts first (Gemini wants them directly after the functionCall turn),
        /// then the images / videos that came INSIDE the tool results (each image has a short label so the model knows which
        /// tool it belongs to), then every other block (user text, STOP note, injected files) in its original order.
        /// </summary>
        private static JsonArray TranslateUserTurnWithToolResults(JsonArray blocks)
        {
            var responseParts = new JsonArray();
            var mediaParts    = new JsonArray();
            var otherParts    = new JsonArray();

            foreach (JsonNode? block in blocks)
            {
                if (block == null) continue;
                string btype = block["type"]?.GetValue<string>() ?? "";

                switch (btype)
                {
                    case "tool_result":
                    {
                        string toolUseId = block["tool_use_id"]?.GetValue<string>() ?? "";
                        string name      = RecoverNameFromToolUseId(toolUseId);
                        string outputTxt = ExtractText(block["content"]);

                        responseParts.Add(new JsonObject
                        {
                            ["functionResponse"] = new JsonObject
                            {
                                ["name"]     = name,
                                ["response"] = new JsonObject { ["result"] = outputTxt },
                            },
                        });
                        CollectImageParts(block["content"], name, mediaParts);
                        CollectVideoParts(block["content"], mediaParts);
                        break;
                    }

                    case "text":
                    {
                        string text = block["text"]?.GetValue<string>() ?? "";
                        if (text.Length > 0)
                            otherParts.Add(new JsonObject { ["text"] = text });
                        break;
                    }

                    case "image":
                    {
                        string data = block["source"]?["data"]?.GetValue<string>() ?? "";
                        if (data.Length == 0) break;
                        otherParts.Add(new JsonObject
                        {
                            ["inlineData"] = new JsonObject
                            {
                                ["mimeType"] = block["source"]?["media_type"]?.GetValue<string>() ?? "image/png",
                                ["data"]     = data,
                            },
                        });
                        break;
                    }
                    // Other block types are skipped gracefully.
                }
            }

            var parts = new JsonArray();
            foreach (JsonNode? p in responseParts) parts.Add(p!.DeepClone());
            foreach (JsonNode? p in mediaParts)    parts.Add(p!.DeepClone());
            foreach (JsonNode? p in otherParts)    parts.Add(p!.DeepClone());
            return parts;
        }

        /// <summary>
        /// A function response can only carry text, so an image returned by a tool (load_image, screenshots ...) goes into the
        /// same user turn as extra inlineData parts, right after the functionResponse parts. Without this the Gemini model never
        /// sees the picture, it only gets the text of the result and starts to guess.
        /// </summary>
        private static void CollectImageParts(JsonNode? toolResultContent, string toolName, JsonArray into)
        {
            if (toolResultContent is not JsonArray blocks) return;

            foreach (JsonNode? b in blocks)
            {
                if (b?["type"]?.GetValue<string>() != "image") continue;

                string data = b["source"]?["data"]?.GetValue<string>() ?? "";
                if (data.Length == 0) continue;

                into.Add(new JsonObject { ["text"] = $"[Image returned by the tool call '{toolName}':]" });
                into.Add(new JsonObject
                {
                    ["inlineData"] = new JsonObject
                    {
                        ["mimeType"] = b["source"]?["media_type"]?.GetValue<string>() ?? "image/png",
                        ["data"]     = data,
                    },
                });
            }
        }

        /// <summary>Translate a user content payload to a Gemini "parts" array.</summary>
        private static JsonArray TranslateUserParts(JsonNode? content)
        {
            var parts = new JsonArray();

            if (content is JsonValue sv && sv.TryGetValue<string>(out string? plain))
            {
                parts.Add(new JsonObject { ["text"] = plain ?? "" });
                return parts;
            }

            if (content is JsonArray arr)
            {
                foreach (JsonNode? block in arr)
                {
                    string btype = block?["type"]?.GetValue<string>() ?? "";

                    if (btype == "text")
                    {
                        parts.Add(new JsonObject { ["text"] = block!["text"]?.GetValue<string>() ?? "" });
                    }
                    else if (btype == "image")
                    {
                        string mediaType = block!["source"]?["media_type"]?.GetValue<string>() ?? "image/png";
                        string data      = block["source"]?["data"]?.GetValue<string>() ?? "";

                        parts.Add(new JsonObject
                        {
                            ["inlineData"] = new JsonObject
                            {
                                ["mimeType"] = mediaType,
                                ["data"]     = data,
                            },
                        });
                    }
                    // Other block types (document, etc.) are skipped gracefully.
                }
                return parts;
            }

            parts.Add(new JsonObject { ["text"] = "" });
            return parts;
        }

        /// <summary>Extract a plain text string from a Claude content payload (string or array of text blocks).</summary>
        private static string ExtractText(JsonNode? content)
        {
            if (content == null) return "";

            if (content is JsonValue v && v.TryGetValue<string>(out string? s))
                return s ?? "";

            if (content is JsonArray arr)
            {
                var sb = new StringBuilder();
                foreach (JsonNode? block in arr)
                {
                    if (block?["type"]?.GetValue<string>() == "text")
                        sb.Append(block["text"]?.GetValue<string>() ?? "");
                }
                return sb.ToString();
            }

            return "";
        }

        private static string ExtractPartialText(JsonArray blocks) =>
            string.Concat(blocks
                .Where(b => b?["type"]?.GetValue<string>() == "text")
                .Select(b => b!["text"]?.GetValue<string>() ?? ""));

        private static void MergePartialText(JsonArray contentBlocks, string partialText)
        {
            if (string.IsNullOrEmpty(partialText)) return;

            foreach (JsonNode? block in contentBlocks)
            {
                if (block?["type"]?.GetValue<string>() == "text")
                {
                    string existing = block["text"]?.GetValue<string>() ?? "";
                    block["text"]   = partialText + existing;
                    return;
                }
            }

            // No text block in the continuation — add one at the front.
            contentBlocks.Insert(0, new JsonObject { ["type"] = "text", ["text"] = partialText });
        }

        /// <summary>Convert Claude tool definitions to Gemini functionDeclarations.</summary>
        private static JsonArray TranslateTools(JsonArray claudeTools)
        {
            var result = new JsonArray();

            foreach (JsonNode? tool in claudeTools)
            {
                if (tool == null) continue;
                if (tool["input_schema"] == null) continue; // Claude-native tool — skip

                string name = tool["name"]?.GetValue<string>()        ?? "";
                string desc = tool["description"]?.GetValue<string>() ?? "";

                JsonNode? parameters = tool["input_schema"]?.DeepClone();
                StripCacheControl(parameters);

                result.Add(new JsonObject
                {
                    ["name"]        = name,
                    ["description"] = desc,
                    ["parameters"]  = parameters
                                      ?? new JsonObject
                                      {
                                          ["type"]       = "object",
                                          ["properties"] = new JsonObject(),
                                      },
                });
            }

            return result;
        }

        /// <summary>Recursively remove "cache_control" keys from a JSON tree.</summary>
        private static void StripCacheControl(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                obj.Remove("cache_control");
                foreach (var kv in obj.ToList())
                    StripCacheControl(kv.Value);
            }
            else if (node is JsonArray arr)
            {
                foreach (JsonNode? child in arr)
                    StripCacheControl(child);
            }
        }

        /// <summary>Assemble the full JSON request body for one streamGenerateContent call.</summary>
        private static JsonObject BuildPayload(
            JsonArray contents,
            JsonArray geminiTools,
            string    systemPrompt,
            int       safeTokens,
            int       thinkingBudget)
        {
            var thinkingConfig = new JsonObject { ["thinkingBudget"] = thinkingBudget };
            if (thinkingBudget != 0)
                thinkingConfig["includeThoughts"] = true;

            var generationConfig = new JsonObject
            {
                ["maxOutputTokens"] = safeTokens,
                ["thinkingConfig"]  = thinkingConfig,
            };

            var payload = new JsonObject
            {
                ["contents"]         = contents.DeepClone().AsArray(),
                ["generationConfig"] = generationConfig,
            };

            if (!string.IsNullOrWhiteSpace(systemPrompt))
            {
                payload["system_instruction"] = new JsonObject
                {
                    ["parts"] = new JsonArray { new JsonObject { ["text"] = systemPrompt } },
                };
            }

            if (geminiTools.Count > 0)
            {
                payload["tools"] = new JsonArray
                {
                    new JsonObject { ["functionDeclarations"] = geminiTools.DeepClone().AsArray() },
                };
            }

            return payload;
        }

        private string BuildUrl() =>
            $"{API_ROOT}{_model}:streamGenerateContent?alt=sse";
        /// <summary>Counts every new TCP/TLS connection (through the proxy). Only used to explain a prompt-cache miss.</summary>
        private static async ValueTask<System.IO.Stream> ConnectCountedAsync(SocketsHttpConnectionContext ctx, CancellationToken token)
        {
            Interlocked.Increment(ref s_connectionsOpened);
            return await SystemProxy.RaceConnectAsync(ctx.DnsEndPoint, token).ConfigureAwait(false);
        }


        private static readonly Lazy<HttpClient> _sharedProxyClient = new(() =>
        {
            var handler = new SocketsHttpHandler
            {
                Proxy                       = SystemProxy.CreateWebProxy(), // Windows system proxy + current Windows login (SSO)
                UseProxy                    = true,
                DefaultProxyCredentials     = CredentialCache.DefaultCredentials,
                ConnectTimeout              = TimeSpan.FromSeconds(AppConfig.CONNECT_TIMEOUT_SECONDS),
                ConnectCallback             = static (ctx, token) => ConnectCountedAsync(ctx, token),
                PooledConnectionLifetime    = TimeSpan.FromMinutes(AppConfig.GEMINI_POOLED_CONNECTION_LIFETIME_MINUTES),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(AppConfig.GEMINI_POOLED_CONNECTION_IDLE_MINUTES),
                KeepAlivePingPolicy         = HttpKeepAlivePingPolicy.Always,
                KeepAlivePingDelay          = TimeSpan.FromSeconds(30),
                KeepAlivePingTimeout        = TimeSpan.FromSeconds(15),
            };
            return new HttpClient(new VpnFailoverHandler(handler))
            {
                Timeout               = Timeout.InfiniteTimeSpan,
                DefaultRequestVersion = HttpVersion.Version20,
                DefaultVersionPolicy  = HttpVersionPolicy.RequestVersionOrLower,
            };
        });

        /// <summary>Extract a human-readable error message from a Gemini error body. Returns the raw body (truncated) if parsing fails.</summary>
        private static string TryExtractError(string body)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("error", out JsonElement err) &&
                    err.TryGetProperty("message", out JsonElement msg))
                    return msg.GetString() ?? body;
            }
            catch { /* fall through */ }
            return body.Length > 300 ? body[..300] + "…" : body;
        }
    }
}
