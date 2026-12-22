using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace GTA.Core
{
    // ═══════════════════════════════════════════════════════════════════════════════
    //  GeminiInteractionsClient — streaming client for Google's Interactions API
    //  (v1beta/interactions). Ported from the standalone GeminiAutomaton project.
    //
    //  Differences to the old project (on purpose):
    //    • API key comes from init.ini (gemini_api_key) — nothing is hard-coded.
    //    • Proxy = Windows system proxy + current Windows login (SystemProxy), same as every other client here.
    //      The old code had a proxy user/password in source and DISABLED TLS validation. Both are gone.
    //    • Model = AppConfig.GEMINI_MODEL.
    //    • Dedicated HttpClient per session (IDisposable): keeps one sticky HTTP/2 (or HTTP/1.1) proxy/TLS tunnel
    //      alive across the whole Gemini session so parallel summon_gemini runs never steal each other's pooled
    //      connections and Google's implicit cache stays warm.
    //
    //  Conversation memory is SERVER-SIDE: pass the previous interaction's id as previousInteractionId and the
    //  server rebuilds the context. Nothing is resent by the client.
    //  This client never throws mid-stream: transport / parse failures become an "error" event.
    // ═══════════════════════════════════════════════════════════════════════════════
    public sealed class GeminiInteractionsClient : IDisposable
    {
        private const string INTERACTIONS_ENDPOINT = "https://generativelanguage.googleapis.com/v1beta/interactions";

        /// <summary>Retries (before the first byte of the stream) for transient HTTP / proxy errors.</summary>
        private const int MAX_TRANSIENT_ATTEMPTS = 6;

        /// <summary>Bounds one non-stored cache keep-alive ping.</summary>
        private const int KEEPALIVE_TIMEOUT_SECONDS = 120;

        private readonly HttpClient _http;
        private bool _disposed;
        private int  _connectionsOpened;

        public string Model { get; }

        /// <summary>
        /// How many TCP/TLS connections (through the proxy) this session has opened so far. Normally 1 (+1 per proxy drop).
        /// Used only to explain a cache miss: a new connection may land on another Google server that has no cache entry.
        /// </summary>
        public int ConnectionsOpened => Volatile.Read(ref _connectionsOpened);

        public GeminiInteractionsClient(string? model = null)
        {
            Model = string.IsNullOrWhiteSpace(model) ? AppConfig.GEMINI_MODEL : model!;
            _http = CreateSessionHttpClient();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _http.Dispose();
        }

        /// <summary>Builds a function_result entry for the follow-up call after a tool ran.</summary>
        public static JsonObject BuildFunctionResult(string callId, string name, JsonNode? result) =>
            new JsonObject
            {
                ["type"]    = "function_result",
                ["call_id"] = callId,
                ["name"]    = name,
                ["result"]  = result,
            };

        /// <summary>Stream one turn with a plain user message (starts or continues a conversation).</summary>
        public IAsyncEnumerable<GeminiStreamEvent> StreamInteractionAsync(
            string                        input,
            GeminiGenerationConfig?       generationConfig,
            string?                       previousInteractionId,
            IReadOnlyList<GeminiToolDecl> tools,
            CancellationToken             ct = default)
            => StreamCoreAsync(JsonValue.Create(input)!, generationConfig, previousInteractionId, tools, ct);

        /// <summary>Stream the continuation after tool call(s): send the function_result entries back.</summary>
        public IAsyncEnumerable<GeminiStreamEvent> StreamFunctionResultsAsync(
            JsonArray                     functionResults,
            string                        previousInteractionId,
            GeminiGenerationConfig?       generationConfig,
            IReadOnlyList<GeminiToolDecl> tools,
            CancellationToken             ct = default)
            => StreamCoreAsync(functionResults, generationConfig, previousInteractionId, tools, ct);

        /// <summary>
        /// Cache keep-alive ping for long-running tools. Sends a tiny non-stored interaction (<c>store: false</c>,
        /// <c>max_output_tokens: 1</c>) continuing <paramref name="previousInteractionId"/> with the EXACT SAME
        /// <paramref name="generationConfig"/> (thinking_level / thinking_summaries must match so Google's server-side
        /// implicit cache prefix matches!) and <paramref name="tools"/>. Refreshes the ~5-minute implicit cache and
        /// keeps the proxy/TLS tunnel active without modifying the stored server-side conversation chain.
        /// </summary>
        public async Task<(GeminiInteractionUsage? Usage, string? Error, int StatusCode)> KeepCacheWarmAsync(
            JsonNode                      placeholderResults,
            string                        previousInteractionId,
            GeminiGenerationConfig        generationConfig,
            IReadOnlyList<GeminiToolDecl> tools,
            CancellationToken             ct = default)
        {
            // A network hiccup must NOT cost the cache: a transient failure is retried IMMEDIATELY (no waiting), up to
            // this many sends. Real case: "Unable to read data from the transport connection: the existing connection
            // was forcibly closed by the remote host" (a dead pooled connection). The very next send opens a NEW
            // connection and normally works. Waiting for the next 120 s keep-alive tick could let Google's cache expire.
            const int MaxPingSendAttempts = 3;

            (GeminiInteractionUsage? Usage, string? Error, int StatusCode) result = (null, "no ping was sent", 0);
            for (int attempt = 1; attempt <= MaxPingSendAttempts; attempt++)
            {
                result = await KeepCacheWarmOnceAsync(
                    placeholderResults, previousInteractionId, generationConfig, tools, ct).ConfigureAwait(false);

                if (result.Usage != null) return result;
                if (!IsTransientPingFailure(result.StatusCode, result.Error)) return result;   // 4xx etc: retrying is pointless

                SessionFileLogger.Log("GEMINI",
                    $"Keep-alive ping failed on attempt {attempt}/{MaxPingSendAttempts}: {result.Error}" +
                    (attempt < MaxPingSendAttempts ? " (retrying at once)" : " (giving up for this tick)"));
            }
            return result;
        }

        /// <summary>
        /// Worth an immediate new send: network / proxy / TLS error or timeout (status 0, not "no API key"),
        /// 408, 500, 502, 503, 504. NOT 429 (rate limited: sending again at once only makes it worse) and not other 4xx.
        /// </summary>
        private static bool IsTransientPingFailure(int statusCode, string? error)
        {
            if (statusCode is 408 or 500 or 502 or 503 or 504) return true;
            if (statusCode != 0) return false;
            // A ping that ran into its own 120 s timeout already burned two minutes: no immediate triple send
            // (the keep-alive loop tries again after a short pause).
            if (error != null && error.StartsWith("ping timed out", StringComparison.OrdinalIgnoreCase)) return false;
            // Status 0 with a missing key is a config problem, not a network problem.
            return error == null || !error.Contains("gemini_api_key", StringComparison.OrdinalIgnoreCase);
        }

        private async Task<(GeminiInteractionUsage? Usage, string? Error, int StatusCode)> KeepCacheWarmOnceAsync(
            JsonNode                      placeholderResults,
            string                        previousInteractionId,
            GeminiGenerationConfig        generationConfig,
            IReadOnlyList<GeminiToolDecl> tools,
            CancellationToken             ct)
        {
            string apiKey = AppConfig.GEMINI_API_KEY;
            if (string.IsNullOrWhiteSpace(apiKey))
                return (null, "gemini_api_key is empty in Config\\init.ini.", 0);

            GeminiGenerationConfig pingConfig = generationConfig with { MaxOutputTokens = 1 };
            string body = BuildRequestBody(
                placeholderResults, pingConfig, previousInteractionId, Model, tools, store: false, stream: false);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(KEEPALIVE_TIMEOUT_SECONDS));

            using var req = new HttpRequestMessage(HttpMethod.Post, INTERACTIONS_ENDPOINT)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);

            try
            {
                using HttpResponseMessage resp = await _http
                    .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                    .ConfigureAwait(false);

                string raw = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                int code = (int)resp.StatusCode;

                if (!resp.IsSuccessStatusCode)
                    return (null, $"HTTP {code}: {Clip(raw, 300)}", code);

                JsonNode? node = JsonNode.Parse(raw);
                GeminiInteractionUsage? usage = ParseUsage(node?["usage"]);
                return usage != null
                    ? (usage, null, code)
                    : (null, "ping response contained no usage object", code);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return (null, $"ping timed out after {KEEPALIVE_TIMEOUT_SECONDS}s", 0);
            }
            catch (Exception ex)
            {
                return (null, ex.InnerException?.Message ?? ex.Message, 0);
            }
        }

        private async IAsyncEnumerable<GeminiStreamEvent> StreamCoreAsync(
            JsonNode                                   input,
            GeminiGenerationConfig?                    generationConfig,
            string?                                    previousInteractionId,
            IReadOnlyList<GeminiToolDecl>              tools,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            string apiKey = AppConfig.GEMINI_API_KEY;
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                yield return new GeminiStreamEvent("error", Error: "gemini_api_key is empty in Config\\init.ini.");
                yield break;
            }

            string body = BuildRequestBody(
                input, generationConfig, previousInteractionId, Model, tools, store: true, stream: true);

            HttpResponseMessage? resp = null;
            string?              failure = null;
            bool                 fastRetry = false;

            for (int attempt = 1; attempt <= MAX_TRANSIENT_ATTEMPTS; attempt++)
            {
                if (attempt > 1)
                {
                    TimeSpan delay = fastRetry
                        ? TimeSpan.FromMilliseconds(500)
                        : TimeSpan.FromSeconds(Math.Min(2 * (attempt - 1), 6));
                    try { await Task.Delay(delay, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                }
                fastRetry = false;

                var attemptSw = Stopwatch.StartNew();
                using var headersCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headersCts.CancelAfter(TimeSpan.FromSeconds(AppConfig.GEMINI_HEADERS_TIMEOUT_SECONDS));

                using var req = new HttpRequestMessage(HttpMethod.Post, INTERACTIONS_ENDPOINT)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
                req.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);

                HttpResponseMessage? r = null;
                Exception?           sendEx = null;
                try { r = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headersCts.Token).ConfigureAwait(false); }
                catch (Exception ex) { sendEx = ex; }

                if (ct.IsCancellationRequested) { r?.Dispose(); throw new OperationCanceledException(ct); }

                if (sendEx != null)
                {
                    bool timedOut = sendEx is OperationCanceledException;
                    failure = timedOut
                        ? $"Headers timeout after {AppConfig.GEMINI_HEADERS_TIMEOUT_SECONDS}s"
                        : (sendEx.InnerException?.Message ?? sendEx.Message);
                    fastRetry = !timedOut;
                    SessionFileLogger.Log("GEMINI",
                        $"SendAsync failed on attempt {attempt}/{MAX_TRANSIENT_ATTEMPTS} after {attemptSw.ElapsedMilliseconds}ms: {failure}");
                    if (attempt < MAX_TRANSIENT_ATTEMPTS) continue;   // network hiccup / headers timeout: try again
                    break;
                }

                if (r!.IsSuccessStatusCode)
                {
                    SessionFileLogger.LogVerbose("GEMINI",
                        $"Headers 200 OK (HTTP/{r.Version}) in {attemptSw.ElapsedMilliseconds}ms on attempt {attempt}");
                    resp = r;
                    break;
                }

                string errRaw = "";
                try { errRaw = await r.Content.ReadAsStringAsync(ct).ConfigureAwait(false); } catch { /* best effort */ }
                int code = (int)r.StatusCode;
                bool transient = code is 408 or 429 or 500 or 502 or 503 or 504;
                r.Dispose();

                failure = $"HTTP {code}: {Clip(errRaw, 600)}";
                SessionFileLogger.Log("GEMINI",
                    $"Non-success HTTP {code} on attempt {attempt}/{MAX_TRANSIENT_ATTEMPTS} after {attemptSw.ElapsedMilliseconds}ms" +
                    (transient && attempt < MAX_TRANSIENT_ATTEMPTS ? " (retrying)" : " (giving up)"));
                if (!transient || attempt >= MAX_TRANSIENT_ATTEMPTS) break;
            }

            if (resp == null)
            {
                yield return new GeminiStreamEvent("error", Error: failure ?? "no response");
                yield break;
            }

            using (resp)
            {
                Stream?    stream   = null;
                Exception? streamEx = null;
                try { stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false); }
                catch (Exception ex) { streamEx = ex; }

                if (streamEx != null)
                {
                    yield return new GeminiStreamEvent("error", Error: streamEx.Message);
                    yield break;
                }

                using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                streamCts.CancelAfter(TimeSpan.FromSeconds(AppConfig.STREAM_TIMEOUT_SECONDS));

                using var reader = new StreamReader(stream!, Encoding.UTF8);
                string?       currentEvent = null;
                var           data         = new StringBuilder();
                bool          sawDone      = false;

                while (true)
                {
                    string?    line   = null;
                    Exception? readEx = null;
                    try { line = await reader.ReadLineAsync(streamCts.Token).ConfigureAwait(false); }
                    catch (Exception ex) { readEx = ex; }

                    if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);

                    if (readEx != null)
                    {
                        if (sawDone) break;   // trailing chunk drain timed out after 'done': stream already complete
                        yield return new GeminiStreamEvent("error",
                            Error: readEx is OperationCanceledException
                                ? $"Stream timeout: no data for {AppConfig.STREAM_TIMEOUT_SECONDS}s."
                                : readEx.Message);
                        yield break;
                    }
                    if (line == null) break;   // clean EOF (chunked 0\r\n\r\n consumed -> connection stays reusable)

                    if (sawDone) continue;     // drain any trailing blank lines to EOF

                    // Any byte moved: restart the stall timer.
                    streamCts.CancelAfter(TimeSpan.FromSeconds(AppConfig.STREAM_TIMEOUT_SECONDS));

                    if (line.Length == 0)
                    {
                        // Blank line = dispatch the accumulated event block (SSE framing).
                        if (currentEvent != null)
                        {
                            var evt = ParseSseEvent(currentEvent, data.ToString());
                            if (evt != null) yield return evt;
                            if (currentEvent == "done")
                            {
                                sawDone = true;
                                streamCts.CancelAfter(TimeSpan.FromSeconds(2));   // bound EOF trailer drain
                            }
                        }
                        currentEvent = null;
                        data.Clear();
                        continue;
                    }

                    if (line[0] == ':') continue;   // SSE comment / keep-alive

                    if (line.StartsWith("event:", StringComparison.Ordinal))
                        currentEvent = line.Substring(6).Trim();
                    else if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        if (data.Length > 0) data.Append('\n');
                        data.Append(line.Substring(5).Trim());
                    }
                }

                // Defensive: flush a trailing event when the stream ended without a final blank line.
                if (!sawDone && currentEvent != null && data.Length > 0)
                {
                    var evt = ParseSseEvent(currentEvent, data.ToString());
                    if (evt != null) yield return evt;
                }
            }
        }

        // ═══════════════════════════════════════════════════════════════════════
        // Helpers
        // ═══════════════════════════════════════════════════════════════════════

        private HttpClient CreateSessionHttpClient()
        {
            var handler = new SocketsHttpHandler
            {
                Proxy                          = SystemProxy.CreateWebProxy(),   // Windows system proxy + current Windows login (SSO)
                UseProxy                       = true,
                DefaultProxyCredentials        = CredentialCache.DefaultCredentials,
                ConnectTimeout                 = TimeSpan.FromSeconds(AppConfig.CONNECT_TIMEOUT_SECONDS),
                ConnectCallback                = async (ctx, token) =>
                {
                    int n  = Interlocked.Increment(ref _connectionsOpened);
                    var sw = Stopwatch.StartNew();
                    Stream tunnel = await SystemProxy.RaceConnectAsync(ctx.DnsEndPoint, token).ConfigureAwait(false);
                    SessionFileLogger.Log("GEMINI",
                        $"New HTTP connection #{n} of this Gemini session opened to {ctx.DnsEndPoint} in {sw.ElapsedMilliseconds}ms.");
                    return tunnel;
                },
                PooledConnectionLifetime       = TimeSpan.FromMinutes(AppConfig.GEMINI_POOLED_CONNECTION_LIFETIME_MINUTES),
                PooledConnectionIdleTimeout    = TimeSpan.FromMinutes(AppConfig.GEMINI_POOLED_CONNECTION_IDLE_MINUTES),
                KeepAlivePingPolicy            = HttpKeepAlivePingPolicy.Always,
                KeepAlivePingDelay             = TimeSpan.FromSeconds(30),
                KeepAlivePingTimeout           = TimeSpan.FromSeconds(15),
                EnableMultipleHttp2Connections = false,
            };
            return new HttpClient(new VpnFailoverHandler(handler))
            {
                Timeout               = Timeout.InfiniteTimeSpan,   // timeouts are handled per request
                DefaultRequestVersion = HttpVersion.Version20,
                DefaultVersionPolicy  = HttpVersionPolicy.RequestVersionOrLower,
            };
        }

        private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";

        private static string BuildRequestBody(
            JsonNode                      input,
            GeminiGenerationConfig?       gc,
            string?                       previousInteractionId,
            string                        model,
            IReadOnlyList<GeminiToolDecl> tools,
            bool                          store,
            bool                          stream)
        {
            var root = new JsonObject
            {
                ["model"] = model,
                ["input"] = input.DeepClone(),
                ["store"] = store,
            };
            if (stream)
                root["stream"] = true;

            if (previousInteractionId != null)
                root["previous_interaction_id"] = previousInteractionId;

            if (gc != null)
            {
                var g = new JsonObject();
                if (gc.ThinkingLevel     != null) g["thinking_level"]     = gc.ThinkingLevel;
                if (gc.ThinkingSummaries != null) g["thinking_summaries"] = gc.ThinkingSummaries;
                if (gc.MaxOutputTokens   != null) g["max_output_tokens"]  = gc.MaxOutputTokens.Value;
                if (gc.Temperature       != null) g["temperature"]        = gc.Temperature.Value;
                if (g.Count > 0) root["generation_config"] = g;
            }

            // Google: resend the same tool declarations on every turn of a conversation that uses tools.
            if (tools.Count > 0)
            {
                var arr = new JsonArray();
                foreach (var t in tools)
                    arr.Add(new JsonObject
                    {
                        ["type"]        = "function",
                        ["name"]        = t.Name,
                        ["description"] = t.Description,
                        ["parameters"]  = t.ParametersSchema.DeepClone(),
                    });
                root["tools"] = arr;
            }

            return root.ToJsonString();
        }

        /// <summary>One complete SSE frame → event. Never throws: a parse failure becomes an "error" event.</summary>
        private static GeminiStreamEvent? ParseSseEvent(string eventType, string data)
        {
            if (eventType == "done")
                return new GeminiStreamEvent("done", RawData: data);

            try
            {
                var node = JsonNode.Parse(data);

                switch (eventType)
                {
                    case "interaction.created":
                    {
                        var ic = node?["interaction"];
                        return new GeminiStreamEvent(eventType,
                            InteractionId: ic?["id"]?.GetValue<string>(),
                            Status:        ic?["status"]?.GetValue<string>(),
                            RawData:       data);
                    }
                    case "step.start":
                    {
                        int?    idx      = node?["index"]?.GetValue<int>();
                        var     step     = node?["step"];
                        string? stepType = step?["type"]?.GetValue<string>();

                        string? initial = null, fcId = null, fcName = null, fcArgs = null;

                        if (stepType == "thought")            initial = ConcatText(step?["summary"]?.AsArray());
                        else if (stepType == "model_output")  initial = ConcatText(step?["content"]?.AsArray());
                        else if (stepType == "function_call")
                        {
                            fcId   = step?["id"]?.GetValue<string>() ?? step?["call_id"]?.GetValue<string>();
                            fcName = step?["name"]?.GetValue<string>();
                            fcArgs = step?["arguments"]?.ToJsonString();
                        }

                        return new GeminiStreamEvent(eventType,
                            StepIndex: idx, StepType: stepType, InitialText: initial,
                            FunctionCallId: fcId, FunctionCallName: fcName, FunctionCallArgumentsJson: fcArgs,
                            RawData: data);
                    }
                    case "step.delta":
                    {
                        int?    idx       = node?["index"]?.GetValue<int>();
                        var     delta     = node?["delta"];
                        string? deltaType = delta?["type"]?.GetValue<string>();

                        string? text = null;
                        if (deltaType == "text")
                        {
                            text = delta?["text"]?.GetValue<string>();
                        }
                        else if (deltaType == "thought_summary")
                        {
                            var content = (delta as JsonObject)?["content"];
                            if (content is JsonObject contentObj)
                                text = contentObj["text"] is JsonValue tv && tv.TryGetValue<string>(out string? s) ? s : null;
                            else if (content is JsonArray contentArr)
                            {
                                var sb = new StringBuilder();
                                foreach (var e in contentArr)
                                    if (e is JsonObject eo && eo["text"] is JsonValue ev && ev.TryGetValue<string>(out string? t) && t != null)
                                        sb.Append(t);
                                text = sb.Length > 0 ? sb.ToString() : null;
                            }
                        }

                        string? sig  = deltaType == "thought_signature" ? delta?["signature"]?.GetValue<string>() : null;
                        string? args = null;
                        if (deltaType != null && deltaType != "text" && deltaType != "thought_summary" && deltaType != "thought_signature")
                        {
                            // Unknown delta type (e.g. partial function-call arguments): try the plausible field names.
                            args = delta?["text"]?.GetValue<string>()
                                ?? delta?["arguments"]?.GetValue<string>()
                                ?? delta?["partial_json"]?.GetValue<string>();
                        }

                        return new GeminiStreamEvent(eventType,
                            StepIndex: idx, TextDelta: text, ThoughtSignatureDelta: sig, ArgumentsDelta: args, RawData: data);
                    }
                    case "step.stop":
                        return new GeminiStreamEvent(eventType, StepIndex: node?["index"]?.GetValue<int>(), RawData: data);

                    case "interaction.completed":
                    {
                        var icc = node?["interaction"];
                        return new GeminiStreamEvent(eventType,
                            InteractionId: icc?["id"]?.GetValue<string>(),
                            Status:        icc?["status"]?.GetValue<string>(),
                            Usage:         ParseUsage(icc?["usage"]),
                            RawData:       data);
                    }
                    case "error":
                    {
                        string? msg = node?["error"]?["message"]?.GetValue<string>()
                                   ?? node?["message"]?.GetValue<string>()
                                   ?? data;
                        return new GeminiStreamEvent(eventType, Error: msg, RawData: data);
                    }
                    default:
                        return new GeminiStreamEvent(eventType, RawData: data);
                }
            }
            catch (Exception ex)
            {
                return new GeminiStreamEvent("error", Error: $"Failed parsing SSE event '{eventType}': {ex.Message}", RawData: data);
            }
        }

        private static string? ConcatText(JsonArray? entries)
        {
            if (entries == null) return null;
            var sb = new StringBuilder();
            foreach (var e in entries)
            {
                string? t = e?["text"]?.GetValue<string>();
                if (t != null) sb.Append(t);
            }
            return sb.Length > 0 ? sb.ToString() : null;
        }

        private static GeminiInteractionUsage? ParseUsage(JsonNode? usage)
        {
            if (usage == null) return null;
            int? Get(string key) => usage[key] is { } v ? v.GetValue<int>() : null;
            return new GeminiInteractionUsage(
                TotalInputTokens:   Get("total_input_tokens"),
                TotalOutputTokens:  Get("total_output_tokens"),
                TotalThoughtTokens: Get("total_thought_tokens"),
                TotalCachedTokens:  Get("total_cached_tokens") ?? Get("cached_content_token_count"),
                TotalTokens:        Get("total_tokens"));
        }
    }
}
