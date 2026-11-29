using System.Globalization;
using System.Text;
using Zoe.AI.Interfaces;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.Reviews;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.AI.Prompts;

public static partial class PromptBuilder
{
    public const string WeeklyReviewDraftSchema =
        """{"type":"object","properties":{"review":{"type":"string"},"wins":{"type":"array","items":{"type":"string"}},"oneChange":{"type":"object","properties":{"text":{"type":"string"},"why":{"type":"string"}},"required":["text","why"],"additionalProperties":false},"questions":{"type":"array","items":{"type":"string"}}},"required":["review","wins","oneChange","questions"],"additionalProperties":false}""";

    private static readonly DayOfWeek[] WeeklyReviewWeekdayOrder =
    [
        DayOfWeek.Monday,
        DayOfWeek.Tuesday,
        DayOfWeek.Wednesday,
        DayOfWeek.Thursday,
        DayOfWeek.Friday,
        DayOfWeek.Saturday,
        DayOfWeek.Sunday
    ];

    private static readonly string[] WeeklyReviewTimeBucketOrder =
    [
        WeeklyReviewService.MorningBucket,
        WeeklyReviewService.AfternoonBucket,
        WeeklyReviewService.EveningBucket
    ];

    public static LlmRequest BuildWeeklyReviewDraftRequest(
        UserSettings settings,
        IReadOnlyList<Goal> goals,
        CoachingContext context,
        WeeklyFacts facts)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(goals);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(facts);

        var goalNamesById = goals.ToDictionary(goal => goal.Id, goal => NormalizeSingleLine(goal.Name));
        foreach (var goal in facts.Goals)
        {
            if (!string.IsNullOrWhiteSpace(goal.GoalName))
            {
                goalNamesById[goal.GoalId] = NormalizeSingleLine(goal.GoalName);
            }
        }

        var builder = new StringBuilder();
        AppendLine(
            builder,
            $"Week: {context.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} to {context.To.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        AppendLine(builder);

        AppendGoalsSection(builder, context.Goals);
        AppendCategoriesSection(builder, "Time by category this week:", context.Categories);
        AppendTopActivitiesSection(builder, context.TopActivities);
        AppendCommitmentsSection(builder, context.Commitments, includeDate: true);
        AppendWeeklyFactsSection(builder, facts, goalNamesById);

        AppendLine(builder, "Task:");
        AppendLine(
            builder,
            "Write a grounded weekly review based strictly on the facts and evidence above. " +
            "Compare weekly hours against each goal's target, call out concrete wins and commitment patterns plainly without shaming, quote the user's \"why\" where it fits, and propose exactly one concrete, actionable change for next week. " +
            "Respond as JSON matching the schema: " +
            "\"review\" (at most 250 words), " +
            "\"wins\" (list of concrete wins backed by the week's evidence), " +
            "\"oneChange\" ({\"text\": one concrete commitment for next week, \"why\": brief reason grounded in this week's patterns}), " +
            "and \"questions\" (1 to 2 specific reflection questions for the user).");

        return new LlmRequest(
            Job: LlmJob.WeeklyReview,
            Effort: LlmEffort.High,
            StablePrefix: BuildStablePrefix(settings, goals),
            Prompt: builder.ToString().TrimEnd('\n'),
            JsonSchema: WeeklyReviewDraftSchema);
    }

    private static void AppendWeeklyFactsSection(
        StringBuilder builder,
        WeeklyFacts facts,
        IReadOnlyDictionary<Guid, string> goalNamesById)
    {
        AppendLine(builder, "Weekly facts:");

        var kept = facts.Outcomes.GetValueOrDefault(CommitmentStatus.Kept);
        var partial = facts.Outcomes.GetValueOrDefault(CommitmentStatus.Partial);
        var missed = facts.Outcomes.GetValueOrDefault(CommitmentStatus.Missed);
        var renegotiated = facts.Outcomes.GetValueOrDefault(CommitmentStatus.Renegotiated);
        var noAnswer = facts.Outcomes.GetValueOrDefault(CommitmentStatus.NoAnswer);

        AppendLine(
            builder,
            string.Format(
                CultureInfo.InvariantCulture,
                "- Outcomes: {0} kept, {1} partial, {2} missed, {3} renegotiated, {4} no answer",
                kept,
                partial,
                missed,
                renegotiated,
                noAnswer));

        if (facts.KeptRate.Resolved > 0)
        {
            AppendLine(
                builder,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "- Kept rate: {0:0}% ({1} kept, {2} partial of {3} resolved)",
                    facts.KeptRate.Rate * 100d,
                    facts.KeptRate.Kept,
                    facts.KeptRate.Partial,
                    facts.KeptRate.Resolved));
        }
        else
        {
            AppendLine(builder, "- Kept rate: no resolved commitments");
        }

        var atRiskText = facts.Streak.AtRisk ? " (at risk)" : string.Empty;
        AppendLine(
            builder,
            string.Format(
                CultureInfo.InvariantCulture,
                "- Streak: {0} days{1}; silent days this week: {2}",
                facts.Streak.Days,
                atRiskText,
                facts.SilentDays));

        if (facts.BestDay is { } bestDay)
        {
            AppendLine(
                builder,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "- Best day: {0} ({1})",
                    bestDay.DayOfWeek,
                    bestDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        }

        var weekdayParts = WeeklyReviewWeekdayOrder
            .Where(day => facts.MissesByWeekday.TryGetValue(day, out var count) && count > 0)
            .Select(day => string.Format(CultureInfo.InvariantCulture, "{0}: {1}", day, facts.MissesByWeekday[day]))
            .ToList();
        if (weekdayParts.Count > 0)
        {
            AppendLine(builder, $"- Misses by weekday: {string.Join(", ", weekdayParts)}");
        }

        var timeParts = WeeklyReviewTimeBucketOrder
            .Where(bucket => facts.MissesByTimeOfDay.TryGetValue(bucket, out var count) && count > 0)
            .Select(bucket => string.Format(CultureInfo.InvariantCulture, "{0}: {1}", bucket, facts.MissesByTimeOfDay[bucket]))
            .ToList();
        if (timeParts.Count > 0)
        {
            AppendLine(builder, $"- Misses by due time: {string.Join(", ", timeParts)}");
        }

        var goalParts = facts.MissesByGoal
            .Where(pair => pair.Value > 0)
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => goalNamesById.GetValueOrDefault(pair.Key, pair.Key.ToString()), StringComparer.OrdinalIgnoreCase)
            .Select(pair => string.Format(
                CultureInfo.InvariantCulture,
                "{0}: {1}",
                goalNamesById.GetValueOrDefault(pair.Key, pair.Key.ToString()),
                pair.Value))
            .ToList();
        if (goalParts.Count > 0)
        {
            AppendLine(builder, $"- Misses by goal: {string.Join(", ", goalParts)}");
        }

        if (facts.Reasons.Count > 0)
        {
            AppendLine(builder, "- User reasons:");
            foreach (var reason in facts.Reasons)
            {
                var normalized = NormalizeSingleLine(reason);
                if (normalized.Length > 0)
                {
                    AppendLine(builder, $"  - {normalized}");
                }
            }
        }

        AppendLine(builder);

        foreach (var (name, text) in facts.Sections)
        {
            var normalizedName = NormalizeSingleLine(name);
            var normalizedText = NormalizeNewlines(text).Trim();
            if (normalizedName.Length == 0 || normalizedText.Length == 0)
            {
                continue;
            }

            AppendLine(builder, $"{normalizedName}:");
            AppendLine(builder, normalizedText);
            AppendLine(builder);
        }
    }
}
