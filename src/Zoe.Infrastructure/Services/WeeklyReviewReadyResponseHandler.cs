using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.CheckIns;
using Zoe.Application.Services.Reviews;
using Zoe.Application.Time;
using Zoe.Domain.Enums;

namespace Zoe.Infrastructure.Services;

/// <summary>
/// Handles responses to the <c>review.weekly.ready</c> toast prompt by drafting the weekly review
/// and opening the reflection window when the user chooses "Open review".
/// </summary>
public sealed class WeeklyReviewReadyResponseHandler : IPromptResponseHandler
{
    private readonly IReflectionRepository _reflections;
    private readonly IReflectionWindowService _windowService;
    private readonly ILogger<WeeklyReviewReadyResponseHandler> _logger;
    private readonly IWeeklyReviewDraftService? _draftService;
    private readonly IWeeklyReviewService? _reviewService;
    private readonly IGoalRepository? _goalRepository;
    private readonly IGoalStrugglingDetector? _strugglingDetector;

    public WeeklyReviewReadyResponseHandler(
        IReflectionRepository reflections,
        IReflectionWindowService windowService,
        ILogger<WeeklyReviewReadyResponseHandler> logger,
        IWeeklyReviewDraftService? draftService = null,
        IWeeklyReviewService? reviewService = null,
        IGoalRepository? goalRepository = null,
        IGoalStrugglingDetector? strugglingDetector = null)
    {
        _reflections = reflections ?? throw new ArgumentNullException(nameof(reflections));
        _windowService = windowService ?? throw new ArgumentNullException(nameof(windowService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _draftService = draftService;
        _reviewService = reviewService;
        _goalRepository = goalRepository;
        _strugglingDetector = strugglingDetector;
    }

    public string Kind => WeeklyReviewPrompts.ReadyKind;

    public async Task HandleAsync(PromptResponse response, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(response);

        if (response.ButtonId != WeeklyReviewPrompts.OpenButton)
        {
            return;
        }

        if (!CheckInPrompts.TryParseDate(response.ReferenceId, out var parsedDate))
        {
            _logger.LogWarning(
                "Ignoring a review.weekly.ready answer with invalid date reference {ReferenceId}",
                response.ReferenceId);
            return;
        }

        var weekStart = LocalDay.WeekStart(parsedDate);
        var existing = await _reflections.GetRangeAsync(weekStart, weekStart, ReflectionKind.Weekly, ct);
        if (existing.Count > 0)
        {
            _logger.LogInformation(
                "Ignoring a stale review.weekly.ready answer for week {WeekStart}; a weekly review already exists",
                CheckInPrompts.FormatDate(weekStart));
            return;
        }

        WeeklyReviewDraft draft;
        if (_draftService is not null)
        {
            draft = await _draftService.DraftAsync(weekStart, ct);
        }
        else if (_reviewService is not null)
        {
            var facts = await _reviewService.BuildFactsAsync(weekStart, ct);
            IReadOnlyDictionary<Guid, string>? goalNamesById = null;
            if (_goalRepository is not null)
            {
                var goals = await _goalRepository.GetAllAsync(ct);
                goalNamesById = goals.ToDictionary(goal => goal.Id, goal => goal.Name);
            }

            draft = WeeklyReviewFormatter.BuildFallbackDraft(facts, goalNamesById);
        }
        else
        {
            _logger.LogWarning(
                "Cannot open weekly review for week {WeekStart}: neither IWeeklyReviewDraftService nor IWeeklyReviewService is registered",
                CheckInPrompts.FormatDate(weekStart));
            return;
        }

        var displayDraft = WeeklyReviewFormatter.FormatForDisplay(draft);
        var reflectionDraft = new ReflectionDraft(
            Draft: displayDraft,
            Questions: draft.Questions,
            IsFallback: draft.IsFallback);

        Func<IReadOnlyList<(string Question, string Answer)>, CancellationToken, Task<IReadOnlyList<ProposedCommitment>>>? proposeCommitments =
            draft.OneChange is { } change && !string.IsNullOrWhiteSpace(change.Text)
                ? (_, _) => Task.FromResult<IReadOnlyList<ProposedCommitment>>(
                    [new ProposedCommitment(change.Text.Trim(), GoalId: null)])
                : null;

        IReadOnlyList<GoalStruggle> flaggedGoals = [];
        if (_strugglingDetector is not null)
        {
            flaggedGoals = await _strugglingDetector.DetectAsync(weekStart, ct);
        }

        var session = new ReflectionSession(
            Kind: ReflectionKind.Weekly,
            LocalDate: weekStart,
            Title: WeeklyReviewPrompts.ReadyTitle,
            Draft: reflectionDraft,
            ProposeCommitments: proposeCommitments,
            ProposedSource: CommitmentSource.Review,
            ProposedDate: weekStart.AddDays(7))
        {
            FlaggedGoals = flaggedGoals
        };

        await _windowService.ShowAsync(session, ct);
    }
}
