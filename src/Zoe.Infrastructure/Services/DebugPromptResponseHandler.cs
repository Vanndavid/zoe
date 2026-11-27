using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;

namespace Zoe.Infrastructure.Services;

public sealed class DebugPromptResponseHandler : IPromptResponseHandler
{
    public const string PromptKind = "debug.test";

    private readonly ILogger<DebugPromptResponseHandler> _logger;

    public DebugPromptResponseHandler(ILogger<DebugPromptResponseHandler> logger)
    {
        _logger = logger;
    }

    public string Kind => PromptKind;

    public Task HandleAsync(PromptResponse response, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(response);

        _logger.LogInformation(
            "Debug prompt response received: kind={Kind}, ref={ReferenceId}, button={ButtonId}, text={Text}, answeredAt={AnsweredAt:O}",
            response.Kind,
            response.ReferenceId,
            response.ButtonId ?? "(body)",
            response.Text ?? "(none)",
            response.AnsweredAt);

        return Task.CompletedTask;
    }
}
