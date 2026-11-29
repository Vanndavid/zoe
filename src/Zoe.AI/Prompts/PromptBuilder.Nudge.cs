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
    private const double NudgeWindowMinutes = 15.0;

    public static LlmRequest BuildNudgeRequest(
        UserSettings settings,
        IReadOnlyList<Goal> goals,
        Intervention decision,
        Context context,
        ActivitySpan? currentSpan,
        CoachingContext? todayContext = null,
        IReadOnlyList<Memory>? memories = null,
        IPrivacyFilter? privacyFilter = null,
        Commitment? commitment = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(goals);
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentNullException.ThrowIfNull(context);

        var filter = privacyFilter ?? PrivacyFilter.CreateDefault();
        var effectiveSpan = currentSpan ?? context.CurrentSpan;
        var targetCommitment = commitment ?? ResolveNudgeCommitment(decision, context, todayContext);
        var builder = new StringBuilder();

        if (targetCommitment is not null)
        {
            var driftedMinutes = CalculateDriftedMinutes(context.RecentAlignedShare);
            AppendLine(builder, "Today's commitment:");
            AppendLine(builder, $"- Commitment: \"{NormalizeSingleLine(targetCommitment.Text)}\"");
            AppendLine(
                builder,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "- Minutes drifted: {0} of the last 15 active minutes",
                    driftedMinutes));

            var ifThenPlan = NormalizeSingleLine(targetCommitment.IfThenPlan);
            if (ifThenPlan.Length > 0)
            {
                AppendLine(builder, $"- If-then plan: {ifThenPlan}");
            }

            AppendLine(builder);
        }

        AppendLine(builder, "Current activity:");
        if (effectiveSpan is not null)
        {
            if (effectiveSpan.Kind == SpanKind.Idle)
            {
                AppendLine(builder, $"- Current span: Idle ({FormatMinutes(effectiveSpan.Duration)})");
            }
            else
            {
                var described = filter.Describe(effectiveSpan.Application ?? string.Empty, effectiveSpan.WindowTitle);
                var label = string.IsNullOrWhiteSpace(described) ? "Unknown" : described;
                var category = ActivityCategories.Of(effectiveSpan);
                AppendLine(builder, $"- Current span: {label} ({FormatMinutes(effectiveSpan.Duration)}, category: {category})");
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
                AppendLine(builder, $"- [{memory.Category}] {NormalizeSingleLine(memory.Statement)}");
            }
        }

        AppendLine(builder);
        AppendLine(builder, "Task:");
        AppendLine(
            builder,
            targetCommitment is not null
                ? "Write a brief, evidence-based nudge (2-3 sentences). " +
                  "Quote the user's commitment in their own words, name the current activity and drift plainly without shaming, " +
                  "and suggest one concrete next step (using their if-then plan if one is set)."
                : "Write a brief, evidence-based nudge (2-3 sentences). " +
                  "Reference the current span and today's commitments or goals plainly, without shaming, and suggest one concrete next step.");

        return new LlmRequest(
            Job: LlmJob.Nudge,
            Effort: LlmEffort.Low,
            StablePrefix: BuildStablePrefix(settings, goals),
            Prompt: builder.ToString().TrimEnd('\n'));
    }

    public static string BuildNudgeFallback(
        Commitment commitment,
        ActivitySpan? currentSpan,
        Context context,
        IPrivacyFilter? privacyFilter = null)
    {
        ArgumentNullException.ThrowIfNull(commitment);
        ArgumentNullException.ThrowIfNull(context);

        var filter = privacyFilter ?? PrivacyFilter.CreateDefault();
        var text = NormalizeSingleLine(commitment.Text);
        var activity = DescribeNudgeActivity(currentSpan ?? context.CurrentSpan, context, filter);

        return $"You said: \u201C{text}\u201D. The last 15 minutes went to {activity}. Back to it?";
    }

    public static int CalculateDriftedMinutes(double recentAlignedShare)
    {
        var clamped = Math.Clamp(recentAlignedShare, 0.0, 1.0);
        return (int)Math.Round((1.0 - clamped) * NudgeWindowMinutes, MidpointRounding.AwayFromZero);
    }

    internal static Commitment? ResolveNudgeCommitment(
        Intervention decision,
        Context context,
        CoachingContext? todayContext = null)
    {
        if (decision.CommitmentId is { } commitmentId)
        {
            var byId = context.TodayOpenCommitments.FirstOrDefault(c => c.Id == commitmentId)
                ?? todayContext?.Commitments.FirstOrDefault(c => c.Id == commitmentId);
            if (byId is not null)
            {
                return byId;
            }
        }

        return context.TodayOpenCommitments.FirstOrDefault(c => c.Status == CommitmentStatus.Open)
            ?? todayContext?.Commitments.FirstOrDefault(c => c.Status == CommitmentStatus.Open);
    }

    private static string DescribeNudgeActivity(
        ActivitySpan? currentSpan,
        Context context,
        IPrivacyFilter filter)
    {
        if (currentSpan is not null)
        {
            if (currentSpan.Kind == SpanKind.Idle)
            {
                return "Idle";
            }

            var described = filter.Describe(currentSpan.Application ?? string.Empty, currentSpan.WindowTitle);
            return string.IsNullOrWhiteSpace(described) ? "Unknown" : described;
        }

        var fromContext = DescribeContextActivity(context, filter);
        return string.IsNullOrWhiteSpace(fromContext) ? "Unknown" : fromContext;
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
}
