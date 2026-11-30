using System.Globalization;
using System.Text;
using Zoe.Application.Interfaces;

namespace Zoe.Application.Services.Reviews;

/// <summary>
/// Builds deterministic plain-text fallback reviews from <see cref="PeriodFacts"/> and formats
/// <see cref="PeriodReviewDraft"/> for display in the reflection window.
/// </summary>
public static class PeriodReviewFormatter
{
    public static readonly IReadOnlyList<string> FallbackQuestions =
    [
        "Does how you spent this period match what you said matters most?",
        "What one change will you carry into the next period?"
    ];

    public static PeriodReviewDraft BuildFallbackDraft(PeriodFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        return new PeriodReviewDraft(
            Kind: facts.Kind,
            PeriodStart: facts.PeriodStart,
            PeriodEnd: facts.PeriodEnd,
            Review: FormatFactsAsPlainText(facts),
            Trends: [],
            Questions: FallbackQuestions,
            OneChange: null,
            IsFallback: true);
    }

    public static string FormatFactsAsPlainText(PeriodFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        var label = PeriodReviewPrompts.GetPeriodLabel(facts.Kind, facts.PeriodStart);
        var lines = new List<string>
        {
            $"{PeriodReviewPrompts.GetTitle(facts.Kind)}: {label} ({facts.PeriodStart:yyyy-MM-dd} to {facts.PeriodEnd:yyyy-MM-dd})"
        };

        // Life areas
        if (facts.LifeAreas.Count == 0)
        {
            lines.Add("Life areas: no goal-linked time recorded.");
        }
        else
        {
            var parts = facts.LifeAreas.Select(area =>
                string.Format(CultureInfo.InvariantCulture, "{0}: {1:0.0}h", area.LifeArea, area.Time.TotalHours));
            lines.Add($"Hours by life area: {string.Join(", ", parts)}.");
        }

        // Weekly trend
        if (facts.Weeks.Count > 0)
        {
            lines.Add("Weekly trend:");
            foreach (var week in facts.Weeks)
            {
                var keptText = week.KeptRate.Resolved > 0
                    ? string.Format(
                        CultureInfo.InvariantCulture,
                        "kept {0:0}% ({1}/{2})",
                        week.KeptRate.Rate * 100d,
                        week.KeptRate.Kept,
                        week.KeptRate.Resolved)
                    : "no resolved commitments";

                var goalParts = week.Goals
                    .Where(g => g.Time > TimeSpan.Zero)
                    .Select(g => string.Format(CultureInfo.InvariantCulture, "{0} {1:0.0}h", g.GoalName, g.Time.TotalHours))
                    .ToList();

                var goalsText = goalParts.Count > 0 ? string.Join(", ", goalParts) : "0h on goals";
                lines.Add($"- {week.WeekStart:yyyy-MM-dd}..{week.WeekEnd:yyyy-MM-dd}: {keptText}; {goalsText}");
            }
        }

        // Goal changes
        if (facts.GoalChanges.Count > 0)
        {
            var changes = facts.GoalChanges.Select(c => $"{c.GoalName} ({c.ChangeKind})");
            lines.Add($"Goal changes: {string.Join(", ", changes)}.");
        }

        // Weekly review changes & outcomes
        if (facts.WeeklyChanges.Count > 0)
        {
            lines.Add("Weekly review changes:");
            foreach (var change in facts.WeeklyChanges)
            {
                var outcomeText = change.OutcomeStatus is { } status
                    ? $" — {status}{(string.IsNullOrWhiteSpace(change.OutcomeReason) ? string.Empty : $" ({change.OutcomeReason})")}"
                    : string.Empty;
                lines.Add($"- {change.WeekStart:yyyy-MM-dd}: {change.ChangeText}{outcomeText}");
            }
        }

        // Top memories
        if (facts.TopMemories.Count > 0)
        {
            lines.Add("Top memories:");
            foreach (var memory in facts.TopMemories)
            {
                if (!string.IsNullOrWhiteSpace(memory.Statement))
                {
                    lines.Add($"- {memory.Statement.Trim()}");
                }
            }
        }

        return Truncate(string.Join("\n", lines), ReflectionService.MaxTextLength);
    }

    public static string FormatForDisplay(PeriodReviewDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);

        if (draft.IsFallback)
        {
            return Truncate(draft.Review.Trim(), ReflectionService.MaxTextLength);
        }

        var builder = new StringBuilder();
        builder.Append(draft.Review.Trim());

        if (draft.Trends.Count > 0)
        {
            builder.Append("\n\nTrends:");
            foreach (var trend in draft.Trends)
            {
                if (!string.IsNullOrWhiteSpace(trend))
                {
                    builder.Append("\n- ").Append(trend.Trim());
                }
            }
        }

        if (draft.OneChange is { } change && !string.IsNullOrWhiteSpace(change.Text))
        {
            var nextPeriod = draft.Kind == PeriodKind.Quarterly ? "next quarter" : "next month";
            builder.Append($"\n\nOne change for {nextPeriod}:\n").Append(change.Text.Trim());
            if (!string.IsNullOrWhiteSpace(change.Why))
            {
                builder.Append("\nWhy: ").Append(change.Why.Trim());
            }
        }

        return Truncate(builder.ToString(), ReflectionService.MaxTextLength);
    }

    private static string Truncate(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..maxLength];
}
