using System.Text.Json;
using Anthropic.Models.Beta;
using Anthropic.Models.Beta.Messages;
using Zoe.AI.Interfaces;

namespace Zoe.AI.Services;

/// <summary>
/// Turns an <see cref="LlmRequest"/> into an Anthropic Messages request. Pure, so it can be unit-tested.
/// </summary>
public static class ClaudeRequestFactory
{
    public const string DefaultModel = "claude-opus-5-5";
    public const string ModelConfigKey = "Claude:Model";

    private static readonly TimeSpan StandardTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan HighEffortTimeout = TimeSpan.FromSeconds(180);

    public static MessageCreateParams Build(LlmRequest request, string model)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);

        var outputConfig = new BetaOutputConfig
        {
            // Claude Opus 5.5 defaults to medium, so always say what this job needs.
            Effort = MapEffort(request.Effort),
            Format = string.IsNullOrWhiteSpace(request.JsonSchema)
                ? null
                : new BetaJsonOutputFormat { Schema = ParseSchema(request.JsonSchema) }
        };

        // No Thinking: Opus 5.5 always thinks, and disabling it is a 400. No prefill, no forced tool_choice.
        return new MessageCreateParams
        {
            Model = model,
            MaxTokens = request.MaxTokens,
            // A policy refusal is re-served by a fallback model inside the same call.
            Betas = [AnthropicBeta.ServerSideFallback2026_07_01],
            Fallbacks = new Default(),
            System = new List<BetaTextBlockParam>
            {
                new()
                {
                    Text = request.StablePrefix,
                    CacheControl = new BetaCacheControlEphemeral()
                }
            },
            Messages = [new BetaUserMessageParam { Content = request.Prompt }],
            OutputConfig = outputConfig
        };
    }

    public static Effort MapEffort(LlmEffort effort) => effort switch
    {
        LlmEffort.Low => Effort.Low,
        LlmEffort.Medium => Effort.Medium,
        LlmEffort.High => Effort.High,
        _ => throw new ArgumentOutOfRangeException(nameof(effort), effort, "Unknown effort.")
    };

    public static TimeSpan TimeoutFor(LlmEffort effort) =>
        effort == LlmEffort.High ? HighEffortTimeout : StandardTimeout;

    public static Dictionary<string, JsonElement> ParseSchema(string jsonSchema)
    {
        var schema = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(jsonSchema);
        return schema ?? throw new ArgumentException("The JSON schema must be a JSON object.", nameof(jsonSchema));
    }
}
