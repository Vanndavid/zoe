using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.CheckIns;
using Zoe.Application.Services.Reflections;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Infrastructure.Services;

/// <summary>
/// Handles responses to the <c>reflection.ready</c> toast prompt by drafting the evening reflection
/// and opening the reflection window when the user chooses "Reflect now".
/// </summary>
public sealed class ReflectionReadyResponseHandler : IPromptResponseHandler
{
    private readonly IReflectionRepository _reflections;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IReflectionWindowService _windowService;
    private readonly ILogger<ReflectionReadyResponseHandler> _logger;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly IEveningReflectionService? _eveningReflectionService;

    public ReflectionReadyResponseHandler(
        IReflectionRepository reflections,
        ISettingsRepository settingsRepository,
        IReflectionWindowService windowService,
        ILogger<ReflectionReadyResponseHandler> logger,
        IServiceScopeFactory? scopeFactory = null,
        IEveningReflectionService? eveningReflectionService = null)
    {
        _reflections = reflections ?? throw new ArgumentNullException(nameof(reflections));
        _settingsRepository = settingsRepository ?? throw new ArgumentNullException(nameof(settingsRepository));
        _windowService = windowService ?? throw new ArgumentNullException(nameof(windowService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _scopeFactory = scopeFactory;
        _eveningReflectionService = eveningReflectionService;
    }

    public string Kind => ReflectionPrompts.ReadyKind;

    public async Task HandleAsync(PromptResponse response, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(response);

        if (response.ButtonId != ReflectionPrompts.OpenButton)
        {
            return;
        }

        if (!CheckInPrompts.TryParseDate(response.ReferenceId, out var date))
        {
            _logger.LogWarning(
                "Ignoring a reflection.ready answer with invalid date reference {ReferenceId}",
                response.ReferenceId);
            return;
        }

        var existing = await _reflections.GetRangeAsync(date, date, ReflectionKind.Evening, ct);
        if (existing.Count > 0)
        {
            _logger.LogInformation(
                "Ignoring a stale reflection.ready answer for {Date}; an evening reflection already exists",
                response.ReferenceId);
            return;
        }

        if (_eveningReflectionService is null)
        {
            _logger.LogWarning(
                "Cannot open evening reflection for {Date}: IEveningReflectionService is not registered",
                response.ReferenceId);
            return;
        }

        var draft = await _eveningReflectionService.DraftAsync(date, ct);
        var settings = await _settingsRepository.GetAsync(ct) ?? new UserSettings();
        var proposedDate = CheckInSchedule.NextCheckInDay(settings, date);

        Func<IReadOnlyList<(string Question, string Answer)>, CancellationToken, Task<IReadOnlyList<ProposedCommitment>>> proposeCommitments =
            _scopeFactory is not null
                ? async (answers, token) =>
                {
                    await using var scope = _scopeFactory.CreateAsyncScope();
                    var service = scope.ServiceProvider.GetService<IEveningReflectionService>();
                    if (service is null)
                    {
                        return [];
                    }

                    return await service.ExtractCommitmentsAsync(date, answers, token);
                }
                : (answers, token) => _eveningReflectionService.ExtractCommitmentsAsync(date, answers, token);

        var session = new ReflectionSession(
            Kind: ReflectionKind.Evening,
            LocalDate: date,
            Title: ReflectionPrompts.ReadyTitle,
            Draft: draft,
            ProposeCommitments: proposeCommitments,
            ProposedSource: CommitmentSource.Reflection,
            ProposedDate: proposedDate);

        await _windowService.ShowAsync(session, ct);
    }
}
