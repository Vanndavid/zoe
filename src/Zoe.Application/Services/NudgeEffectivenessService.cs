using Zoe.Application.Interfaces;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services;

/// <summary>
/// Measures weekly nudge effectiveness (return to aligned active work within 10 minutes for at
/// least 3 minutes), records the one-time baseline on the first week with 5+ nudges, and adapts
/// <see cref="UserSettings.NudgeThresholdOffset"/> each Sunday.
/// </summary>
public sealed class NudgeEffectivenessService : INudgeEffectivenessService
{
    public static readonly TimeSpan ReturnWindow = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan MinimumAlignedSpanDuration = TimeSpan.FromMinutes(3);

    public const int BaselineMinimumNudges = 5;
    public const double LowReturnRateThreshold = 0.3;
    public const double HighReturnRateThreshold = 0.6;
    public const int LowRateOffsetStep = 10;
    public const int HighRateOffsetStep = 5;
    public const int MinOffset = UserSettingsEditor.MinNudgeThresholdOffset;
    public const int MaxOffset = UserSettingsEditor.MaxNudgeThresholdOffset;

    private readonly IEventStore _eventStore;
    private readonly ISpanService _spanService;
    private readonly ICommitmentRepository _commitmentRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly TimeProvider _clock;

    public NudgeEffectivenessService(
        IEventStore eventStore,
        ISpanService spanService,
        ICommitmentRepository commitmentRepository,
        ISettingsRepository settingsRepository,
        TimeProvider clock)
    {
        _eventStore = eventStore ?? throw new ArgumentNullException(nameof(eventStore));
        _spanService = spanService ?? throw new ArgumentNullException(nameof(spanService));
        _commitmentRepository = commitmentRepository ?? throw new ArgumentNullException(nameof(commitmentRepository));
        _settingsRepository = settingsRepository ?? throw new ArgumentNullException(nameof(settingsRepository));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public async Task<NudgeWeek> GetWeekAsync(DateOnly weekStart, CancellationToken ct = default)
    {
        var monday = LocalDay.WeekStart(weekStart);
        var sunday = monday.AddDays(6);
        var zone = _clock.LocalTimeZone;

        var from = LocalDay.Range(monday, zone).Start;
        var to = LocalDay.Range(sunday, zone).End;

        var interventionEvents = await _eventStore.GetByTypeAsync(
            EventType.InterventionTriggered,
            from,
            to,
            ct);

        var deliveredNudges = interventionEvents
            .Where(e =>
                e.Timestamp >= from
                && e.Timestamp < to
                && string.Equals(e.Payload.Get("delivered"), "true", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Timestamp)
            .ToList();

        // Include Monday after Sunday so nudges right before midnight Sunday can still match spans starting <= 10 min later.
        var spans = deliveredNudges.Count > 0
            ? await _spanService.GetSpansAsync(monday, sunday.AddDays(1), ct)
            : [];

        var qualifyingSpans = spans
            .Where(s => s.Kind == SpanKind.Active && s.Duration >= MinimumAlignedSpanDuration)
            .OrderBy(s => s.Start)
            .ToList();

        var commitmentGoalCache = new Dictionary<Guid, Guid?>();
        var returned = 0;

        foreach (var nudge in deliveredNudges)
        {
            Guid? commitmentGoalId = null;
            if (Guid.TryParse(nudge.Payload.Get("commitmentId"), out var commitmentId))
            {
                if (!commitmentGoalCache.TryGetValue(commitmentId, out commitmentGoalId))
                {
                    var commitment = await _commitmentRepository.GetByIdAsync(commitmentId, ct);
                    commitmentGoalId = commitment?.GoalId;
                    commitmentGoalCache[commitmentId] = commitmentGoalId;
                }
            }

            var nudgeTime = nudge.Timestamp;
            var windowEnd = nudgeTime + ReturnWindow;

            var matched = qualifyingSpans.Any(span =>
                span.Start >= nudgeTime
                && span.Start <= windowEnd
                && IsAlignedReturn(span, commitmentGoalId));

            if (matched)
            {
                returned++;
            }
        }

        var feedbackEvents = await _eventStore.GetByTypeAsync(
            EventType.NudgeFeedback,
            from,
            to,
            ct);

        var buttonPresses = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var ev in feedbackEvents)
        {
            if (ev.Timestamp < from || ev.Timestamp >= to)
            {
                continue;
            }

            var buttonId = ev.Payload.Get("buttonId");
            if (!string.IsNullOrWhiteSpace(buttonId))
            {
                buttonPresses[buttonId] = buttonPresses.GetValueOrDefault(buttonId) + 1;
            }
        }

        var correctionEvents = await _eventStore.GetByTypeAsync(
            EventType.ClassificationCorrected,
            from,
            to,
            ct);

        var thisIsWorkCorrections = correctionEvents.Count(ev =>
            ev.Timestamp >= from
            && ev.Timestamp < to
            && string.Equals(ev.Payload.Get("origin"), NudgeResponseHandler.CorrectionOrigin, StringComparison.OrdinalIgnoreCase));

        var nudgeCount = deliveredNudges.Count;
        var rate = nudgeCount > 0 ? (double)returned / nudgeCount : 0d;

        return new NudgeWeek(
            WeekStart: monday,
            Nudges: nudgeCount,
            Returned: returned,
            Rate: rate,
            ButtonPresses: buttonPresses,
            ThisIsWorkCorrections: thisIsWorkCorrections);
    }

    /// <summary>
    /// Records the one-time baseline if it has not been set yet and the week had at least
    /// <see cref="BaselineMinimumNudges"/> nudges.
    /// </summary>
    public async Task<UserSettings> EnsureBaselineAsync(NudgeWeek week, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(week);

        var current = await _settingsRepository.GetAsync(ct) ?? new UserSettings();
        if (current.NudgeBaselineRate.HasValue || week.Nudges < BaselineMinimumNudges)
        {
            return current;
        }

        var updated = UserSettingsEditor.Apply(
            current,
            new SettingsEdits
            {
                NudgeBaselineRate = week.Rate,
                NudgeBaselineWeek = week.WeekStart
            },
            _clock);

        await _settingsRepository.SaveAsync(updated, ct);
        return updated;
    }

    /// <summary>
    /// Evaluates the week, records the one-time baseline if eligible, and adapts
    /// <see cref="UserSettings.NudgeThresholdOffset"/> according to the weekly return rate.
    /// </summary>
    public async Task<UserSettings> ApplyWeeklyAdaptationAsync(DateOnly weekStart, CancellationToken ct = default)
    {
        var week = await GetWeekAsync(weekStart, ct);
        var current = await EnsureBaselineAsync(week, ct);

        if (week.Nudges == 0)
        {
            return current;
        }

        var nextOffset = ComputeNextOffset(current.NudgeThresholdOffset, week.Rate);
        if (nextOffset == current.NudgeThresholdOffset)
        {
            return current;
        }

        var updated = UserSettingsEditor.Apply(
            current,
            new SettingsEdits
            {
                NudgeThresholdOffset = nextOffset
            },
            _clock);

        await _settingsRepository.SaveAsync(updated, ct);
        return updated;
    }

    public static int ComputeNextOffset(int currentOffset, double returnRate)
    {
        var clamped = Math.Clamp(currentOffset, MinOffset, MaxOffset);

        if (returnRate < LowReturnRateThreshold)
        {
            return Math.Min(MaxOffset, clamped + LowRateOffsetStep);
        }

        if (returnRate > HighReturnRateThreshold)
        {
            return Math.Max(MinOffset, clamped - HighRateOffsetStep);
        }

        return clamped;
    }

    private static bool IsAlignedReturn(ActivitySpan span, Guid? commitmentGoalId)
    {
        if (ActivityCategories.IsAligned(ActivityCategories.Of(span)))
        {
            return true;
        }

        return commitmentGoalId.HasValue && span.GoalId == commitmentGoalId.Value;
    }
}
