using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.CheckIns;
using Zoe.Application.Services.Reviews;
using Zoe.Domain.Enums;

namespace Zoe.Infrastructure.Services;

/// <summary>
/// Handles responses to the <c>review.period.ready</c> toast prompt by drafting the monthly or
/// quarterly review and opening the reflection window when the user chooses "Open review".
/// </summary>
public sealed class PeriodReviewReadyResponseHandler : IPromptResponseHandler
{
    private readonly IReflectionRepository _reflections;
    private readonly IReflectionWindowService _windowService;
    private readonly ILogger<PeriodReviewReadyResponseHandler> _logger;
    private readonly IPeriodReviewDraftService? _draftService;
    private readonly IPeriodReviewService? _periodReviewService;

    public PeriodReviewReadyResponseHandler(
        IReflectionRepository reflections,
        IReflectionWindowService windowService,
        ILogger<PeriodReviewReadyResponseHandler> logger,
        IPeriodReviewDraftService? draftService = null,
        IPeriodReviewService? periodReviewService = null)
    {
        _reflections = reflections ?? throw new ArgumentNullException(nameof(reflections));
        _windowService = windowService ?? throw new ArgumentNullException(nameof(windowService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _draftService = draftService;
        _periodReviewService = periodReviewService;
    }

    public string Kind => PeriodReviewPrompts.ReadyKind;

    public async Task HandleAsync(PromptResponse response, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(response);

        if (response.ButtonId != PeriodReviewPrompts.OpenButton)
        {
            return;
        }

        if (!PeriodReviewPrompts.TryParseReference(response.ReferenceId, out var periodKind, out var periodStart))
        {
            _logger.LogWarning(
                "Ignoring a review.period.ready answer with invalid reference {ReferenceId}",
                response.ReferenceId);
            return;
        }

        var reflectionKind = periodKind == PeriodKind.Quarterly
            ? ReflectionKind.Quarterly
            : ReflectionKind.Monthly;

        var existing = await _reflections.GetRangeAsync(periodStart, periodStart, reflectionKind, ct);
        if (existing.Count > 0)
        {
            _logger.LogInformation(
                "Ignoring a stale review.period.ready answer for {Kind} {PeriodStart}; review already exists",
                reflectionKind,
                CheckInPrompts.FormatDate(periodStart));
            return;
        }

        PeriodReviewDraft draft;
        if (_draftService is not null)
        {
            draft = await _draftService.DraftAsync(periodKind, periodStart, ct);
        }
        else if (_periodReviewService is not null)
        {
            var facts = await _periodReviewService.BuildFactsAsync(periodKind, periodStart, ct);
            draft = PeriodReviewFormatter.BuildFallbackDraft(facts);
        }
        else
        {
            _logger.LogWarning(
                "Cannot open period review for {Kind} {PeriodStart}: neither IPeriodReviewDraftService nor IPeriodReviewService is registered",
                periodKind,
                CheckInPrompts.FormatDate(periodStart));
            return;
        }

        var displayDraft = PeriodReviewFormatter.FormatForDisplay(draft);
        var reflectionDraft = new ReflectionDraft(
            Draft: displayDraft,
            Questions: draft.Questions,
            IsFallback: draft.IsFallback);

        var nextPeriodStart = periodKind == PeriodKind.Quarterly
            ? periodStart.AddMonths(3)
            : periodStart.AddMonths(1);

        Func<IReadOnlyList<(string Question, string Answer)>, CancellationToken, Task<IReadOnlyList<ProposedCommitment>>>? proposeCommitments =
            draft.OneChange is { } change && !string.IsNullOrWhiteSpace(change.Text)
                ? (_, _) => Task.FromResult<IReadOnlyList<ProposedCommitment>>(
                    [new ProposedCommitment(change.Text.Trim(), GoalId: null)])
                : null;

        var session = new ReflectionSession(
            Kind: reflectionKind,
            LocalDate: periodStart,
            Title: PeriodReviewPrompts.GetTitle(periodKind),
            Draft: reflectionDraft,
            ProposeCommitments: proposeCommitments,
            ProposedSource: CommitmentSource.Review,
            ProposedDate: nextPeriodStart);

        await _windowService.ShowAsync(session, ct);
    }
}
