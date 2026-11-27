using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;

namespace Zoe.Infrastructure.Services;

public sealed class PromptDispatcher : IPromptDispatcher
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IEventBus _eventBus;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<PromptDispatcher> _logger;

    public PromptDispatcher(
        IServiceScopeFactory scopeFactory,
        IEventBus eventBus,
        TimeProvider timeProvider,
        ILogger<PromptDispatcher> logger)
    {
        _scopeFactory = scopeFactory;
        _eventBus = eventBus;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task DispatchAsync(PromptResponse response, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(response);

        var hasText = !string.IsNullOrWhiteSpace(response.Text);
        await _eventBus.PublishAsync(
            ActivityEvent.Create(
                EventType.PromptAnswered,
                "PromptDispatcher",
                EventPayload.FromDictionary(new Dictionary<string, string>
                {
                    ["kind"] = response.Kind,
                    ["referenceId"] = response.ReferenceId,
                    ["buttonId"] = response.ButtonId ?? string.Empty,
                    ["hasText"] = hasText ? "true" : "false"
                }),
                timestamp: _timeProvider.GetUtcNow()),
            ct);

        await using var scope = _scopeFactory.CreateAsyncScope();
        var matchingHandlers = scope.ServiceProvider
            .GetServices<IPromptResponseHandler>()
            .Where(handler => string.Equals(handler.Kind, response.Kind, StringComparison.Ordinal))
            .ToList();

        if (matchingHandlers.Count == 0)
        {
            _logger.LogWarning(
                "No prompt response handler registered for kind {Kind} (reference {ReferenceId})",
                response.Kind,
                response.ReferenceId);
            return;
        }

        foreach (var handler in matchingHandlers)
        {
            try
            {
                await handler.HandleAsync(response, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Prompt response handler {Handler} failed for kind {Kind} (reference {ReferenceId})",
                    handler.GetType().Name,
                    response.Kind,
                    response.ReferenceId);
            }
        }
    }
}
