using System.Globalization;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services;

public sealed class RuleEngine : IRuleEngine
{
    private const double DriftWindowMinutes = 15.0;
    private const double DriftThresholdMinutes = 10.0;
    private const double DriftToleranceMinutes = 1e-6;

    private readonly TimeProvider _timeProvider;

    public RuleEngine(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public RuleEvaluationResult Evaluate(Context context, UserSettings settings)
    {
        var distractionScore = 0.0;
        var triggeredRules = new List<string>();
        var evidence = new List<string>(context.Evidence);
        var suppress = false;

        var withinWorkHours = IsWithinWorkHours(context.GeneratedAt, settings);
        var openCommitment = context.TodayOpenCommitments
            .FirstOrDefault(commitment => commitment.Status == CommitmentStatus.Open);

        if (openCommitment is not null && withinWorkHours)
        {
            var driftedMinutes = (1.0 - Math.Clamp(context.RecentAlignedShare, 0.0, 1.0)) * DriftWindowMinutes;
            if (driftedMinutes >= DriftThresholdMinutes - DriftToleranceMinutes)
            {
                distractionScore += 50;
                triggeredRules.Add("DriftFromCommitment");
                evidence.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "Drifted from today's commitment for {0:F0} of the last 15 active minutes",
                    driftedMinutes));

                if (IsCurrentSpanDistraction(context))
                {
                    distractionScore += 20;
                    evidence.Add($"Distracting activity: {context.CurrentActivity}");
                }
            }
        }

        if (context.FocusLevel == "High" && context.RiskLevel == "Low")
        {
            suppress = true;
            triggeredRules.Add("DeepWorkProtection");
            evidence.Add("User in deep work — suppress non-critical interventions");
        }

        if (context.EstimatedState == "Idle")
        {
            suppress = true;
            triggeredRules.Add("UserIdle");
            evidence.Add("User is idle — nobody to coach");
        }

        if (!withinWorkHours)
        {
            suppress = true;
            triggeredRules.Add("OutsideWorkHours");
            evidence.Add($"Outside work hours ({settings.WorkDayStart:HH:mm}-{settings.WorkDayEnd:HH:mm})");
        }

        if (IsWithinQuietHours(context.GeneratedAt, settings))
        {
            suppress = true;
            triggeredRules.Add("QuietHours");
            evidence.Add($"Within quiet hours ({settings.QuietHoursStart:HH:mm}-{settings.QuietHoursEnd:HH:mm})");
        }

        if (!settings.MonitoringEnabled)
        {
            suppress = true;
            triggeredRules.Add("MonitoringDisabled");
        }

        if (context.NudgesSnoozedUntil is { } snoozedUntil && snoozedUntil > context.GeneratedAt)
        {
            suppress = true;
            triggeredRules.Add("Snoozed");
            evidence.Add($"Nudges snoozed until {TimeZoneInfo.ConvertTime(snoozedUntil, _timeProvider.LocalTimeZone):HH:mm}");
        }

        return new RuleEvaluationResult
        {
            DistractionScore = distractionScore,
            ShouldSuppressIntervention = suppress,
            TriggeredRules = triggeredRules,
            Evidence = evidence
        };
    }

    private static bool IsCurrentSpanDistraction(Context context)
    {
        if (context.CurrentSpan is { } span)
        {
            return span.Kind == SpanKind.Active &&
                   ActivityCategories.Of(span) == ActivityCategory.Distraction;
        }

        return context.ActiveCategory == ActivityCategory.Distraction;
    }

    private bool IsWithinWorkHours(DateTimeOffset at, UserSettings settings)
    {
        // Work hours are wall-clock times in the user's local time zone.
        var localTime = ToLocalTime(at);
        return IsTimeInRange(localTime, settings.WorkDayStart, settings.WorkDayEnd);
    }

    private bool IsWithinQuietHours(DateTimeOffset at, UserSettings settings)
    {
        if (settings.QuietHoursStart is not { } start || settings.QuietHoursEnd is not { } end)
        {
            return false;
        }

        var localTime = ToLocalTime(at);
        return IsTimeInRange(localTime, start, end);
    }

    private TimeOnly ToLocalTime(DateTimeOffset at)
    {
        var local = TimeZoneInfo.ConvertTime(at, _timeProvider.LocalTimeZone);
        return TimeOnly.FromDateTime(local.DateTime);
    }

    private static bool IsTimeInRange(TimeOnly time, TimeOnly start, TimeOnly end)
    {
        if (start == end)
        {
            return false;
        }

        return start < end
            ? time >= start && time < end
            : time >= start || time < end;
    }
}
