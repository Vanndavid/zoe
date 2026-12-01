using System.Text;
using System.Text.Json;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Helpers.Beta;
using Anthropic.Models.Beta;
using Anthropic.Models.Beta.Messages;
using Microsoft.Extensions.Logging;
using Zoe.AI.Interfaces;
using Zoe.AI.Prompts;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;

namespace Zoe.AI.Services;

public sealed record ChatTransportMessage(string Role, string Text);

public sealed record ChatTransportIteration(
    string PromptSummary,
    string ResponseText,
    LlmUsage? Usage);

public sealed record ChatTransportResponse(
    string AssistantText,
    IReadOnlyList<ChatTransportIteration> Iterations,
    bool IsOffline = false);

public interface IChatTransport
{
    Task<ChatTransportResponse> RunAsync(
        string model,
        string systemPrompt,
        IReadOnlyList<ChatTransportMessage> redactedHistory,
        Func<string, IReadOnlyDictionary<string, JsonElement>, CancellationToken, Task<string>> executeToolAsync,
        Action<string>? onTextDelta,
        CancellationToken ct);
}

/// <summary>
/// Conversational mentor agent backed by Anthropic's <see cref="BetaToolRunner"/> with strict
/// read-only and proposal tools, outbound redaction, monthly budget enforcement, and full outbound logging.
/// </summary>
public sealed class ChatAgent : IChatAgent
{
    public const string BudgetReachedMessage = "Budget reached";
    public const string MissingApiKeyMessage = "No Anthropic API key is configured. Add one in Settings to chat with Zoe.";
    public const int MaxToolIterations = 8;
    public const int MaxTokens = 4096;

    private readonly IChatRepository _chatRepository;
    private readonly ChatToolBox _toolBox;
    private readonly IGoalRepository _goalRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IOutboundRedactor _redactor;
    private readonly IOutboundLogRepository _outboundLogRepository;
    private readonly IUsageLedger _usageLedger;
    private readonly ISecretStore _secretStore;
    private readonly TimeProvider _clock;
    private readonly ILogger<ChatAgent> _logger;
    private readonly string _model;
    private readonly Func<string, string?> _environment;
    private readonly IChatTransport? _transportOverride;

    public ChatAgent(
        IChatRepository chatRepository,
        ChatToolBox toolBox,
        IGoalRepository goalRepository,
        ISettingsRepository settingsRepository,
        IOutboundRedactor redactor,
        IOutboundLogRepository outboundLogRepository,
        IUsageLedger usageLedger,
        ISecretStore secretStore,
        TimeProvider clock,
        ILogger<ChatAgent> logger,
        string? model = null,
        Func<string, string?>? environment = null,
        IChatTransport? transportOverride = null)
    {
        _chatRepository = chatRepository ?? throw new ArgumentNullException(nameof(chatRepository));
        _toolBox = toolBox ?? throw new ArgumentNullException(nameof(toolBox));
        _goalRepository = goalRepository ?? throw new ArgumentNullException(nameof(goalRepository));
        _settingsRepository = settingsRepository ?? throw new ArgumentNullException(nameof(settingsRepository));
        _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
        _outboundLogRepository = outboundLogRepository ?? throw new ArgumentNullException(nameof(outboundLogRepository));
        _usageLedger = usageLedger ?? throw new ArgumentNullException(nameof(usageLedger));
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _model = string.IsNullOrWhiteSpace(model) ? ClaudeRequestFactory.DefaultModel : model.Trim();
        _environment = environment ?? Environment.GetEnvironmentVariable;
        _transportOverride = transportOverride;
    }

    public async Task<ChatTurnResult> SendAsync(
        Guid conversationId,
        string userMessage,
        Action<string>? onTextDelta = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userMessage))
        {
            throw new ArgumentException("Message cannot be empty.", nameof(userMessage));
        }

        var trimmedUserMessage = userMessage.Trim();
        var now = _clock.GetUtcNow();

        var conversation = await _chatRepository.GetConversationAsync(conversationId, ct);
        if (conversation is null)
        {
            var title = trimmedUserMessage.Length <= 80
                ? trimmedUserMessage
                : $"{trimmedUserMessage[..77]}...";
            conversation = await _chatRepository.CreateConversationAsync(
                new ChatConversation
                {
                    Id = conversationId == Guid.Empty ? Guid.NewGuid() : conversationId,
                    Title = title,
                    CreatedAt = now,
                    UpdatedAt = now
                },
                ct);
        }

        var existingMessages = await _chatRepository.GetMessagesAsync(conversation.Id, ct);

        await _chatRepository.AddMessageAsync(
            new ChatMessage
            {
                ConversationId = conversation.Id,
                Role = ChatMessage.UserRole,
                Text = trimmedUserMessage,
                CreatedAt = now
            },
            ct);

        var settings = await _settingsRepository.GetAsync(ct) ?? new UserSettings();
        var spentThisMonth = await _usageLedger.GetMonthToDateAsync(ct);
        if (settings.MonthlyBudgetUsd >= 0m && spentThisMonth >= settings.MonthlyBudgetUsd)
        {
            await SaveAssistantReplyAsync(conversation, BudgetReachedMessage, ct);
            onTextDelta?.Invoke(BudgetReachedMessage);
            return new ChatTurnResult(
                conversation.Id,
                BudgetReachedMessage,
                Proposals: [],
                BudgetReached: true,
                IsOffline: true);
        }

        var goals = await _goalRepository.GetAllAsync(ct);
        var rawSystemPrompt = PromptBuilder.BuildChatSystemPrompt(settings, goals);
        var redactedSystemPrompt = _redactor.RedactText(rawSystemPrompt);

        var redactedHistory = new List<ChatTransportMessage>(existingMessages.Count + 1);
        foreach (var msg in existingMessages)
        {
            redactedHistory.Add(new ChatTransportMessage(msg.Role, _redactor.RedactText(msg.Text)));
        }

        var redactedUserMessage = _redactor.RedactText(trimmedUserMessage);
        redactedHistory.Add(new ChatTransportMessage(ChatMessage.UserRole, redactedUserMessage));

        var proposals = new List<ChatProposal>();
        Task<string> ExecuteToolAsync(string name, IReadOnlyDictionary<string, JsonElement> input, CancellationToken token) =>
            _toolBox.ExecuteAsync(name, input, proposals, token);

        ChatTransportResponse transportResponse;
        if (_transportOverride is not null)
        {
            transportResponse = await _transportOverride.RunAsync(
                _model,
                redactedSystemPrompt,
                redactedHistory,
                ExecuteToolAsync,
                onTextDelta,
                ct);
        }
        else
        {
            var apiKey = ResolveApiKey();
            if (apiKey is null)
            {
                await SaveAssistantReplyAsync(conversation, MissingApiKeyMessage, ct);
                onTextDelta?.Invoke(MissingApiKeyMessage);
                return new ChatTurnResult(
                    conversation.Id,
                    MissingApiKeyMessage,
                    Proposals: [],
                    BudgetReached: false,
                    IsOffline: true);
            }

            transportResponse = await RunAnthropicToolLoopAsync(
                apiKey,
                redactedSystemPrompt,
                redactedHistory,
                ExecuteToolAsync,
                onTextDelta,
                ct);
        }

        foreach (var iteration in transportResponse.Iterations)
        {
            var costUsd = iteration.Usage is not null ? _usageLedger.Cost(iteration.Usage) : (decimal?)null;
            await _outboundLogRepository.AddAsync(
                new OutboundLogEntry
                {
                    Id = Guid.NewGuid(),
                    At = _clock.GetUtcNow(),
                    Job = LlmJob.Chat.ToString(),
                    Model = iteration.Usage?.Model ?? _model,
                    StablePrefix = redactedSystemPrompt,
                    Prompt = iteration.PromptSummary,
                    ResponseText = iteration.ResponseText,
                    InputTokens = iteration.Usage?.InputTokens,
                    OutputTokens = iteration.Usage?.OutputTokens,
                    CacheReadTokens = iteration.Usage?.CacheReadTokens,
                    CacheWriteTokens = iteration.Usage?.CacheWriteTokens,
                    CostUsd = costUsd,
                    IsFallback = transportResponse.IsOffline
                },
                ct);
        }

        var finalText = string.IsNullOrWhiteSpace(transportResponse.AssistantText)
            ? "I couldn't generate a response right now. Please try again."
            : transportResponse.AssistantText.Trim();

        await SaveAssistantReplyAsync(conversation, finalText, ct);

        return new ChatTurnResult(
            conversation.Id,
            finalText,
            Proposals: proposals,
            BudgetReached: false,
            IsOffline: transportResponse.IsOffline);
    }

    internal static IReadOnlyList<IBetaRunnableTool> BuildRunnableTools(
        Func<string, IReadOnlyDictionary<string, JsonElement>, CancellationToken, Task<string>> executeToolAsync)
    {
        var tools = new List<IBetaRunnableTool>(ChatToolBox.Specifications.Count);
        foreach (var spec in ChatToolBox.Specifications)
        {
            var toolName = spec.Name;
            var definition = new BetaTool
            {
                Name = spec.Name,
                Description = spec.Description,
                Strict = true,
                InputSchema = InputSchema.FromRawUnchecked(ClaudeRequestFactory.ParseSchema(spec.InputSchemaJson))
            };

            tools.Add(new BetaRunnableTool
            {
                Name = spec.Name,
                Definition = definition,
                Run = async (toolUse, token) =>
                {
                    var result = await executeToolAsync(toolName, toolUse.Input, token);
                    return result;
                }
            });
        }

        return tools;
    }

    internal static MessageCreateParams BuildCreateParams(
        string model,
        string redactedSystemPrompt,
        IReadOnlyList<ChatTransportMessage> redactedHistory)
    {
        var messages = new List<BetaMessageParam>(redactedHistory.Count);
        foreach (var msg in redactedHistory)
        {
            if (string.Equals(msg.Role, ChatMessage.AssistantRole, StringComparison.OrdinalIgnoreCase))
            {
                messages.Add(new BetaAssistantMessageParam { Content = msg.Text });
            }
            else
            {
                messages.Add(new BetaUserMessageParam { Content = msg.Text });
            }
        }

        // Opus 5.5 requires tool_choice = auto (forced tool choice is rejected) and effort Medium.
        return new MessageCreateParams
        {
            Model = model,
            MaxTokens = MaxTokens,
            Betas = [AnthropicBeta.ServerSideFallback2026_07_01],
            Fallbacks = new Default(),
            System = new List<BetaTextBlockParam>
            {
                new()
                {
                    Text = redactedSystemPrompt,
                    CacheControl = new BetaCacheControlEphemeral()
                }
            },
            Messages = messages,
            ToolChoice = new BetaToolChoiceAuto(),
            OutputConfig = new BetaOutputConfig
            {
                Effort = Effort.Medium
            }
        };
    }

    private async Task<ChatTransportResponse> RunAnthropicToolLoopAsync(
        string apiKey,
        string redactedSystemPrompt,
        IReadOnlyList<ChatTransportMessage> redactedHistory,
        Func<string, IReadOnlyDictionary<string, JsonElement>, CancellationToken, Task<string>> executeToolAsync,
        Action<string>? onTextDelta,
        CancellationToken ct)
    {
        var iterations = new List<ChatTransportIteration>();
        var finalBuilder = new StringBuilder();
        var latestUserPrompt = redactedHistory.LastOrDefault(m => m.Role == ChatMessage.UserRole)?.Text ?? string.Empty;

        try
        {
            var client = new AnthropicClient { ApiKey = apiKey }
                .WithOptions(options => options with { Timeout = ClaudeRequestFactory.TimeoutFor(LlmEffort.Medium) });
            try
            {
                var parameters = BuildCreateParams(_model, redactedSystemPrompt, redactedHistory);
                var runnableTools = BuildRunnableTools(executeToolAsync);
                var runner = client.Beta.Messages.ToolRunner(parameters, runnableTools, maxIterations: MaxToolIterations);

                var turnIndex = 0;
                if (onTextDelta is not null)
                {
                    await foreach (var turnStream in runner.Streaming(ct))
                    {
                        turnIndex++;
                        var turnText = new StringBuilder();
                        string? servedModel = null;
                        int inputTokens = 0;
                        int outputTokens = 0;
                        int cacheReadTokens = 0;
                        int cacheWriteTokens = 0;

                        await foreach (var streamEvent in turnStream.WithCancellation(ct))
                        {
                            if (streamEvent.TryPickStart(out var startEvent))
                            {
                                servedModel = startEvent.Message.Model.Raw();
                                inputTokens = ToInt(startEvent.Message.Usage.InputTokens);
                                cacheReadTokens = ToInt(startEvent.Message.Usage.CacheReadInputTokens ?? 0);
                                cacheWriteTokens = ToInt(startEvent.Message.Usage.CacheCreationInputTokens ?? 0);
                            }
                            else if (streamEvent.TryPickContentBlockDelta(out var blockDelta)
                                && blockDelta.Delta.TryPickText(out var textDelta)
                                && !string.IsNullOrEmpty(textDelta.Text))
                            {
                                turnText.Append(textDelta.Text);
                                onTextDelta(textDelta.Text);
                            }
                            else if (streamEvent.TryPickDelta(out var messageDelta))
                            {
                                outputTokens = ToInt(messageDelta.Usage.OutputTokens);
                            }
                        }

                        var turnString = turnText.ToString();
                        if (turnString.Length > 0)
                        {
                            if (finalBuilder.Length > 0)
                            {
                                finalBuilder.Append("\n\n");
                            }

                            finalBuilder.Append(turnString);
                        }

                        iterations.Add(new ChatTransportIteration(
                            PromptSummary: turnIndex == 1 ? latestUserPrompt : $"[tool continuation #{turnIndex}] {latestUserPrompt}",
                            ResponseText: turnString,
                            Usage: new LlmUsage(
                                servedModel ?? _model,
                                inputTokens,
                                outputTokens,
                                cacheReadTokens,
                                cacheWriteTokens)));
                    }
                }
                else
                {
                    await foreach (BetaMessage message in runner.WithCancellation(ct))
                    {
                        turnIndex++;
                        var turnString = string.Concat(message.Content
                            .Select(block => block.Value)
                            .OfType<BetaTextBlock>()
                            .Select(block => block.Text));

                        if (turnString.Length > 0)
                        {
                            if (finalBuilder.Length > 0)
                            {
                                finalBuilder.Append("\n\n");
                            }

                            finalBuilder.Append(turnString);
                        }

                        var usage = new LlmUsage(
                            message.Model.Raw(),
                            ToInt(message.Usage.InputTokens),
                            ToInt(message.Usage.OutputTokens),
                            ToInt(message.Usage.CacheReadInputTokens ?? 0),
                            ToInt(message.Usage.CacheCreationInputTokens ?? 0));

                        iterations.Add(new ChatTransportIteration(
                            PromptSummary: turnIndex == 1 ? latestUserPrompt : $"[tool continuation #{turnIndex}] {latestUserPrompt}",
                            ResponseText: turnString,
                            Usage: usage));
                    }
                }

                return new ChatTransportResponse(finalBuilder.ToString(), iterations, IsOffline: false);
            }
            finally
            {
                (client as IDisposable)?.Dispose();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (AnthropicException ex)
        {
            _logger.LogWarning(ex, "Chat request to Claude failed");
            var fallback = $"Couldn't reach Claude right now: {ex.Message}";
            onTextDelta?.Invoke(fallback);
            return new ChatTransportResponse(fallback, iterations, IsOffline: true);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Network error during chat request");
            const string fallback = "Couldn't reach Claude. Check your network connection.";
            onTextDelta?.Invoke(fallback);
            return new ChatTransportResponse(fallback, iterations, IsOffline: true);
        }
    }

    private async Task SaveAssistantReplyAsync(ChatConversation conversation, string replyText, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        await _chatRepository.AddMessageAsync(
            new ChatMessage
            {
                ConversationId = conversation.Id,
                Role = ChatMessage.AssistantRole,
                Text = replyText,
                CreatedAt = now
            },
            ct);

        await _chatRepository.UpdateConversationAsync(
            new ChatConversation
            {
                Id = conversation.Id,
                Title = conversation.Title,
                CreatedAt = conversation.CreatedAt,
                UpdatedAt = now
            },
            ct);
    }

    private string? ResolveApiKey()
    {
        var fromEnv = _environment(ClaudeLlmClient.ApiKeyEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            return fromEnv.Trim();
        }

        try
        {
            var stored = _secretStore.Get(SecretNames.AnthropicApiKey);
            return string.IsNullOrWhiteSpace(stored) ? null : stored.Trim();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't read the Anthropic API key from the secret store");
            return null;
        }
    }

    private static int ToInt(long value) => value > int.MaxValue ? int.MaxValue : (int)value;
}
