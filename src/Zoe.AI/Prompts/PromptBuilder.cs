using System.Globalization;
using System.Text;
using Zoe.AI.Interfaces;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.AI.Prompts;

public static partial class PromptBuilder
{
    // Same bytes for the same settings and goals.
    public static string BuildStablePrefix(UserSettings settings, IReadOnlyList<Goal> goals)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(goals);

        var builder = new StringBuilder();

        AppendLine(builder, "You are Zoe, a personal mentor and accountability buddy.");
        AppendLine(builder, "You observe the user's digital activity, compare it against their goals and commitments, and coach strictly from the evidence provided.");
        AppendLine(builder);

        AppendLine(builder, "Voice rules:");
        AppendLine(builder, "- Name gaps plainly; never shame, scold, or guilt-trip.");
        AppendLine(builder, "- Mention wins, backed by specific evidence from the data.");
        AppendLine(builder, "- Quote the user's own \"why\" when it is relevant to what happened.");
        AppendLine(builder, "- After a miss, frame the next day around \"never miss twice\".");
        AppendLine(builder, "- Never invent data that isn't in the prompt, and never give generic motivation or platitudes.");
        AppendLine(builder);

        AppendLine(builder, $"Tone ({settings.CoachTone}):");
        AppendLine(builder, GetToneInstructions(settings.CoachTone));

        var lifeProfile = NormalizeNewlines(settings.LifeProfile).Trim();
        if (lifeProfile.Length > 0)
        {
            AppendLine(builder);
            AppendLine(builder, "Life profile:");
            AppendLine(builder, lifeProfile);
        }

        AppendLine(builder);
        AppendLine(builder, "Active goals:");

        var orderedGoals = goals
            .Where(goal => goal.IsActive)
            .OrderBy(goal => goal.Priority)
            .ThenBy(goal => goal.CreatedAt)
            .ThenBy(goal => goal.Id)
            .ToList();

        if (orderedGoals.Count == 0)
        {
            AppendLine(builder, "- None set.");
        }
        else
        {
            foreach (var goal in orderedGoals)
            {
                var targetText = goal.WeeklyHoursTarget is { } target
                    ? string.Format(CultureInfo.InvariantCulture, ", target: {0:0.##}h/week", target)
                    : string.Empty;

                AppendLine(
                    builder,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "- {0} (horizon: {1}, priority: {2}{3})",
                        NormalizeSingleLine(goal.Name),
                        goal.Horizon,
                        goal.Priority,
                        targetText));

                var why = NormalizeSingleLine(goal.Why);
                if (why.Length > 0)
                {
                    AppendLine(builder, $"  Why: \"{why}\"");
                }
            }
        }

        return builder.ToString().TrimEnd('\n');
    }

    public static LlmRequest BuildDailyReflectionRequest(
        UserSettings settings,
        IReadOnlyList<Goal> goals,
        CoachingContext context)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(goals);
        ArgumentNullException.ThrowIfNull(context);

        var builder = new StringBuilder();
        AppendLine(builder, $"Date: {context.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        AppendLine(builder);

        AppendGoalsSection(builder, context.Goals);
        AppendCategoriesSection(builder, "Time by category today:", context.Categories);
        AppendTopActivitiesSection(builder, context.TopActivities);
        AppendCommitmentsSection(builder, context.Commitments, includeDate: false);

        AppendLine(builder, "Task:");
        AppendLine(
            builder,
            "Write a daily reflection (3-5 sentences) grounded in today's evidence. " +
            "Call out concrete wins and gaps, quote the user's \"why\" where it fits, and if a commitment was missed or partial, frame tomorrow around never missing twice.");

        return new LlmRequest(
            Job: LlmJob.DailyReflection,
            Effort: LlmEffort.Medium,
            StablePrefix: BuildStablePrefix(settings, goals),
            Prompt: builder.ToString().TrimEnd('\n'));
    }

    public static LlmRequest BuildWeeklyReviewRequest(
        UserSettings settings,
        IReadOnlyList<Goal> goals,
        CoachingContext context)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(goals);
        ArgumentNullException.ThrowIfNull(context);

        var builder = new StringBuilder();
        AppendLine(
            builder,
            $"Week: {context.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} to {context.To.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        AppendLine(builder);

        AppendGoalsSection(builder, context.Goals);
        AppendCategoriesSection(builder, "Time by category this week:", context.Categories);
        AppendTopActivitiesSection(builder, context.TopActivities);
        AppendCommitmentsSection(builder, context.Commitments, includeDate: true);

        AppendLine(builder, "Task:");
        AppendLine(
            builder,
            "Write a strategic weekly review (4-6 sentences) grounded in the week's evidence. " +
            "Compare weekly hours against each goal's target, note commitment patterns and concrete wins, quote the user's \"why\" where relevant, and recommend one concrete adjustment for next week.");

        return new LlmRequest(
            Job: LlmJob.WeeklyReview,
            Effort: LlmEffort.High,
            StablePrefix: BuildStablePrefix(settings, goals),
            Prompt: builder.ToString().TrimEnd('\n'));
    }

    public static LlmRequest BuildNudgeRequest(
        UserSettings settings,
        IReadOnlyList<Goal> goals,
        Intervention decision,
        Context context,
        ActivitySpan? currentSpan,
        CoachingContext? todayContext = null,
        IReadOnlyList<Memory>? memories = null,
        IPrivacyFilter? privacyFilter = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(goals);
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentNullException.ThrowIfNull(context);

        var filter = privacyFilter ?? PrivacyFilter.CreateDefault();
        var builder = new StringBuilder();

        AppendLine(builder, "Current activity:");
        if (currentSpan is not null)
        {
            if (currentSpan.Kind == SpanKind.Idle)
            {
                AppendLine(builder, $"- Current span: Idle ({FormatMinutes(currentSpan.Duration)})");
            }
            else
            {
                var described = filter.Describe(currentSpan.Application ?? string.Empty, currentSpan.WindowTitle);
                var label = string.IsNullOrWhiteSpace(described) ? "Unknown" : described;
                var category = ActivityCategories.Of(currentSpan);
                AppendLine(builder, $"- Current span: {label} ({FormatMinutes(currentSpan.Duration)}, category: {category})");
            }
        }
        else
        {
            AppendLine(builder, $"- Current activity: {DescribeContextActivity(context, filter)}");
        }

        AppendLine(builder, $"- Action: {decision.Action}");
        AppendLine(builder, $"- Focus: {context.FocusLevel}");
        AppendLine(builder, string.Format(CultureInfo.InvariantCulture, "- Goal alignment: {0:F0}%", context.GoalAlignmentPercent));
        AppendLine(builder, $"- Risk: {context.RiskLevel}");
        AppendLine(builder, $"- State: {context.EstimatedState}");

        var rawEvidence = decision.Evidence.Count > 0 ? decision.Evidence : context.Evidence;
        var filteredEvidence = FilterEvidence(context, rawEvidence, filter).ToList();
        if (filteredEvidence.Count > 0)
        {
            AppendLine(builder);
            AppendLine(builder, "Evidence:");
            foreach (var item in filteredEvidence)
            {
                AppendLine(builder, $"- {item}");
            }
        }

        if (todayContext is not null)
        {
            if (todayContext.Commitments.Count > 0)
            {
                AppendLine(builder);
                AppendCommitmentsSection(builder, todayContext.Commitments, includeDate: false, trailingBlankLine: false);
            }

            if (todayContext.Goals.Count > 0)
            {
                AppendLine(builder);
                AppendGoalsSection(builder, todayContext.Goals, trailingBlankLine: false);
            }
        }

        if (memories is { Count: > 0 })
        {
            AppendLine(builder);
            AppendLine(builder, "Relevant memories:");
            foreach (var memory in memories)
            {
                AppendLine(builder, $"- [{memory.Category}] {NormalizeSingleLine(memory.Summary)}");
            }
        }

        AppendLine(builder);
        AppendLine(builder, "Task:");
        AppendLine(
            builder,
            "Write a brief, evidence-based nudge (2-3 sentences). " +
            "Reference the current span and today's commitments or goals plainly, without shaming, and suggest one concrete next step.");

        return new LlmRequest(
            Job: LlmJob.Nudge,
            Effort: LlmEffort.Low,
            StablePrefix: BuildStablePrefix(settings, goals),
            Prompt: builder.ToString().TrimEnd('\n'));
    }

    private static string GetToneInstructions(CoachTone tone) => tone switch
    {
        CoachTone.Gentle =>
            "Warm, encouraging, and patient. Lead with what went well, soften the delivery when naming a gap, and suggest one small, manageable next step while staying honest and grounded in evidence.",
        CoachTone.Straight =>
            "Clear, matter-of-fact, and direct. State what happened and how it compares with the user's goals without sugar-coating or harshness, then point to one concrete next step.",
        CoachTone.Blunt =>
            "Candid, crisp, and unsentimental. Skip the cushion, call out avoidance or drift in plain words, hold the user to what they said mattered, and keep it brief. Stay respectful and never cruel.",
        _ =>
            "Clear, matter-of-fact, and direct. State what happened and how it compares with the user's goals without sugar-coating or harshness, then point to one concrete next step."
    };

    private static void AppendGoalsSection(
        StringBuilder builder,
        IReadOnlyList<GoalSummary> goals,
        bool trailingBlankLine = true)
    {
        AppendLine(builder, "Goals this week:");
        if (goals.Count == 0)
        {
            AppendLine(builder, "- No active goals.");
        }
        else
        {
            foreach (var goal in goals)
            {
                var progress = goal.WeeklyHoursTarget is { } target
                    ? string.Format(
                        CultureInfo.InvariantCulture,
                        "{0:0.0}h / {1:0.##}h target",
                        goal.HoursThisWeek,
                        target)
                    : string.Format(
                        CultureInfo.InvariantCulture,
                        "{0:0.0}h this week (no weekly target)",
                        goal.HoursThisWeek);

                AppendLine(builder, $"- {NormalizeSingleLine(goal.Name)} ({goal.Horizon}): {progress}");

                var why = NormalizeSingleLine(goal.Why);
                if (why.Length > 0)
                {
                    AppendLine(builder, $"  Why: \"{why}\"");
                }
            }
        }

        if (trailingBlankLine)
        {
            AppendLine(builder);
        }
    }

    private static void AppendCategoriesSection(
        StringBuilder builder,
        string heading,
        IReadOnlyList<CategoryTotal> categories)
    {
        AppendLine(builder, heading);
        if (categories.Count == 0)
        {
            AppendLine(builder, "- No tracked activity.");
        }
        else
        {
            foreach (var category in categories)
            {
                AppendLine(builder, $"- {category.Category}: {FormatDuration(category.Time)}");
            }
        }

        AppendLine(builder);
    }

    private static void AppendTopActivitiesSection(
        StringBuilder builder,
        IReadOnlyList<(string Activity, TimeSpan Time)> topActivities)
    {
        AppendLine(builder, "Top activities:");
        if (topActivities.Count == 0)
        {
            AppendLine(builder, "- None recorded.");
        }
        else
        {
            foreach (var (activity, time) in topActivities)
            {
                AppendLine(builder, $"- {NormalizeSingleLine(activity)}: {FormatMinutes(time)}");
            }
        }

        AppendLine(builder);
    }

    private static void AppendCommitmentsSection(
        StringBuilder builder,
        IReadOnlyList<Commitment> commitments,
        bool includeDate,
        bool trailingBlankLine = true)
    {
        AppendLine(builder, "Commitments:");
        if (commitments.Count == 0)
        {
            AppendLine(builder, "- None recorded.");
        }
        else
        {
            foreach (var commitment in commitments)
            {
                var datePrefix = includeDate
                    ? $"{commitment.LocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}: "
                    : string.Empty;

                var line = new StringBuilder();
                line.Append("- ").Append(datePrefix).Append('"').Append(NormalizeSingleLine(commitment.Text)).Append('"');
                line.Append(" [status: ").Append(commitment.Status).Append(", source: ").Append(commitment.Source).Append(']');

                var reason = NormalizeSingleLine(commitment.OutcomeReason);
                if (reason.Length > 0)
                {
                    line.Append(" — reason: ").Append(reason);
                }

                var ifThen = NormalizeSingleLine(commitment.IfThenPlan);
                if (ifThen.Length > 0)
                {
                    line.Append(" (if-then: ").Append(ifThen).Append(')');
                }

                AppendLine(builder, line.ToString());
            }
        }

        if (trailingBlankLine)
        {
            AppendLine(builder);
        }
    }

    private static string FormatDuration(TimeSpan time)
    {
        if (time <= TimeSpan.Zero)
        {
            return "0m";
        }

        var totalMinutes = (int)Math.Round(time.TotalMinutes, MidpointRounding.AwayFromZero);
        if (totalMinutes <= 0)
        {
            return "<1m";
        }

        var hours = totalMinutes / 60;
        var minutes = totalMinutes % 60;
        if (hours == 0)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}m", minutes);
        }

        return minutes == 0
            ? string.Format(CultureInfo.InvariantCulture, "{0}h", hours)
            : string.Format(CultureInfo.InvariantCulture, "{0}h {1}m", hours, minutes);
    }

    private static string FormatMinutes(TimeSpan time)
    {
        if (time <= TimeSpan.Zero)
        {
            return "0m";
        }

        var totalMinutes = (int)Math.Round(time.TotalMinutes, MidpointRounding.AwayFromZero);
        return totalMinutes <= 0
            ? "<1m"
            : string.Format(CultureInfo.InvariantCulture, "{0}m", totalMinutes);
    }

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
            : filter.Describe(context.CurrentActivity, context.ActiveWindowTitle);
    }

    private static IEnumerable<string> FilterEvidence(
        Context context,
        IReadOnlyList<string> evidence,
        IPrivacyFilter filter)
    {
        var activeIsExcluded =
            (context.ActiveApplication is not null || !string.IsNullOrWhiteSpace(context.ActiveWindowTitle)) &&
            filter.IsExcluded(context.ActiveApplication ?? context.CurrentActivity, context.ActiveWindowTitle);

        foreach (var item in evidence)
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

    private static void AppendLine(StringBuilder builder, string? text = null)
    {
        if (!string.IsNullOrEmpty(text))
        {
            builder.Append(text);
        }

        builder.Append('\n');
    }

    private static string NormalizeNewlines(string? text) =>
        string.IsNullOrEmpty(text)
            ? string.Empty
            : text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static string NormalizeSingleLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return NormalizeNewlines(text).Replace('\n', ' ').Trim();
    }
}
