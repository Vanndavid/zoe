using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services.CheckIns;

public static class CheckInSchedule
{
    public const int MaxCommitmentsPerDay = 3;

    private static readonly TimeOnly MorningDefaultDeadline = new(12, 0);
    private static readonly TimeOnly EveningDefaultDeadline = new(23, 0);
    private static readonly TimeSpan LateScheduleGracePeriod = TimeSpan.FromHours(3);

    public static bool CanAddCommitment(int currentCount) => currentCount < MaxCommitmentsPerDay;

    public static bool IsCheckInDay(UserSettings settings, DateOnly date)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var flag = date.DayOfWeek switch
        {
            DayOfWeek.Monday => CheckInDays.Monday,
            DayOfWeek.Tuesday => CheckInDays.Tuesday,
            DayOfWeek.Wednesday => CheckInDays.Wednesday,
            DayOfWeek.Thursday => CheckInDays.Thursday,
            DayOfWeek.Friday => CheckInDays.Friday,
            DayOfWeek.Saturday => CheckInDays.Saturday,
            DayOfWeek.Sunday => CheckInDays.Sunday,
            _ => CheckInDays.None
        };

        return (settings.CheckInDays & flag) != 0;
    }

    public static bool IsWeeklyReviewDay(UserSettings settings, DateOnly date)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return date.DayOfWeek == settings.WeeklyReviewDay;
    }

    public static bool IsMonthlyReviewDay(DateOnly date) => date.Day == 1;

    public static bool IsQuarterlyReviewDay(DateOnly date) =>
        date.Day == 1 && date.Month is 1 or 4 or 7 or 10;

    public const int PeriodReviewCatchUpDays = 3;

    /// <summary>The configured weekly review date within the Monday-to-Sunday week containing <paramref name="anyDayInWeek"/>.</summary>
    public static DateOnly WeeklyReviewDate(UserSettings settings, DateOnly anyDayInWeek)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var weekStart = LocalDay.WeekStart(anyDayInWeek);
        var offset = ((int)settings.WeeklyReviewDay + 6) % 7;
        return weekStart.AddDays(offset);
    }

    /// <summary>The first check-in day after <paramref name="date"/> (the next day when no days are set).</summary>
    public static DateOnly NextCheckInDay(UserSettings settings, DateOnly date) =>
        FindCheckInDay(settings, date, step: 1) ?? date.AddDays(1);

    /// <summary>The last check-in day before <paramref name="date"/>, or null when no days are set.</summary>
    public static DateOnly? PreviousCheckInDay(UserSettings settings, DateOnly date) =>
        FindCheckInDay(settings, date, step: -1);

    private static DateOnly? FindCheckInDay(UserSettings settings, DateOnly date, int step)
    {
        ArgumentNullException.ThrowIfNull(settings);

        for (var offset = 1; offset <= 7; offset++)
        {
            var candidate = date.AddDays(offset * step);
            if (IsCheckInDay(settings, candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    public static DateTimeOffset ScheduledAt(
        UserSettings settings,
        CheckInKind kind,
        DateOnly date,
        TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(zone);

        var time = kind switch
        {
            CheckInKind.Morning => settings.MorningCheckInTime,
            CheckInKind.Evening => settings.EveningCheckInTime,
            CheckInKind.Weekly => settings.WeeklyReviewTime,
            CheckInKind.Monthly => settings.MorningCheckInTime,
            CheckInKind.Quarterly => settings.MorningCheckInTime,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported check-in kind.")
        };

        return LocalDay.At(date, time, zone);
    }

    public static DateTimeOffset Deadline(
        UserSettings settings,
        CheckInKind kind,
        DateOnly date,
        TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(zone);

        if (kind == CheckInKind.Weekly)
        {
            var (_, followingDayEnd) = LocalDay.Range(date.AddDays(1), zone);
            return followingDayEnd;
        }

        if (kind is CheckInKind.Monthly or CheckInKind.Quarterly)
        {
            var (_, catchUpEnd) = LocalDay.Range(date.AddDays(PeriodReviewCatchUpDays), zone);
            return catchUpEnd;
        }

        var defaultDeadlineTime = kind switch
        {
            CheckInKind.Morning => MorningDefaultDeadline,
            CheckInKind.Evening => EveningDefaultDeadline,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported check-in kind.")
        };

        var scheduledAt = ScheduledAt(settings, kind, date, zone);
        var defaultDeadline = LocalDay.At(date, defaultDeadlineTime, zone);

        if (scheduledAt <= defaultDeadline)
        {
            return defaultDeadline;
        }

        var extended = TimeZoneInfo.ConvertTime(scheduledAt.Add(LateScheduleGracePeriod), zone);
        var (_, dayEnd) = LocalDay.Range(date, zone);
        return extended < dayEnd ? extended : dayEnd;
    }
}
