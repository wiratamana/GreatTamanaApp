using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace GTA.Core
{
    public interface ILlmClient
    {
        /// <summary>Human-readable name shown in log lines (e.g. "Claude", "GPT").</summary>
        string ProviderName { get; }

        /// <summary>Exact model/deployment name string sent to the API</summary>
        string ModelName { get; }

        /// <summary>
        /// The client a WORKER (level 2, dispatched by a Sub Agent) runs on. Default: the same client (same model).
        /// <see cref="ClaudeClient"/> returns a client on the cheaper worker model (<c>AppConfig.WORKER_MODEL</c>).
        /// Sub Agents (level 1) never use this: they run on this client.
        /// </summary>
        ILlmClient CreateWorkerClient() => this;

        /// <summary>Send one agentic round and return the assistant response.</summary>
        Task<JsonObject?> CallAsync(
            JsonArray         messages,
            JsonArray         tools,
            string            systemPrompt,
            int               maxTokens,
            string            thinking,
            string            effort,
            bool              debug,
            IAgentLogger      logger,
            IStreamRenderer   renderer,
            CancellationToken ct = default);

        /// <summary>
        /// True when this client can keep its prompt cache warm while a long tool runs (see <see cref="KeepCacheWarmAsync"/>).
        /// Default: no.
        /// </summary>
        bool SupportsCacheKeepAlive => false;

        /// <summary>
        /// Seconds without a cache touch before the keep-alive sends a ping. Default: the global setting
        /// (<c>cache_keepalive_interval_seconds</c>, 240 s, made for the 300 s cache of Claude).
        /// Gemini overrides it with a shorter time: its implicit cache is dropped earlier than the nominal 5 minutes.
        /// </summary>
        int CacheKeepAliveIntervalSeconds => AppConfig.CACHE_KEEPALIVE_INTERVAL_SECONDS;

        /// <summary>
        /// True when the chat itself writes 1-hour cache entries (then no keep-alive is needed for a long tool / long call).
        /// Default: the global Claude setting <c>cache_ttl = 1h</c>. Gemini has no such mode, so it returns false.
        /// </summary>
        bool UsesOneHourCacheTtl => AppConfig.CACHE_TTL_1H;

        /// <summary>Why the last keep-alive ping failed (null when the last ping was fine or none was sent). For the GUI.</summary>
        string? LastKeepAliveError => null;

        /// <summary>
        /// True when the last FAILED ping was a temporary problem (network error, timeout, overload), so the keep-alive
        /// should try again right away instead of waiting a whole interval. False for a rejection or when unknown. Default: false.
        /// </summary>
        bool LastKeepAliveFailureWasTransient => false;

        /// <summary>
        /// Send ONE tiny request that re-reads the cached prefix so the provider's cache timer restarts.
        /// <paramref name="messages"/> is the live history, which still ENDS WITH the assistant tool_use message
        /// (not answered yet) — the implementation drops it. Returns the usage of the ping (to be added to the
        /// session total), or null when nothing was sent / it failed. Never throws for API errors.
        /// </summary>
        Task<TokenUsage?> KeepCacheWarmAsync(
            JsonArray         messages,
            JsonArray         tools,
            string            systemPrompt,
            string            thinking,
            string            effort,
            IAgentLogger      logger,
            CancellationToken ct = default)
            => Task.FromResult<TokenUsage?>(null);
        /// <summary>
        /// Like <see cref="KeepCacheWarmAsync"/>, but sent WHILE a model call of <paramref name="messages"/> is still running
        /// (a long thinking phase can be longer than the 5-minute cache lifetime). <paramref name="messages"/> is the EXACT
        /// history of the running call: it ENDS WITH A USER message and nothing is dropped. The ping has the same cache key as
        /// the running call, so it restarts the timer of the entry that call wrote. Default: not supported (returns null).
        /// </summary>
        Task<TokenUsage?> KeepCacheWarmDuringCallAsync(
            JsonArray         messages,
            JsonArray         tools,
            string            systemPrompt,
            string            thinking,
            string            effort,
            IAgentLogger      logger,
            CancellationToken ct = default)
            => Task.FromResult<TokenUsage?>(null);

        /// <summary>
        /// True when this client can make a 1-HOUR cache entry with a keep-alive ping (used while Claude waits for Gemini,
        /// see <see cref="KeepCacheWarmOneHourAsync"/>). Becomes false when the API rejects the 1h TTL. Default: no.
        /// </summary>
        bool SupportsOneHourCacheKeepAlive => false;

        /// <summary>
        /// Like <see cref="KeepCacheWarmAsync"/>, but every cache breakpoint of the ping asks for the 1-HOUR lifetime.
        /// The ping then also WRITES a 1h entry for the part of the history that was not cached yet (the last user message),
        /// and that entry covers the whole prefix. The usage tells what happened: CacheCreation1hInputTokens &gt; 0 means a 1h
        /// entry was made. Default: not supported (returns null).
        /// </summary>
        Task<TokenUsage?> KeepCacheWarmOneHourAsync(
            JsonArray         messages,
            JsonArray         tools,
            string            systemPrompt,
            string            thinking,
            string            effort,
            IAgentLogger      logger,
            CancellationToken ct = default)
            => Task.FromResult<TokenUsage?>(null);
    }
}
