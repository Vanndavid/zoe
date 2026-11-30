using System.Globalization;
using System.Text;
using Zoe.AI.Interfaces;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.Reviews;
using Zoe.Domain.Entities;

namespace Zoe.AI.Prompts;

public static partial class PromptBuilder
{
    public const string PeriodReviewDraftSchema =
        """{"type":"object","properties":{"review":{"type":"string"},"trends":{"type":"array","items":{"type":"string"}},"questions":{"type":"array","items":{"type":"string"}},"oneChange":{"type":"object","properties":{"text":{"type":"string"},"why":{"type":"string"}},"required":["text","why"],"additionalProperties":false}},"required":["review","trends","questions","oneChange"],"additionalProperties":false}""";

    public static LlmRequest BuildPeriodReviewDraftRequest(
        UserSettings settings,
        IReadOnlyList<Goal> goals,
        PeriodFacts facts)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(goals);
        ArgumentNullException.ThrowIfNull(facts);

        var periodLabel = PeriodReviewPrompts.GetPeriodLabel(facts.Kind, facts.PeriodStart);
        var periodNoun = facts.Kind == PeriodKind.Quarterly ? "quarter" : "month";

        var builder = new StringBuilder();
        AppendLine(
            builder,
            $"Period: {periodLabel} ({facts.PeriodStart:yyyy-MM-dd} to {facts.PeriodEnd:yyyy-MM-dd})");
        AppendLine(builder);

        AppendLine(builder, "Hours by life area:");
        if (facts.LifeAreas.Count == 0)
        {
            AppendLine(builder, "- None recorded");
        }
        else
        {
            foreach (var area in facts.LifeAreas)
            {
                AppendLine(
                    builder,
                    string.Format(CultureInfo.InvariantCulture, "- {0}: {1:0.0}h", area.LifeArea, area.Time.TotalHours));
            }
        }
        AppendLine(builder);

        AppendLine(builder, "Weekly breakdown (hours per goal and kept rate):");
        foreach (var week in facts.Weeks)
        {
            var keptText = week.KeptRate.Resolved > 0
                ? string.Format(
                    CultureInfo.InvariantCulture,
                    "{0:0}% ({1} kept, {2} partial of {3} resolved)",
                    week.KeptRate.Rate * 100d,
                    week.KeptRate.Kept,
                    week.KeptRate.Partial,
                    week.KeptRate.Resolved)
                : "no resolved commitments";

            var goalSummary = week.Goals.Count > 0
                ? string.Join(
                    ", ",
                    week.Goals.Select(g => string.Format(
                        CultureInfo.InvariantCulture,
                        "{0}: {1:0.0}h",
                        NormalizeSingleLine(g.GoalName),
                        g.Time.TotalHours)))
                : "no goal time";

            AppendLine(builder, $"- {week.WeekStart:yyyy-MM-dd}..{week.WeekEnd:yyyy-MM-dd}: kept {keptText}; {goalSummary}");
        }
        AppendLine(builder);

        if (facts.GoalChanges.Count > 0)
        {
            AppendLine(builder, "Goal changes during the period:");
            foreach (var change in facts.GoalChanges)
            {
                AppendLine(builder, $"- {NormalizeSingleLine(change.GoalName)}: {change.ChangeKind}");
            }
            AppendLine(builder);
        }

        if (facts.WeeklyChanges.Count > 0)
        {
            AppendLine(builder, "Weekly review changes and outcomes:");
            foreach (var change in facts.WeeklyChanges)
            {
                var outcomeText = change.OutcomeStatus is { } status
                    ? $" ({status}{(string.IsNullOrWhiteSpace(change.OutcomeReason) ? string.Empty : $": {NormalizeSingleLine(change.OutcomeReason)}")})"
                    : string.Empty;
                AppendLine(builder, $"- {change.WeekStart:yyyy-MM-dd}: {NormalizeSingleLine(change.ChangeText)}{outcomeText}");
            }
            AppendLine(builder);
        }

        if (facts.TopMemories.Count > 0)
        {
            AppendLine(builder, "Top memories:");
            foreach (var memory in facts.TopMemories)
            {
                var statement = NormalizeSingleLine(memory.Statement);
                if (statement.Length > 0)
                {
                    AppendLine(builder, $"- {statement}");
                }
            }
            AppendLine(builder);
        }

        AppendLine(builder, "Task:");
        AppendLine(
            builder,
            $"Step back and write a grounded {periodNoun}ly life review based strictly on the facts above. " +
            "Highlight balance across life areas, goal progress over time, trends in commitments kept, and what carried over from weekly reviews. " +
            $"Respond as JSON matching the schema: " +
            "\"review\" (concise, evidence-grounded summary), " +
            "\"trends\" (list of notable multi-week trends backed by the numbers), " +
            "\"questions\" (1 to 3 reflective questions), " +
            $"and \"oneChange\" ({{\"text\": one concrete change for next {periodNoun}, \"why\": brief evidence-grounded reason}}).");

        return new LlmRequest(
            Job: LlmJob.PeriodReview,
            Effort: LlmEffort.High,
            StablePrefix: BuildStablePrefix(settings, goals),
            Prompt: builder.ToString().TrimEnd('\n'),
            JsonSchema: PeriodReviewDraftSchema);
    }
}
