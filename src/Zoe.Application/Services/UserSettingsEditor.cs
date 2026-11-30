using System.Globalization;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services;

public sealed record SettingsEdits
{
    public bool? MonitoringEnabled { get; init; }

    public bool? AutoStartWithWindows { get; init; }

    public TimeOnly? WorkDayStart { get; init; }

    public TimeOnly? WorkDayEnd { get; init; }

    public string? LifeProfile { get; init; }

    public int? InterventionCooldownMinutes { get; init; }

    public bool? CheckInsEnabled { get; init; }

    public TimeOnly? MorningCheckInTime { get; init; }

    public TimeOnly? EveningCheckInTime { get; init; }

    public CheckInDays? CheckInDays { get; init; }

    public bool? WeeklyReviewEnabled { get; init; }

    public DayOfWeek? WeeklyReviewDay { get; init; }

    public TimeOnly? WeeklyReviewTime { get; init; }

    public bool? MonthlyReviewEnabled { get; init; }

    public bool? QuarterlyReviewEnabled { get; init; }

    public int? MaxInterventionsPerHour { get; init; }

    public TimeOnly? QuietHoursStart { get; init; }

    public TimeOnly? QuietHoursEnd { get; init; }

    public bool ClearQuietHours { get; init; }

    public int? RawEventRetentionDays { get; init; }

    // Set by the compaction job, not the Settings form.
    public DateOnly? CompactedThrough { get; init; }

    public DateTimeOffset? LastVacuumAt { get; init; }

    public decimal? MonthlyBudgetUsd { get; init; }

    public CoachTone? CoachTone { get; init; }

    public double? NudgeBaselineRate { get; init; }

    public DateOnly? NudgeBaselineWeek { get; init; }

    public int? NudgeThresholdOffset { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }
}

public sealed record SettingsFormInput(
    bool MonitoringEnabled,
    bool AutoStartWithWindows,
    string LifeProfile,
    string WorkDayStart,
    string WorkDayEnd,
    string InterventionCooldownMinutes,
    string MaxInterventionsPerHour,
    string QuietHoursStart,
    string QuietHoursEnd,
    string RawEventRetentionDays = "",
    string MonthlyBudgetUsd = "",
    CoachTone? CoachTone = null,
    bool? WeeklyReviewEnabled = null,
    DayOfWeek? WeeklyReviewDay = null,
    string WeeklyReviewTime = "",
    bool? MonthlyReviewEnabled = null,
    bool? QuarterlyReviewEnabled = null);

public static class UserSettingsEditor
{
    public const int MinCooldownMinutes = 5;
    public const int MaxCooldownMinutes = 240;
    public const int MinInterventionsPerHour = 1;
    public const int MaxInterventionsPerHour = 10;
    public const int MinRawEventRetentionDays = 30;
    public const int MaxRawEventRetentionDays = 3650;
    public const decimal MinMonthlyBudgetUsd = 0m;
    public const decimal MaxMonthlyBudgetUsd = 1000m;
    public const int MinNudgeThresholdOffset = 0;
    public const int MaxNudgeThresholdOffset = 30;

    private const string TimeFormat = "HH:mm";

    public static UserSettings Apply(UserSettings current, SettingsEdits edits, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(edits);

        var workDayStart = edits.WorkDayStart ?? current.WorkDayStart;
        var workDayEnd = edits.WorkDayEnd ?? current.WorkDayEnd;
        if (workDayStart == workDayEnd)
        {
            throw new ArgumentException("Work day start and end must be different.", nameof(edits));
        }

        var cooldown = edits.InterventionCooldownMinutes ?? current.InterventionCooldownMinutes;
        if (cooldown < MinCooldownMinutes || cooldown > MaxCooldownMinutes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(edits),
                cooldown,
                $"Intervention cooldown must be between {MinCooldownMinutes} and {MaxCooldownMinutes} minutes.");
        }

        var maxPerHour = edits.MaxInterventionsPerHour ?? current.MaxInterventionsPerHour;
        if (maxPerHour < MinInterventionsPerHour || maxPerHour > MaxInterventionsPerHour)
        {
            throw new ArgumentOutOfRangeException(
                nameof(edits),
                maxPerHour,
                $"Maximum interventions per hour must be between {MinInterventionsPerHour} and {MaxInterventionsPerHour}.");
        }

        TimeOnly? quietStart;
        TimeOnly? quietEnd;
        if (edits.ClearQuietHours)
        {
            if (edits.QuietHoursStart.HasValue || edits.QuietHoursEnd.HasValue)
            {
                throw new ArgumentException(
                    "Cannot specify quiet hours while clearing them.",
                    nameof(edits));
            }

            quietStart = null;
            quietEnd = null;
        }
        else
        {
            quietStart = edits.QuietHoursStart ?? current.QuietHoursStart;
            quietEnd = edits.QuietHoursEnd ?? current.QuietHoursEnd;
        }

        if (quietStart.HasValue != quietEnd.HasValue)
        {
            throw new ArgumentException(
                "Quiet hours must have both a start and an end time, or neither.",
                nameof(edits));
        }

        if (quietStart.HasValue && quietEnd.HasValue && quietStart.Value == quietEnd.Value)
        {
            throw new ArgumentException(
                "Quiet hours start and end must be different.",
                nameof(edits));
        }

        var retention = edits.RawEventRetentionDays ?? current.RawEventRetentionDays;
        if (retention != 0 && (retention < MinRawEventRetentionDays || retention > MaxRawEventRetentionDays))
        {
            throw new ArgumentOutOfRangeException(
                nameof(edits),
                retention,
                $"Raw event retention must be 0 (keep forever) or between {MinRawEventRetentionDays} and {MaxRawEventRetentionDays} days.");
        }

        var monthlyBudget = edits.MonthlyBudgetUsd ?? current.MonthlyBudgetUsd;
        if (monthlyBudget < MinMonthlyBudgetUsd || monthlyBudget > MaxMonthlyBudgetUsd)
        {
            throw new ArgumentOutOfRangeException(
                nameof(edits),
                monthlyBudget,
                $"Monthly budget must be between {MinMonthlyBudgetUsd} and {MaxMonthlyBudgetUsd} USD.");
        }

        var coachTone = edits.CoachTone ?? current.CoachTone;
        if (!Enum.IsDefined(coachTone))
        {
            throw new ArgumentOutOfRangeException(
                nameof(edits),
                coachTone,
                "Coach tone must be a defined CoachTone value.");
        }

        var weeklyReviewDay = edits.WeeklyReviewDay ?? current.WeeklyReviewDay;
        if (!Enum.IsDefined(weeklyReviewDay))
        {
            throw new ArgumentOutOfRangeException(
                nameof(edits),
                weeklyReviewDay,
                "Weekly review day must be a defined DayOfWeek value.");
        }

        var nudgeThresholdOffset = edits.NudgeThresholdOffset ?? current.NudgeThresholdOffset;
        if (nudgeThresholdOffset < MinNudgeThresholdOffset || nudgeThresholdOffset > MaxNudgeThresholdOffset)
        {
            throw new ArgumentOutOfRangeException(
                nameof(edits),
                nudgeThresholdOffset,
                $"Nudge threshold offset must be between {MinNudgeThresholdOffset} and {MaxNudgeThresholdOffset}.");
        }

        var updatedAt = edits.UpdatedAt ?? (clock is not null ? clock.GetUtcNow() : current.UpdatedAt);

        return new UserSettings
        {
            Id = current.Id,
            MonitoringEnabled = edits.MonitoringEnabled ?? current.MonitoringEnabled,
            AutoStartWithWindows = edits.AutoStartWithWindows ?? current.AutoStartWithWindows,
            WorkDayStart = workDayStart,
            WorkDayEnd = workDayEnd,
            LifeProfile = edits.LifeProfile ?? current.LifeProfile,
            InterventionCooldownMinutes = cooldown,
            CheckInsEnabled = edits.CheckInsEnabled ?? current.CheckInsEnabled,
            MorningCheckInTime = edits.MorningCheckInTime ?? current.MorningCheckInTime,
            EveningCheckInTime = edits.EveningCheckInTime ?? current.EveningCheckInTime,
            CheckInDays = edits.CheckInDays ?? current.CheckInDays,
            WeeklyReviewEnabled = edits.WeeklyReviewEnabled ?? current.WeeklyReviewEnabled,
            WeeklyReviewDay = weeklyReviewDay,
            WeeklyReviewTime = edits.WeeklyReviewTime ?? current.WeeklyReviewTime,
            MonthlyReviewEnabled = edits.MonthlyReviewEnabled ?? current.MonthlyReviewEnabled,
            QuarterlyReviewEnabled = edits.QuarterlyReviewEnabled ?? current.QuarterlyReviewEnabled,
            MaxInterventionsPerHour = maxPerHour,
            QuietHoursStart = quietStart,
            QuietHoursEnd = quietEnd,
            RawEventRetentionDays = retention,
            CompactedThrough = edits.CompactedThrough ?? current.CompactedThrough,
            LastVacuumAt = edits.LastVacuumAt ?? current.LastVacuumAt,
            MonthlyBudgetUsd = monthlyBudget,
            CoachTone = coachTone,
            NudgeBaselineRate = edits.NudgeBaselineRate ?? current.NudgeBaselineRate,
            NudgeBaselineWeek = edits.NudgeBaselineWeek ?? current.NudgeBaselineWeek,
            NudgeThresholdOffset = nudgeThresholdOffset,
            UpdatedAt = updatedAt
        };
    }

    public static bool TryBuildEdits(
        SettingsFormInput input,
        out SettingsEdits? edits,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(input);

        edits = null;
        error = null;

        if (!TryParseTime(input.WorkDayStart, out var workDayStart))
        {
            error = "Work day start must be in HH:mm format (e.g. 09:00).";
            return false;
        }

        if (!TryParseTime(input.WorkDayEnd, out var workDayEnd))
        {
            error = "Work day end must be in HH:mm format (e.g. 17:00).";
            return false;
        }

        if (workDayStart == workDayEnd)
        {
            error = "Work day start and end must be different.";
            return false;
        }

        if (!int.TryParse(
                input.InterventionCooldownMinutes?.Trim(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var cooldown) ||
            cooldown < MinCooldownMinutes ||
            cooldown > MaxCooldownMinutes)
        {
            error = $"Cooldown must be a whole number between {MinCooldownMinutes} and {MaxCooldownMinutes} minutes.";
            return false;
        }

        if (!int.TryParse(
                input.MaxInterventionsPerHour?.Trim(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var maxPerHour) ||
            maxPerHour < MinInterventionsPerHour ||
            maxPerHour > MaxInterventionsPerHour)
        {
            error = $"Max nudges per hour must be a whole number between {MinInterventionsPerHour} and {MaxInterventionsPerHour}.";
            return false;
        }

        var quietStartRaw = input.QuietHoursStart?.Trim() ?? string.Empty;
        var quietEndRaw = input.QuietHoursEnd?.Trim() ?? string.Empty;
        var hasQuietStart = quietStartRaw.Length > 0;
        var hasQuietEnd = quietEndRaw.Length > 0;

        TimeOnly? quietStart = null;
        TimeOnly? quietEnd = null;
        var clearQuietHours = false;

        if (!hasQuietStart && !hasQuietEnd)
        {
            clearQuietHours = true;
        }
        else if (hasQuietStart != hasQuietEnd)
        {
            error = "Quiet hours must have both a start and an end time, or leave both blank.";
            return false;
        }
        else
        {
            if (!TryParseTime(quietStartRaw, out var parsedQuietStart))
            {
                error = "Quiet hours start must be in HH:mm format (e.g. 22:00).";
                return false;
            }

            if (!TryParseTime(quietEndRaw, out var parsedQuietEnd))
            {
                error = "Quiet hours end must be in HH:mm format (e.g. 07:00).";
                return false;
            }

            if (parsedQuietStart == parsedQuietEnd)
            {
                error = "Quiet hours start and end must be different.";
                return false;
            }

            quietStart = parsedQuietStart;
            quietEnd = parsedQuietEnd;
        }

        // Left blank, the retention setting stays as it is.
        int? retention = null;
        var retentionRaw = input.RawEventRetentionDays?.Trim() ?? string.Empty;
        if (retentionRaw.Length > 0)
        {
            if (!int.TryParse(retentionRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedRetention) ||
                (parsedRetention != 0 &&
                 (parsedRetention < MinRawEventRetentionDays || parsedRetention > MaxRawEventRetentionDays)))
            {
                error = $"Keep raw activity for 0 days (forever) or between {MinRawEventRetentionDays} and {MaxRawEventRetentionDays} days.";
                return false;
            }

            retention = parsedRetention;
        }

        // Left blank, the monthly budget stays as it is.
        decimal? monthlyBudget = null;
        var budgetRaw = input.MonthlyBudgetUsd?.Trim() ?? string.Empty;
        if (budgetRaw.Length > 0)
        {
            if (!TryParseMonthlyBudget(budgetRaw, out var parsedBudget, out var budgetError))
            {
                error = budgetError;
                return false;
            }

            monthlyBudget = parsedBudget;
        }

        // Left blank, the weekly review time stays as it is.
        TimeOnly? weeklyReviewTime = null;
        var weeklyTimeRaw = input.WeeklyReviewTime?.Trim() ?? string.Empty;
        if (weeklyTimeRaw.Length > 0)
        {
            if (!TryParseTime(weeklyTimeRaw, out var parsedWeeklyTime))
            {
                error = "Weekly review time must be in HH:mm format (e.g. 17:00).";
                return false;
            }

            weeklyReviewTime = parsedWeeklyTime;
        }

        if (input.WeeklyReviewDay.HasValue && !Enum.IsDefined(input.WeeklyReviewDay.Value))
        {
            error = "Weekly review day must be a valid day of the week.";
            return false;
        }

        edits = new SettingsEdits
        {
            MonitoringEnabled = input.MonitoringEnabled,
            AutoStartWithWindows = input.AutoStartWithWindows,
            LifeProfile = input.LifeProfile ?? string.Empty,
            WorkDayStart = workDayStart,
            WorkDayEnd = workDayEnd,
            InterventionCooldownMinutes = cooldown,
            MaxInterventionsPerHour = maxPerHour,
            QuietHoursStart = quietStart,
            QuietHoursEnd = quietEnd,
            ClearQuietHours = clearQuietHours,
            RawEventRetentionDays = retention,
            MonthlyBudgetUsd = monthlyBudget,
            CoachTone = input.CoachTone,
            WeeklyReviewEnabled = input.WeeklyReviewEnabled,
            WeeklyReviewDay = input.WeeklyReviewDay,
            WeeklyReviewTime = weeklyReviewTime,
            MonthlyReviewEnabled = input.MonthlyReviewEnabled,
            QuarterlyReviewEnabled = input.QuarterlyReviewEnabled
        };

        return true;
    }

    public static bool TryParseMonthlyBudget(string? value, out decimal budget, out string? error)
    {
        budget = 0m;
        error = null;

        var raw = value?.Trim().TrimStart('$').Trim() ?? string.Empty;
        if (!decimal.TryParse(raw, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed) ||
            parsed < MinMonthlyBudgetUsd ||
            parsed > MaxMonthlyBudgetUsd)
        {
            error = $"Monthly budget must be a number between {MinMonthlyBudgetUsd} and {MaxMonthlyBudgetUsd} USD.";
            return false;
        }

        budget = parsed;
        return true;
    }

    private static bool TryParseTime(string? value, out TimeOnly time) =>
        TimeOnly.TryParseExact(
            value?.Trim(),
            TimeFormat,
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out time);
}
