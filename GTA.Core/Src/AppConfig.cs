using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace GTA.Core
{
    /// <summary>Central configuration. Secrets and environment-specific values are read from Config\init.ini.</summary>
    public static class AppConfig
    {
        // ── Azure ──
        public static string AZURE_KEY  => InitSettings.Get("azure_key");
        public static string AZURE_BASE => InitSettings.Get("azure_anthropic_endpoint");
        public const string MODEL       = "claude-sonnet-5-5";

        /// <summary>
        /// Model of WORKERS (level 2: dispatched by a Sub Agent) when the parent runs on Claude. Sub Agents (level 1) and the
        /// main chat keep using <see cref="MODEL"/>. Must match a section in model_pricing.ini (plus an optional
        /// "-over-100k" section). Other providers (GPT, Gemini) have no cheaper worker model: their Workers use the parent's model.
        /// </summary>
        public const string WORKER_MODEL = "claude-haiku-5-5";

        /// <summary>
        /// Thinking effort of a Worker that runs on <see cref="WORKER_MODEL"/>. The chat's own effort (often "high" / "xhigh") made a
        /// Haiku Worker think for 128,000 tokens (8+ minutes) about ONE detail, hit max_tokens, and deliver nothing.
        /// A Worker does grunt work from a complete brief, so it does not need deep thinking. Must be a value of VALID_EFFORT.
        /// </summary>
        public const string WORKER_EFFORT = "medium";

        /// <summary>
        /// How often a Sub Agent / Worker may be asked again after one reply that was cut by max_tokens with NO usable text
        /// (all tokens went into thinking). Each retry tells the agent to stop thinking long and act, and turns thinking OFF for that call.
        /// </summary>
        public const int SUB_AGENT_MAX_TRUNCATION_RETRIES = 2;

        /// <summary>
        /// Prompt-cache lifetime for the Claude (Azure) calls. Init key 'cache_ttl': "5m" (DEFAULT) or "1h".
        /// "1h" makes EVERY cache write cost more (see CacheWrite1h in model_pricing.ini), so it is OFF by default.
        /// Long tool runs (cmake, tests, long CLI) are covered by the cache keep-alive instead (see CACHE_KEEPALIVE).
        /// If the API rejects 'ttl', AzureApiClient falls back to 5m.
        /// </summary>
        public static bool CACHE_TTL_1H =>
            string.Equals(InitSettings.Get("cache_ttl", "5m").Trim(), "1h", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Cache keep-alive. Init key 'cache_keepalive': "on" (DEFAULT) or "off".
        /// While ONE tool runs for a long time, a tiny request (reads the cached prefix, writes nothing new) is sent
        /// every CACHE_KEEPALIVE_INTERVAL_SECONDS. A cache READ refreshes the 5-minute timer, so the history does not
        /// expire. Cost: one cache READ (0.1x input price) per ping, only when a tool runs longer than the interval.
        /// Not used when cache_ttl = "1h" (the 1-hour entry already survives).
        /// </summary>
        public static bool CACHE_KEEPALIVE =>
            !string.Equals(InitSettings.Get("cache_keepalive", "on").Trim(), "off", StringComparison.OrdinalIgnoreCase);

        /// <summary>Seconds between keep-alive pings. Init key 'cache_keepalive_interval_seconds' (default 240, allowed 30..280; the cache TTL is 300).</summary>
        public static int CACHE_KEEPALIVE_INTERVAL_SECONDS =>
            int.TryParse(InitSettings.Get("cache_keepalive_interval_seconds", "240").Trim(), out int s)
                ? Math.Clamp(s, 30, 280)
                : 240;

        /// <summary>
        /// While Claude WAITS FOR GEMINI (summon_gemini: often an hour or more), the keep-alive makes ONE 1-hour cache
        /// entry and then pings only every CACHE_1H_KEEPALIVE_INTERVAL_SECONDS, instead of every 4 minutes.
        /// Init key 'cache_gemini_wait_1h': "on" (DEFAULT) or "off". The chat itself stays on the 5-minute cache all the time:
        /// the 1h entry is made by the keep-alive ping only, and only for the length of the Gemini wait.
        /// </summary>
        public static bool CACHE_GEMINI_WAIT_1H =>
            !string.Equals(InitSettings.Get("cache_gemini_wait_1h", "on").Trim(), "off", StringComparison.OrdinalIgnoreCase);

        /// <summary>Seconds between keep-alive pings in the 1-hour mode. Init key 'cache_1h_keepalive_interval_seconds' (default 3000 = 50 min, allowed 600..3300; the 1h TTL is 3600).</summary>
        public static int CACHE_1H_KEEPALIVE_INTERVAL_SECONDS =>
            int.TryParse(InitSettings.Get("cache_1h_keepalive_interval_seconds", "3000").Trim(), out int s)
                ? Math.Clamp(s, 600, 3300)
                : 3000;

        // ── GPT (Azure OpenAI Responses API) ──
        public static string GPT_BASE => InitSettings.Get("azure_cognitive_endpoint");
        public const string GPT_MODEL          = "gpt-6.1-sol";
        public const string GPT_DEFAULT_EFFORT = "medium";

        // ── Gemini ──
        public static string GEMINI_API_KEY => InitSettings.Get("gemini_api_key");
        public const string GEMINI_MODEL          = "gemini-4-carbon";
        public const string GEMINI_DEFAULT_EFFORT = "medium";

        // ── Proxy: nothing is configured. See SystemProxy / ProxyBridge (Windows system proxy + current Windows login). ──

        // ── Init file values ──
        /// <summary>GitHub PAT for the git_* online tools (key 'github_pat'); tools may override per call.</summary>
        public static string GITHUB_PAT => InitSettings.Get("github_pat");

        // ── API-enforced output token ceiling ──
        public const int MAX_TOKENS_HARD_CAP = 128_000;

        // ── Defaults ──
        public const bool   DEFAULT_SEARCH     = false; // web tools are Anthropic-direct only; Azure returns 400
        public const string DEFAULT_SYSTEM     = "You are a helpful and knowledgeable assistant.";
        public const int    DEFAULT_MAX_TOKENS = 128_000;
        public const string DEFAULT_THINKING   = "adaptive";
        public const string DEFAULT_EFFORT     = "high";
        public const bool   DEFAULT_DEBUG      = false;
        public const bool   DEFAULT_VERBOSE    = false;

        // ── Retry ──
        public const int MAX_RETRIES    = 99;
        public const int RETRY_DELAY_MS = 500;

        // ── Timeouts ──
        /// <summary>Full SSE stream-body read duration.</summary>
        public const int STREAM_TIMEOUT_SECONDS  = 600;
        /// <summary>Default timeout for non-streaming HTTP requests.</summary>
        public const int DEFAULT_TIMEOUT_SECONDS = 30;
        /// <summary>Fail-fast timeout for TCP/TLS/proxy-auth connect.</summary>
        public const int CONNECT_TIMEOUT_SECONDS = 20;
        /// <summary>Bounds connect + proxy-auth + TLS + upload + wait for response headers.</summary>
        public const int HEADERS_TIMEOUT_SECONDS = 90;
        /// <summary>While the request body is being uploaded: give up only when NO byte moved for this long.</summary>
        public const int UPLOAD_STALL_TIMEOUT_SECONDS = 60;
        /// <summary>Max lifetime of a pooled connection (kept under the 5-minute prompt-cache TTL).</summary>
        public const int POOLED_CONNECTION_LIFETIME_MINUTES = 4;
        /// <summary>Immediate connect-level retries inside one outer attempt.</summary>
        public const int MAX_CONNECT_RETRIES = 555;
        public const int CONNECT_RETRY_DELAY_MS = 300;
        /// <summary>
        /// Bounds wait for Gemini response headers. Unlike Claude, gemini-4-carbon (especially with thinking_level='high'
        /// or 200k+ token context) frequently queues/prefills for 60-180s before sending HTTP 200 headers; cutting it off
        /// at 90s aborts valid calls right before they answer, triggers 3x90s retries, and expires the 5-minute cache.
        /// </summary>
        public const int GEMINI_HEADERS_TIMEOUT_SECONDS = 300;
        /// <summary>Max lifetime of a Gemini pooled connection (kept long to preserve sticky GFE routing + avoid cold proxy reconnects).</summary>
        public const int GEMINI_POOLED_CONNECTION_LIFETIME_MINUTES = 30;
        /// <summary>Idle timeout of a Gemini pooled connection (survives multi-minute tool runs without tearing down the proxy tunnel).</summary>
        public const int GEMINI_POOLED_CONNECTION_IDLE_MINUTES = 10;
        /// <summary>
        /// Upper bound on seconds between Gemini cache keep-alive pings (tool phase AND during a long model call).
        /// 120s, not 180s: real sessions lost the cache after only 169s and 272s idle although the nominal TTL is ~300s,
        /// and a ping on a 500k-token context costs ~$0.07 while one miss costs ~$1.
        /// </summary>
        public const int GEMINI_KEEPALIVE_MAX_INTERVAL_SECONDS = 120;

        /// <summary>Last-resort cap on tool-call rounds; intentionally effectively unlimited.</summary>
        public const int MAX_AGENTIC_ROUNDS = 999_999;

        /// <summary>
        /// How many dispatched Sub Agents of ONE model response may run at the same time. The others wait for a free
        /// slot. Keeps API rate limits (HTTP 429) and token cost under control.
        /// The limit is PER BATCH: the Workers of each Sub Agent have their own limit of the same size (a shared pool would
        /// deadlock, because the Sub Agents that wait for their Workers hold the slots). So up to 4 Sub Agents x 4 Workers can run.
        /// NOTE: the text of the dispatch_sub_agent tool description (DispatchSubAgentTool.cs) names this number.
        /// A tool description must be a compile-time constant, so change it THERE too.
        /// </summary>
        public const int MAX_PARALLEL_SUB_AGENTS = 4;

        /// <summary>
        /// When the prompt of one model call (uncached input + cache read + cache write) reaches this many tokens, the NEXT round
        /// starts with a system notice that suggests the tool context_shrink (see GTA.Builder.ContextShrink).
        /// </summary>
        public const int CONTEXT_SHRINK_SUGGEST_TOKENS = 500_000;

        /// <summary>
        /// If the agent ignores the notice, it is repeated only after the prompt grew by this many tokens (no nagging every round).
        /// </summary>
        public const int CONTEXT_SHRINK_RESUGGEST_STEP = 100_000;

        // ── Clear old tool results (Settings switch, see GTA.Builder.OldToolResultClearer) ──

        /// <summary>The old tool results are cleared when the context (the last call's prompt, or an estimate at the start of a turn) is at least this big.</summary>
        public const int TOOL_RESULT_CLEAR_TRIGGER_TOKENS = 150_000;

        /// <summary>The newest this-many tool results are never cleared.</summary>
        public const int TOOL_RESULT_CLEAR_KEEP_LAST = 10;

        /// <summary>A tool result shorter than this many characters is not worth clearing (the placeholder is about as long).</summary>
        public const int TOOL_RESULT_CLEAR_MIN_RESULT_CHARS = 2_000;

        /// <summary>
        /// Nothing is cleared unless ALL candidates together hold at least this many characters (about 28,000 tokens).
        /// Clearing edits the middle of the history = one prompt cache rewrite, so it must be worth it: one big batch, never a little every round.
        /// </summary>
        public const int TOOL_RESULT_CLEAR_MIN_TOTAL_CHARS = 100_000;

        // ── Valid value sets ──
        public static readonly HashSet<string> VALID_THINKING =
            new(StringComparer.OrdinalIgnoreCase) { "adaptive", "disabled" };

        public static readonly HashSet<string> VALID_EFFORT =
            new(StringComparer.OrdinalIgnoreCase) { "none", "minimal", "low", "medium", "high", "xhigh", "max" };

        public static readonly HashSet<string> IMAGE_EXTS =
            new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".webp" };

        public static readonly JsonArray WEB_TOOLS = JsonNode.Parse("""
        [
          {
            "type": "web_search_20260209",
            "name": "web_search"
          },
          {
            "type": "web_fetch_20260209",
            "name": "web_fetch"
          }
        ]
        """)!.AsArray();
    }
}
