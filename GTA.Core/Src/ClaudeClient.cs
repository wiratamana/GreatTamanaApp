using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace GTA.Core
{
    public sealed class ClaudeClient : ILlmClient
    {
        private readonly string _model;

        /// <param name="model">Model sent to the API. Null / empty = <see cref="AppConfig.MODEL"/> (the main chat and Sub Agents).</param>
        public ClaudeClient(string? model = null)
        {
            _model = string.IsNullOrWhiteSpace(model) ? AppConfig.MODEL : model.Trim();
        }

        /// <inheritdoc/>
        public string ProviderName => "Claude";

        /// <inheritdoc/>
        /// <remarks>Matches the section name expected in model_pricing.ini.</remarks>
        public string ModelName => _model;

        /// <inheritdoc/>
        /// <remarks>A Worker runs on <see cref="AppConfig.WORKER_MODEL"/> (cheaper). Its cache is separate from the Sub Agent's (a cache belongs to one model).</remarks>
        public ILlmClient CreateWorkerClient() => new ClaudeClient(AppConfig.WORKER_MODEL);

        public Task<JsonObject?> CallAsync(
            JsonArray         messages,
            JsonArray         tools,
            string            systemPrompt,
            int               maxTokens,
            string            thinking,
            string            effort,
            bool              debug,
            IAgentLogger      logger,
            IStreamRenderer   renderer,
            CancellationToken ct = default)
            => AzureApiClient.CallAzureAsync(
                   messages, tools, systemPrompt,
                   maxTokens, thinking, effort,
                   debug, logger, renderer, ct, _model);

        /// <inheritdoc/>
        public bool SupportsCacheKeepAlive => !AzureApiClient.KeepAliveDisabled;

        /// <inheritdoc/>
        public string? LastKeepAliveError => AzureApiClient.LastKeepAliveError;

        /// <inheritdoc/>
        public bool LastKeepAliveFailureWasTransient => AzureApiClient.LastKeepAliveFailureTransient;

        /// <inheritdoc/>
        public Task<TokenUsage?> KeepCacheWarmAsync(
            JsonArray         messages,
            JsonArray         tools,
            string            systemPrompt,
            string            thinking,
            string            effort,
            IAgentLogger      logger,
            CancellationToken ct = default)
            => AzureApiClient.KeepCacheWarmAsync(messages, tools, systemPrompt, thinking, effort, logger, ct, model: _model);

        /// <inheritdoc/>
        public Task<TokenUsage?> KeepCacheWarmDuringCallAsync(
            JsonArray         messages,
            JsonArray         tools,
            string            systemPrompt,
            string            thinking,
            string            effort,
            IAgentLogger      logger,
            CancellationToken ct = default)
            => AzureApiClient.KeepCacheWarmAsync(messages, tools, systemPrompt, thinking, effort, logger, ct, model: _model, duringCall: true);

        /// <inheritdoc/>
        public bool SupportsOneHourCacheKeepAlive => !AzureApiClient.KeepAliveDisabled && !AzureApiClient.OneHourTtlRejected;

        /// <inheritdoc/>
        public Task<TokenUsage?> KeepCacheWarmOneHourAsync(
            JsonArray         messages,
            JsonArray         tools,
            string            systemPrompt,
            string            thinking,
            string            effort,
            IAgentLogger      logger,
            CancellationToken ct = default)
            => AzureApiClient.KeepCacheWarmAsync(messages, tools, systemPrompt, thinking, effort, logger, ct, forceOneHour: true, model: _model);
    }
}
