using System.Text;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Domain.Entities;

namespace Zoe.AI.Prompts;

public static class PromptBuilder
{
    public static string BuildCoachingSystemPrompt(UserSettings settings) =>
        $"""
        You are Zoe, an AI personal mentor. You observe digital behavior and coach with evidence.
        Be direct, honest, and specific — never generic motivational quotes.
        Every statement must reference observable evidence from the user's activity data.
        Respect the user's life profile and goals.

        User life profile:
        {settings.LifeProfile}
        """;

    public static string BuildInterventionPrompt(
        Context context,
        RuleEvaluationResult ruleResult,
        IReadOnlyList<Memory> memories,
        IPrivacyFilter? privacyFilter = null)
    {
        var filter = privacyFilter ?? PrivacyFilter.CreateDefault();
        var activity = DescribeContextActivity(context, filter);

        var builder = new StringBuilder();
        builder.AppendLine("Current context:");
        builder.AppendLine($"- Activity: {activity}");
        builder.AppendLine($"- Focus: {context.FocusLevel}");
        builder.AppendLine($"- Goal alignment: {context.GoalAlignmentPercent:F0}%");
        builder.AppendLine($"- Risk: {context.RiskLevel}");
        builder.AppendLine($"- State: {context.EstimatedState}");
        builder.AppendLine();
        builder.AppendLine("Evidence:");
        foreach (var item in FilterEvidence(context, filter))
        {
            builder.AppendLine($"- {item}");
        }

        builder.AppendLine();
        builder.AppendLine($"Distraction score: {ruleResult.DistractionScore:F0}");
        builder.AppendLine("Triggered rules: " + string.Join(", ", ruleResult.TriggeredRules));

        if (memories.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("Relevant memories:");
            foreach (var memory in memories)
            {
                builder.AppendLine($"- [{memory.Category}] {memory.Summary}");
            }
        }

        builder.AppendLine();
        builder.AppendLine(
            "Write a brief, evidence-based coaching message (2-3 sentences). " +
            "Reference specific apps, times, or patterns. Do not be preachy.");

        return builder.ToString();
    }

    public static string BuildDailyReflectionPrompt(
        DailySummary summary,
        UserSettings settings,
        IPrivacyFilter? privacyFilter = null)
    {
        var filter = privacyFilter ?? PrivacyFilter.CreateDefault();
        var topApps = string.Join(
            ", ",
            summary.TopApplications.Select(a => $"{filter.Describe(a.Application, null)} ({a.Duration.TotalMinutes:F0}m)"));

        return $"""
        Generate a daily reflection for the user based on this data:

        Date: {summary.Date}
        Focus time: {summary.FocusTime.TotalHours:F1} hours
        Idle time: {summary.TotalIdleTime.TotalMinutes:F0} minutes
        Goal alignment: {summary.GoalAlignmentPercent:F0}%
        Top apps: {topApps}
        Highlights: {string.Join("; ", summary.Highlights)}

        User life profile: {settings.LifeProfile}

        Write an honest, specific reflection (3-5 sentences). Mention what went well and what to improve tomorrow.
        """;
    }

    public static string BuildWeeklyReviewPrompt(WeeklySummary summary, UserSettings settings) =>
        $"""
        Generate a weekly review for the user:

        Week: {summary.WeekStart} to {summary.WeekEnd}
        Total focus: {summary.TotalFocusTime.TotalHours:F1} hours
        Average goal alignment: {summary.AverageGoalAlignmentPercent:F0}%
        Patterns: {string.Join("; ", summary.Patterns)}

        User life profile: {settings.LifeProfile}

        Write a strategic weekly review (4-6 sentences). Identify trends and one concrete improvement for next week.
        """;

    private static string DescribeContextActivity(Context context, IPrivacyFilter filter)
    {
        if (string.Equals(context.CurrentActivity, "Idle", StringComparison.OrdinalIgnoreCase))
        {
            return "Idle";
        }

        var app = context.ActiveApplication ?? context.CurrentActivity;
        if (filter.IsExcluded(app, context.ActiveWindowTitle))
        {
            return PrivacyFilter.PrivatePlaceholder;
        }

        return string.IsNullOrWhiteSpace(context.CurrentActivity)
            ? filter.Describe(app, context.ActiveWindowTitle)
            : filter.Describe(context.CurrentActivity, null);
    }

    private static IEnumerable<string> FilterEvidence(Context context, IPrivacyFilter filter)
    {
        var activeIsExcluded =
            (context.ActiveApplication is not null || !string.IsNullOrWhiteSpace(context.ActiveWindowTitle)) &&
            filter.IsExcluded(context.ActiveApplication ?? context.CurrentActivity, context.ActiveWindowTitle);

        foreach (var item in context.Evidence)
        {
            if (TryReplacePrefixedValue(item, "Active window: ", out var windowValue))
            {
                yield return activeIsExcluded
                    ? $"Active window: {PrivacyFilter.PrivatePlaceholder}"
                    : $"Active window: {filter.Describe(string.Empty, windowValue)}";
                continue;
            }

            if (TryReplacePrefixedValue(item, "Active application: ", out var appValue))
            {
                yield return activeIsExcluded
                    ? $"Active application: {PrivacyFilter.PrivatePlaceholder}"
                    : $"Active application: {filter.Describe(appValue, null)}";
                continue;
            }

            if (TryReplacePrefixedValue(item, "Window title: ", out var titleValue))
            {
                yield return activeIsExcluded
                    ? $"Window title: {PrivacyFilter.PrivatePlaceholder}"
                    : $"Window title: {filter.Describe(string.Empty, titleValue)}";
                continue;
            }

            yield return item;
        }
    }

    private static bool TryReplacePrefixedValue(string line, string prefix, out string value)
    {
        if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = line[prefix.Length..];
            return true;
        }

        value = string.Empty;
        return false;
    }
}
