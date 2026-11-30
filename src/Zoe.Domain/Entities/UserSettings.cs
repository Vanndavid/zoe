using Zoe.Domain.Enums;

namespace Zoe.Domain.Entities;

public sealed class UserSettings
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public bool MonitoringEnabled { get; init; } = true;

    public bool AutoStartWithWindows { get; init; } = true;

    public TimeOnly WorkDayStart { get; init; } = new(9, 0);

    public TimeOnly WorkDayEnd { get; init; } = new(17, 0);

    public string LifeProfile { get; init; } = string.Empty;

    public int InterventionCooldownMinutes { get; init; } = 15;

    public bool CheckInsEnabled { get; init; } = true;

    public TimeOnly MorningCheckInTime { get; init; } = new(9, 0);

    public TimeOnly EveningCheckInTime { get; init; } = new(18, 0);

    public CheckInDays CheckInDays { get; init; } = CheckInDays.Weekdays;

    public bool WeeklyReviewEnabled { get; init; } = true;

    public DayOfWeek WeeklyReviewDay { get; init; } = DayOfWeek.Sunday;

    public TimeOnly WeeklyReviewTime { get; init; } = new(17, 0);

    public bool MonthlyReviewEnabled { get; init; } = true;

    public bool QuarterlyReviewEnabled { get; init; } = true;

    public int MaxInterventionsPerHour { get; init; } = 3;

    public TimeOnly? QuietHoursStart { get; init; }

    public TimeOnly? QuietHoursEnd { get; init; }

    // Raw window and idle events older than this are compacted into stored spans. 0 keeps them forever.
    public int RawEventRetentionDays { get; init; } = 180;

    // The last local day whose raw events have been compacted; spans for it can't be rebuilt.
    public DateOnly? CompactedThrough { get; init; }

    public DateTimeOffset? LastVacuumAt { get; init; }

    public decimal MonthlyBudgetUsd { get; init; } = 15m;

    public CoachTone CoachTone { get; init; } = CoachTone.Straight;

    public double? NudgeBaselineRate { get; init; }

    public DateOnly? NudgeBaselineWeek { get; init; }

    public int NudgeThresholdOffset { get; init; }

    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
}
