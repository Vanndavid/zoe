using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.AI.Prompts;

public sealed class CoachingContextBuilder : ICoachingContextBuilder
{
    private const int TopActivityLimit = 10;

    private readonly IGoalRepository _goalRepository;
    private readonly IGoalProgressService _goalProgressService;
    private readonly ISpanService _spanService;
    private readonly ICommitmentRepository _commitmentRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IPrivacyFilter _privacyFilter;

    public CoachingContextBuilder(
        IGoalRepository goalRepository,
        IGoalProgressService goalProgressService,
        ISpanService spanService,
        ICommitmentRepository commitmentRepository,
        ISettingsRepository settingsRepository,
        IPrivacyFilter? privacyFilter = null)
    {
        _goalRepository = goalRepository ?? throw new ArgumentNullException(nameof(goalRepository));
        _goalProgressService = goalProgressService ?? throw new ArgumentNullException(nameof(goalProgressService));
        _spanService = spanService ?? throw new ArgumentNullException(nameof(spanService));
        _commitmentRepository = commitmentRepository ?? throw new ArgumentNullException(nameof(commitmentRepository));
        _settingsRepository = settingsRepository ?? throw new ArgumentNullException(nameof(settingsRepository));
        _privacyFilter = privacyFilter ?? PrivacyFilter.CreateDefault();
    }

    public async Task<CoachingContext> ForDayAsync(DateOnly date, CancellationToken ct = default)
    {
        var goals = await _goalRepository.GetAllAsync(ct);
        var dayProgress = await _goalProgressService.GetDayAsync(date, ct);
        var weekProgress = await _goalProgressService.GetWeekAsync(date, ct);
        var spans = await _spanService.GetSpansAsync(date, ct);
        var commitments = await _commitmentRepository.GetForDateAsync(date, ct);
        var settings = await _settingsRepository.GetAsync(ct) ?? new UserSettings();

        return new CoachingContext(
            From: date,
            To: date,
            Goals: BuildGoalSummaries(goals, weekProgress),
            Categories: dayProgress.Categories,
            TopActivities: BuildTopActivities(spans),
            Commitments: OrderCommitments(commitments),
            LifeProfile: settings.LifeProfile);
    }

    public async Task<CoachingContext> ForWeekAsync(DateOnly weekStart, CancellationToken ct = default)
    {
        var weekEnd = weekStart.AddDays(6);

        var goals = await _goalRepository.GetAllAsync(ct);
        var weekProgress = await _goalProgressService.GetWeekAsync(weekStart, ct);
        var spans = await _spanService.GetSpansAsync(weekStart, weekEnd, ct);
        var commitments = await _commitmentRepository.GetRangeAsync(weekStart, weekEnd, ct);
        var settings = await _settingsRepository.GetAsync(ct) ?? new UserSettings();

        return new CoachingContext(
            From: weekStart,
            To: weekEnd,
            Goals: BuildGoalSummaries(goals, weekProgress),
            Categories: weekProgress.Categories,
            TopActivities: BuildTopActivities(spans),
            Commitments: OrderCommitments(commitments),
            LifeProfile: settings.LifeProfile);
    }

    private static IReadOnlyList<GoalSummary> BuildGoalSummaries(
        IReadOnlyList<Goal> goals,
        WeekProgress weekProgress)
    {
        var hoursByGoalId = weekProgress.Goals.ToDictionary(
            progress => progress.GoalId,
            progress => progress.Time.TotalHours);

        return goals
            .Where(goal => goal.IsActive)
            .OrderBy(goal => goal.Priority)
            .ThenBy(goal => goal.CreatedAt)
            .ThenBy(goal => goal.Id)
            .Select(goal => new GoalSummary(
                Name: goal.Name,
                Why: goal.Why,
                Horizon: goal.Horizon,
                WeeklyHoursTarget: goal.WeeklyHoursTarget,
                HoursThisWeek: hoursByGoalId.GetValueOrDefault(goal.Id)))
            .ToList();
    }

    private IReadOnlyList<(string Activity, TimeSpan Time)> BuildTopActivities(IReadOnlyList<ActivitySpan> spans)
    {
        var totals = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);

        foreach (var span in spans)
        {
            if (span.Kind != SpanKind.Active || span.Duration <= TimeSpan.Zero)
            {
                continue;
            }

            var described = _privacyFilter.Describe(span.Application ?? string.Empty, span.WindowTitle);
            var label = string.IsNullOrWhiteSpace(described) ? "Unknown" : described;
            totals[label] = totals.GetValueOrDefault(label) + span.Duration;
        }

        return totals
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Take(TopActivityLimit)
            .Select(pair => (pair.Key, pair.Value))
            .ToList();
    }

    private static IReadOnlyList<Commitment> OrderCommitments(IReadOnlyList<Commitment> commitments) =>
        commitments
            .OrderBy(commitment => commitment.LocalDate)
            .ThenBy(commitment => commitment.CreatedAt)
            .ThenBy(commitment => commitment.Id)
            .ToList();
}
