using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.ActivityRules;
using Zoe.Application.Services.CheckIns;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;

namespace Zoe.Application.Services;

/// <summary>
/// Handles one-click answers on nudge prompts (<c>nudge</c>): records <see cref="EventType.NudgeFeedback"/>
/// for every answer, teaches the classifier on "This is work", renegotiates today's commitment on
/// "Move it to tomorrow", and publishes a one-hour <see cref="EventType.NudgeSnoozed"/> on "Snooze 1h".
/// </summary>
public sealed class NudgeResponseHandler : IPromptResponseHandler
{
    public const string CorrectionOrigin = "nudge";
    public static readonly TimeSpan SnoozeDuration = TimeSpan.FromHours(1);

    private const string EventSource = "NudgeResponseHandler";

    private readonly IEventStore _eventStore;
    private readonly IEventBus _eventBus;
    private readonly ISpanService _spanService;
    private readonly IClassificationCorrectionService _correctionService;
    private readonly ICommitmentRepository _commitments;
    private readonly ICommitmentService _commitmentService;
    private readonly ISettingsRepository _settingsRepository;
    private readonly TimeProvider _clock;
    private readonly ILogger<NudgeResponseHandler> _logger;

    public NudgeResponseHandler(
        IEventStore eventStore,
        IEventBus eventBus,
        ISpanService spanService,
        IClassificationCorrectionService correctionService,
        ICommitmentRepository commitments,
        ICommitmentService commitmentService,
        ISettingsRepository settingsRepository,
        TimeProvider clock,
        ILogger<NudgeResponseHandler> logger)
    {
        _eventStore = eventStore ?? throw new ArgumentNullException(nameof(eventStore));
        _eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
        _spanService = spanService ?? throw new ArgumentNullException(nameof(spanService));
        _correctionService = correctionService ?? throw new ArgumentNullException(nameof(correctionService));
        _commitments = commitments ?? throw new ArgumentNullException(nameof(commitments));
        _commitmentService = commitmentService ?? throw new ArgumentNullException(nameof(commitmentService));
        _settingsRepository = settingsRepository ?? throw new ArgumentNullException(nameof(settingsRepository));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string Kind => NudgePrompts.Kind;

    public async Task HandleAsync(PromptResponse response, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(response);

        if (response.ButtonId is not (
            NudgePrompts.BackButton or
            NudgePrompts.ThisIsWorkButton or
            NudgePrompts.MoveItButton or
            NudgePrompts.SnoozeButton))
        {
            return;
        }

        if (!Guid.TryParse(response.ReferenceId, out var interventionId))
        {
            _logger.LogWarning("Ignoring a nudge answer with reference {ReferenceId}", response.ReferenceId);
            return;
        }

        var now = _clock.GetUtcNow();

        await _eventBus.PublishAsync(
            ActivityEvent.Create(
                EventType.NudgeFeedback,
                EventSource,
                EventPayload.FromDictionary(new Dictionary<string, string>
                {
                    ["interventionId"] = interventionId.ToString(),
                    ["buttonId"] = response.ButtonId
                }),
                timestamp: now),
            ct);

        switch (response.ButtonId)
        {
            case NudgePrompts.BackButton:
                return;

            case NudgePrompts.ThisIsWorkButton:
                await HandleThisIsWorkAsync(interventionId, ct);
                return;

            case NudgePrompts.MoveItButton:
                await HandleMoveItAsync(interventionId, ct);
                return;

            case NudgePrompts.SnoozeButton:
                await HandleSnoozeAsync(now, ct);
                return;
        }
    }

    private async Task HandleThisIsWorkAsync(Guid interventionId, CancellationToken ct)
    {
        var interventionEvent = await FindInterventionEventAsync(interventionId, ct);
        if (interventionEvent is null)
        {
            _logger.LogInformation(
                "Ignoring 'thisiswork' action for unknown intervention {InterventionId}",
                interventionId);
            return;
        }

        var nudgeTime = interventionEvent.Timestamp;
        var localDate = LocalDay.Of(nudgeTime, _clock.LocalTimeZone);
        var spans = await _spanService.GetSpansAsync(localDate, ct);
        var span = FindCoveringActiveSpan(spans, nudgeTime);
        if (span is null)
        {
            _logger.LogInformation(
                "No active span found covering intervention {InterventionId} at {NudgeTime}",
                interventionId,
                nudgeTime);
            return;
        }

        Guid? goalId = null;
        if (TryGetCommitmentId(interventionEvent, out var commitmentId))
        {
            var commitment = await _commitments.GetByIdAsync(commitmentId, ct);
            goalId = commitment?.GoalId;
        }

        var isBrowser = TitleFragmentSuggester.IsBrowser(span.Application);
        var suggestedFragment = isBrowser
            ? TitleFragmentSuggester.Suggest(span.Application, span.WindowTitle)
            : string.Empty;

        var useTitleContains =
            isBrowser &&
            !string.IsNullOrWhiteSpace(suggestedFragment) &&
            suggestedFragment.Length <= ClassificationCorrectionService.MaxTitleFragmentLength &&
            ActivityClassifier.IsValidTitlePattern(suggestedFragment, out _);

        var scope = useTitleContains ? CorrectionScope.TitleContains : CorrectionScope.App;
        var titleFragment = useTitleContains ? suggestedFragment : null;

        await _correctionService.CorrectAsync(
            span,
            ActivityCategory.Work,
            goalId,
            scope,
            titleFragment,
            origin: CorrectionOrigin,
            ct);
    }

    private async Task HandleMoveItAsync(Guid interventionId, CancellationToken ct)
    {
        var interventionEvent = await FindInterventionEventAsync(interventionId, ct);
        if (interventionEvent is null || !TryGetCommitmentId(interventionEvent, out var commitmentId))
        {
            _logger.LogInformation(
                "Ignoring 'moveit' action for intervention {InterventionId}: no linked commitment found",
                interventionId);
            return;
        }

        var commitment = await _commitments.GetByIdAsync(commitmentId, ct);
        if (commitment is null || commitment.Status != CommitmentStatus.Open)
        {
            _logger.LogInformation(
                "Ignoring stale 'moveit' answer for commitment {CommitmentId}",
                commitmentId);
            return;
        }

        var settings = await _settingsRepository.GetAsync(ct) ?? new UserSettings();
        var nextDay = CheckInSchedule.NextCheckInDay(settings, commitment.LocalDate);
        var dueAt = CheckInSchedule.ScheduledAt(settings, CheckInKind.Evening, nextDay, _clock.LocalTimeZone);

        try
        {
            await _commitmentService.RenegotiateAsync(commitment.Id, nextDay, dueAt, ct: ct);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogInformation(
                "Ignoring stale 'moveit' answer for commitment {CommitmentId}: {Reason}",
                commitmentId,
                ex.Message);
        }
    }

    private Task HandleSnoozeAsync(DateTimeOffset now, CancellationToken ct)
    {
        var until = now + SnoozeDuration;
        return _eventBus.PublishAsync(
            ActivityEvent.Create(
                EventType.NudgeSnoozed,
                EventSource,
                EventPayload.FromDictionary(new Dictionary<string, string>
                {
                    ["until"] = until.ToString("O")
                }),
                timestamp: now),
            ct);
    }

    private async Task<ActivityEvent?> FindInterventionEventAsync(Guid interventionId, CancellationToken ct)
    {
        var idText = interventionId.ToString();
        var events = await _eventStore.GetByTypeAsync(EventType.InterventionTriggered, cancellationToken: ct);
        return events.LastOrDefault(e =>
            string.Equals(e.Payload.Get("interventionId"), idText, StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryGetCommitmentId(ActivityEvent interventionEvent, out Guid commitmentId) =>
        Guid.TryParse(interventionEvent.Payload.Get("commitmentId"), out commitmentId);

    private static ActivitySpan? FindCoveringActiveSpan(
        IReadOnlyList<ActivitySpan> spans,
        DateTimeOffset nudgeTime)
    {
        ActivitySpan? boundaryMatch = null;
        foreach (var span in spans)
        {
            if (span.Kind != SpanKind.Active || string.IsNullOrWhiteSpace(span.Application))
            {
                continue;
            }

            if (span.Start <= nudgeTime && nudgeTime < span.End)
            {
                return span;
            }

            if (span.Start <= nudgeTime && nudgeTime <= span.End)
            {
                boundaryMatch = span;
            }
        }

        return boundaryMatch;
    }
}
