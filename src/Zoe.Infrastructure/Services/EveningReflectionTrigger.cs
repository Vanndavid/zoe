using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.CheckIns;
using Zoe.Application.Services.Reflections;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Infrastructure.Services;

/// <summary>
/// Offers the evening reflection prompt once per day after the evening check-in finishes:
/// either when today's last open commitment is resolved (not via silent NoAnswer) or when
/// the user answers <c>checkin.evening.none</c> for today.
/// </summary>
public sealed class EveningReflectionTrigger : IEventHandler
{
    private readonly ICommitmentRepository _commitments;
    private readonly IReflectionRepository _reflections;
    private readonly IEventStore _eventStore;
    private readonly IPromptService _promptService;
    private readonly TimeProvider _clock;
    private readonly ILogger<EveningReflectionTrigger> _logger;

    public EveningReflectionTrigger(
        ICommitmentRepository commitments,
        IReflectionRepository reflections,
        IEventStore eventStore,
        IPromptService promptService,
        TimeProvider clock,
        ILogger<EveningReflectionTrigger> logger)
    {
        _commitments = commitments ?? throw new ArgumentNullException(nameof(commitments));
        _reflections = reflections ?? throw new ArgumentNullException(nameof(reflections));
        _eventStore = eventStore ?? throw new ArgumentNullException(nameof(eventStore));
        _promptService = promptService ?? throw new ArgumentNullException(nameof(promptService));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task HandleAsync(ActivityEvent activityEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(activityEvent);

        if (activityEvent.Type == EventType.CommitmentResolved)
        {
            if (string.Equals(
                    activityEvent.Payload.Get("status"),
                    nameof(CommitmentStatus.NoAnswer),
                    StringComparison.OrdinalIgnoreCase))
            {
                return Task.CompletedTask;
            }

            return HandleCommitmentResolvedAsync(activityEvent, cancellationToken);
        }

        if (activityEvent.Type == EventType.PromptAnswered &&
            string.Equals(activityEvent.Payload.Get("kind"), CheckInPrompts.EveningNoneKind, StringComparison.Ordinal))
        {
            return HandleEveningNoneAnsweredAsync(activityEvent, cancellationToken);
        }

        return Task.CompletedTask;
    }

    private async Task HandleCommitmentResolvedAsync(ActivityEvent activityEvent, CancellationToken ct)
    {
        try
        {
            if (!Guid.TryParse(activityEvent.Payload.Get("commitmentId"), out var commitmentId))
            {
                return;
            }

            var today = LocalDay.Today(_clock);
            var commitment = await _commitments.GetByIdAsync(commitmentId, ct);
            if (commitment is null ||
                commitment.LocalDate != today ||
                commitment.Status == CommitmentStatus.NoAnswer)
            {
                return;
            }

            var todaysCommitments = await _commitments.GetForDateAsync(today, ct);
            if (todaysCommitments.Count == 0 ||
                todaysCommitments.Any(item => item.Status == CommitmentStatus.Open) ||
                todaysCommitments.All(item => item.Status == CommitmentStatus.NoAnswer))
            {
                return;
            }

            await OfferReflectionIfEligibleAsync(today, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to evaluate evening reflection trigger after commitment resolution");
        }
    }

    private async Task HandleEveningNoneAnsweredAsync(ActivityEvent activityEvent, CancellationToken ct)
    {
        try
        {
            var today = LocalDay.Today(_clock);
            if (!CheckInPrompts.TryParseDate(activityEvent.Payload.Get("referenceId"), out var date) ||
                date != today)
            {
                return;
            }

            var todaysCommitments = await _commitments.GetForDateAsync(today, ct);
            if (todaysCommitments.Any(item => item.Status == CommitmentStatus.Open))
            {
                return;
            }

            await OfferReflectionIfEligibleAsync(today, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to evaluate evening reflection trigger after evening check-in answer");
        }
    }

    private async Task OfferReflectionIfEligibleAsync(DateOnly today, CancellationToken ct)
    {
        var existingReflections = await _reflections.GetRangeAsync(today, today, ReflectionKind.Evening, ct);
        if (existingReflections.Count > 0)
        {
            return;
        }

        var todayText = CheckInPrompts.FormatDate(today);
        var (dayStart, dayEnd) = LocalDay.Range(today, _clock.LocalTimeZone);
        var shownToday = await _eventStore.GetByTypeAsync(EventType.PromptShown, dayStart, dayEnd, ct);

        if (shownToday.Any(shown =>
                string.Equals(shown.Payload.Get("kind"), ReflectionPrompts.ReadyKind, StringComparison.Ordinal) &&
                string.Equals(shown.Payload.Get("referenceId"), todayText, StringComparison.Ordinal)))
        {
            return;
        }

        await _promptService.ShowAsync(ReflectionPrompts.BuildReadyPrompt(today), ct);
    }
}
