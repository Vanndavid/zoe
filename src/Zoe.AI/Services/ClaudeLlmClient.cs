using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta.Messages;
using Microsoft.Extensions.Logging;
using Zoe.AI.Interfaces;
using Zoe.Application.Interfaces;

namespace Zoe.AI.Services;

/// <summary>
/// Talks to Claude through the official Anthropic SDK. Whenever there is no key, no network,
/// an API error or a refusal, it answers with <see cref="RuleBasedLlmClient"/>'s offline text
/// and <see cref="LlmResponse.IsFallback"/> set, and never throws.
/// </summary>
/// <remarks>
/// Redaction and the sent-to-Claude log wrap this client (see <see cref="RedactingLlmClient"/>),
/// so requests reaching it are already redacted.
/// </remarks>
public sealed class ClaudeLlmClient : ILlmClient, IDisposable
{
    public const string ApiKeyEnvironmentVariable = "ANTHROPIC_API_KEY";

    private readonly ISecretStore _secrets;
    private readonly RuleBasedLlmClient _offline;
    private readonly ILogger<ClaudeLlmClient> _logger;
    private readonly Func<string, string?> _environment;
    private readonly object _clientLock = new();
    private AnthropicClient? _client;
    private string? _clientApiKey;

    public ClaudeLlmClient(
        ISecretStore secrets,
        RuleBasedLlmClient offline,
        ILogger<ClaudeLlmClient> logger,
        string? model = null,
        Func<string, string?>? environment = null)
    {
        _secrets = secrets;
        _offline = offline;
        _logger = logger;
        Model = string.IsNullOrWhiteSpace(model) ? ClaudeRequestFactory.DefaultModel : model.Trim();
        _environment = environment ?? Environment.GetEnvironmentVariable;
    }

    public string Model { get; }

    /// <summary>
    /// Why the most recent call fell back to offline text, or null after a successful call.
    /// Shown by Settings → Test connection.
    /// </summary>
    public string? LastError { get; private set; }

    public bool HasApiKey => ResolveApiKey() is not null;

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Checked on every call: a key can be added or removed while Zoe runs.
        var apiKey = ResolveApiKey();
        if (apiKey is null)
        {
            return await FallBackAsync(request, "No Anthropic API key is set.", ct);
        }

        try
        {
            var parameters = ClaudeRequestFactory.Build(request, Model);
            var timeout = ClaudeRequestFactory.TimeoutFor(request.Effort);
            var client = GetClient(apiKey).WithOptions(options => options with { Timeout = timeout });

            var message = await client.Beta.Messages.Create(parameters, ct);
            var servedBy = message.Model.Raw();

            if (message.StopReason?.Raw() == "refusal")
            {
                _logger.LogWarning(
                    "Claude declined the {Job} request even after the server-side fallback; using offline text",
                    request.Job);
                return await FallBackAsync(request, "Claude declined this request.", ct);
            }

            var text = string.Concat(message.Content
                .Select(block => block.Value)
                .OfType<BetaTextBlock>()
                .Select(block => block.Text)).Trim();

            if (text.Length == 0)
            {
                _logger.LogWarning(
                    "Claude returned no text for {Job} (stop reason {StopReason}); using offline text",
                    request.Job,
                    message.StopReason?.Raw());
                return await FallBackAsync(request, "Claude returned an empty answer.", ct);
            }

            var usage = message.Usage;
            LastError = null;
            _logger.LogInformation(
                "Claude answered {Job} with {Model}: {InputTokens} in, {OutputTokens} out, {CacheRead} cache read",
                request.Job,
                servedBy,
                usage.InputTokens,
                usage.OutputTokens,
                usage.CacheReadInputTokens ?? 0);

            return new LlmResponse(
                text,
                new LlmUsage(
                    servedBy,
                    ToInt(usage.InputTokens),
                    ToInt(usage.OutputTokens),
                    ToInt(usage.CacheReadInputTokens ?? 0),
                    ToInt(usage.CacheCreationInputTokens ?? 0)),
                IsFallback: false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (AnthropicRateLimitException ex)
        {
            return await FailAsync(request, ex, "Claude is rate limiting Zoe; try again shortly.", ct);
        }
        catch (Anthropic5xxException ex)
        {
            return await FailAsync(request, ex, "Claude's servers had an error.", ct);
        }
        catch (AnthropicUnauthorizedException ex)
        {
            return await FailAsync(request, ex, "The Anthropic API key was rejected.", ct);
        }
        catch (AnthropicApiException ex)
        {
            return await FailAsync(request, ex, $"Claude rejected the request: {ex.Message}", ct);
        }
        catch (HttpRequestException ex)
        {
            return await FailAsync(request, ex, "Couldn't reach Claude. Check the network connection.", ct);
        }
        catch (OperationCanceledException ex)
        {
            return await FailAsync(request, ex, "Claude didn't answer in time.", ct);
        }
        catch (AnthropicException ex)
        {
            return await FailAsync(request, ex, $"Couldn't talk to Claude: {ex.Message}", ct);
        }
    }

    public void Dispose()
    {
        lock (_clientLock)
        {
            (_client as IDisposable)?.Dispose();
            _client = null;
            _clientApiKey = null;
        }
    }

    private string? ResolveApiKey()
    {
        var fromEnvironment = _environment(ApiKeyEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return fromEnvironment.Trim();
        }

        try
        {
            var stored = _secrets.Get(SecretNames.AnthropicApiKey);
            return string.IsNullOrWhiteSpace(stored) ? null : stored.Trim();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't read the Anthropic API key from the secret store");
            return null;
        }
    }

    private AnthropicClient GetClient(string apiKey)
    {
        lock (_clientLock)
        {
            if (_client is null || !string.Equals(_clientApiKey, apiKey, StringComparison.Ordinal))
            {
                (_client as IDisposable)?.Dispose();
                _client = new AnthropicClient { ApiKey = apiKey };
                _clientApiKey = apiKey;
            }

            return _client;
        }
    }

    private Task<LlmResponse> FailAsync(LlmRequest request, Exception ex, string reason, CancellationToken ct)
    {
        // Exception messages come from the SDK and the API, never from the prompt.
        _logger.LogWarning(ex, "Claude call for {Job} failed; using offline text", request.Job);
        return FallBackAsync(request, reason, ct);
    }

    private async Task<LlmResponse> FallBackAsync(LlmRequest request, string reason, CancellationToken ct)
    {
        LastError = reason;
        var offline = await _offline.CompleteAsync(request, ct);
        return offline with { IsFallback = true };
    }

    private static int ToInt(long value) => value > int.MaxValue ? int.MaxValue : (int)value;
}
