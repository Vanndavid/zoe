using System.Globalization;
using System.Text;
using Zoe.Application.Interfaces;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services.Reviews;

/// <summary>
/// Formats <see cref="WeeklyFacts"/> into deterministic plain-text fallback copy and renders
/// <see cref="WeeklyReviewDraft"/> for display in the reflection window.
/// </summary>
public static class WeeklyReviewFormatter
{
    public static readonly IReadOnlyList<string> FallbackQuestions =
    [
        "What went well this week?",
        "What one thing would you like to adjust next week?"
    ];

    private static readonly DayOfWeek[] WeekdayOrder =
    [
        DayOfWeek.Monday,
        DayOfWeek.Tuesday,
        DayOfWeek.Wednesday,
        DayOfWeek.Thursday,
        DayOfWeek.Friday,
        DayOfWeek.Saturday,
        DayOfWeek.Sunday
    ];

    private static readonly string[] TimeBucketOrder =
    [
        WeeklyReviewService.MorningBucket,
        WeeklyReviewService.AfternoonBucket,
        WeeklyReviewService.EveningBucket
    ];

    public static WeeklyReviewDraft BuildFallbackDraft(
        WeeklyFacts facts,
        IReadOnlyDictionary<Guid, string>? goalNamesById = null)
    {
        ArgumentNullException.ThrowIfNull(facts);

        return new WeeklyReviewDraft(
            Review: FormatFactsAsPlainText(facts, goalNamesById),
            Wins: [],
            OneChange: null,
            Questions: FallbackQuestions,
            IsFallback: true);
    }

    public static string FormatFactsAsPlainText(
        WeeklyFacts facts,
        IReadOnlyDictionary<Guid, string>? goalNamesById = null)
    {
        ArgumentNullException.ThrowIfNull(facts);

        var weekEnd = facts.WeekStart.AddDays(6);
        var lines = new List<string>
        {
            $"Week of {facts.WeekStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} to {weekEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"
        };

        // Goals
        if (facts.Goals.Count == 0)
        {
            lines.Add("Goals: none set.");
        }
        else
        {
            var goalParts = facts.Goals.Select(goal =>
                goal.WeeklyHoursTarget is { } target
                    ? string.Format(
                        CultureInfo.InvariantCulture,
                        "{0}: {1:0.0}h / {2:0.##}h target",
                        goal.GoalName,
                        goal.Time.TotalHours,
                        target)
                    : string.Format(
                        CultureInfo.InvariantCulture,
                        "{0}: {1:0.0}h",
                        goal.GoalName,
                        goal.Time.TotalHours));

            lines.Add($"Goals: {string.Join("; ", goalParts)}.");
        }

        // Commitment outcomes
        var kept = facts.Outcomes.GetValueOrDefault(CommitmentStatus.Kept);
        var partial = facts.Outcomes.GetValueOrDefault(CommitmentStatus.Partial);
        var missed = facts.Outcomes.GetValueOrDefault(CommitmentStatus.Missed);
        var renegotiated = facts.Outcomes.GetValueOrDefault(CommitmentStatus.Renegotiated);
        var noAnswer = facts.Outcomes.GetValueOrDefault(CommitmentStatus.NoAnswer);

        lines.Add(string.Format(
            CultureInfo.InvariantCulture,
            "Commitments: {0} kept, {1} partly, {2} missed, {3} moved, {4} no answer.",
            kept,
            partial,
            missed,
            renegotiated,
            noAnswer));

        // Kept rate, streak, silent days
        var keptRateText = facts.KeptRate.Resolved == 0
            ? "Kept rate: no resolved commitments."
            : string.Format(
                CultureInfo.InvariantCulture,
                "Kept rate: {0:0}% ({1} kept, {2} partly of {3} resolved).",
                facts.KeptRate.Rate * 100d,
                facts.KeptRate.Kept,
                facts.KeptRate.Partial,
                facts.KeptRate.Resolved);

        var streakSuffix = facts.Streak.AtRisk ? " (at risk)" : string.Empty;
        var dayWord = facts.Streak.Days == 1 ? "day" : "days";
        lines.Add(string.Format(
            CultureInfo.InvariantCulture,
            "{0} Streak: {1} {2}{3}. Silent days: {4}.",
            keptRateText,
            facts.Streak.Days,
            dayWord,
            streakSuffix,
            facts.SilentDays));

        // Best day
        if (facts.BestDay is { } bestDay)
        {
            lines.Add(string.Format(
                CultureInfo.InvariantCulture,
                "Best day: {0} ({1}).",
                bestDay.DayOfWeek,
                bestDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        }

        // Miss patterns
        var weekdayMisses = WeekdayOrder
            .Where(day => facts.MissesByWeekday.TryGetValue(day, out var count) && count > 0)
            .Select(day => string.Format(CultureInfo.InvariantCulture, "{0} ({1})", day, facts.MissesByWeekday[day]))
            .ToList();
        if (weekdayMisses.Count > 0)
        {
            lines.Add($"Misses by day: {string.Join(", ", weekdayMisses)}.");
        }

        var timeMisses = TimeBucketOrder
            .Where(bucket => facts.MissesByTimeOfDay.TryGetValue(bucket, out var count) && count > 0)
            .Select(bucket => string.Format(CultureInfo.InvariantCulture, "{0} ({1})", bucket, facts.MissesByTimeOfDay[bucket]))
            .ToList();
        if (timeMisses.Count > 0)
        {
            lines.Add($"Misses by due time: {string.Join(", ", timeMisses)}.");
        }

        if (facts.MissesByGoal.Count > 0)
        {
            var resolvedNames = BuildGoalNameLookup(facts.Goals, goalNamesById);
            var goalMisses = facts.MissesByGoal
                .Where(pair => pair.Value > 0)
                .OrderByDescending(pair => pair.Value)
                .ThenBy(pair => resolvedNames.GetValueOrDefault(pair.Key, pair.Key.ToString()), StringComparer.OrdinalIgnoreCase)
                .Select(pair => string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} ({1})",
                    resolvedNames.GetValueOrDefault(pair.Key, pair.Key.ToString()),
                    pair.Value))
                .ToList();
            if (goalMisses.Count > 0)
            {
                lines.Add($"Misses by goal: {string.Join(", ", goalMisses)}.");
            }
        }

        // Reasons
        if (facts.Reasons.Count > 0)
        {
            lines.Add($"Reasons noted: {string.Join("; ", facts.Reasons)}.");
        }

        // Extra sections
        foreach (var (name, text) in facts.Sections)
        {
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(text))
            {
                lines.Add($"{name.Trim()}: {text.Trim()}");
            }
        }

        return Truncate(string.Join("\n", lines), ReflectionService.MaxTextLength);
    }

    public static string FormatForDisplay(WeeklyReviewDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);

        if (draft.IsFallback)
        {
            return Truncate(draft.Review.Trim(), ReflectionService.MaxTextLength);
        }

        var builder = new StringBuilder();
        builder.Append(draft.Review.Trim());

        if (draft.Wins.Count > 0)
        {
            builder.Append("\n\nWins:");
            foreach (var win in draft.Wins)
            {
                if (!string.IsNullOrWhiteSpace(win))
                {
                    builder.Append("\n- ").Append(win.Trim());
                }
            }
        }

        if (draft.OneChange is { } change && !string.IsNullOrWhiteSpace(change.Text))
        {
            builder.Append("\n\nOne change for next week:\n").Append(change.Text.Trim());
            if (!string.IsNullOrWhiteSpace(change.Why))
            {
                builder.Append("\nWhy: ").Append(change.Why.Trim());
            }
        }

        return Truncate(builder.ToString(), ReflectionService.MaxTextLength);
    }

    private static Dictionary<Guid, string> BuildGoalNameLookup(
        IReadOnlyList<GoalProgress> goals,
        IReadOnlyDictionary<Guid, string>? extraNames)
    {
        var lookup = new Dictionary<Guid, string>();
        if (extraNames is not null)
        {
            foreach (var (id, name) in extraNames)
            {
                if (!string.IsNullOrWhiteSpace(name))
                {
                    lookup[id] = name.Trim();
                }
            }
        }

        foreach (var goal in goals)
        {
            if (!string.IsNullOrWhiteSpace(goal.GoalName))
            {
                lookup[goal.GoalId] = goal.GoalName.Trim();
            }
        }

        return lookup;
    }

    private static string Truncate(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..maxLength];
}
