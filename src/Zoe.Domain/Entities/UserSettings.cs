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

    public int MaxInterventionsPerHour { get; init; } = 3;

    public TimeOnly? QuietHoursStart { get; init; }

    public TimeOnly? QuietHoursEnd { get; init; }

    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
}
