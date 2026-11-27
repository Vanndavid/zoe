using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;

namespace Zoe.Infrastructure.Services;

/// <summary>
/// Default prompt presenter for console hosts and tests. The WPF app replaces it with Windows toasts.
/// </summary>
public sealed class ConsolePromptService : IPromptService
{
    private readonly IEventBus _eventBus;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ConsolePromptService> _logger;

    public ConsolePromptService(
        IEventBus eventBus,
        TimeProvider timeProvider,
        ILogger<ConsolePromptService> logger)
    {
        _eventBus = eventBus;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task ShowAsync(PromptRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var buttons = request.Buttons.Count > 0
            ? string.Join(", ", request.Buttons.Select(button => $"{button.Id}:{button.Label}"))
            : "(none)";

        _logger.LogInformation(
            "Prompt [{Kind}] ({ReferenceId}): {Title} | Buttons: {Buttons}",
            request.Kind,
            request.ReferenceId,
            request.Title,
            buttons);

        await _eventBus.PublishAsync(
            ActivityEvent.Create(
                EventType.PromptShown,
                "ConsolePromptService",
                EventPayload.FromDictionary(new Dictionary<string, string>
                {
                    ["kind"] = request.Kind,
                    ["referenceId"] = request.ReferenceId
                }),
                timestamp: _timeProvider.GetUtcNow()),
            ct);
    }
}
