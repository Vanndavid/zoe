using System.Globalization;
using System.Text;
using Zoe.AI.Interfaces;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;

namespace Zoe.AI.Prompts;

public static partial class PromptBuilder
{
    public const string EveningReflectionDraftSchema =
        """{"type":"object","properties":{"draft":{"type":"string"},"questions":{"type":"array","items":{"type":"string"}}},"required":["draft","questions"],"additionalProperties":false}""";

    public const string CommitmentExtractionSchema =
        """{"type":"object","properties":{"commitments":{"type":"array","items":{"type":"object","properties":{"text":{"type":"string"},"goalName":{"type":["string","null"]}},"required":["text","goalName"],"additionalProperties":false}}},"required":["commitments"],"additionalProperties":false}""";

    public static LlmRequest BuildEveningReflectionDraftRequest(
        UserSettings settings,
        IReadOnlyList<Goal> goals,
        CoachingContext context,
        IReadOnlyDictionary<Guid, CommitmentEvidence>? evidenceByCommitmentId = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(goals);
        ArgumentNullException.ThrowIfNull(context);

        var goalNamesById = goals.ToDictionary(goal => goal.Id, goal => NormalizeSingleLine(goal.Name));
        var builder = new StringBuilder();
        AppendLine(builder, $"Date: {context.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        AppendLine(builder);

        AppendGoalsSection(builder, context.Goals);
        AppendCategoriesSection(builder, "Time by category today:", context.Categories);
        AppendTopActivitiesSection(builder, context.TopActivities);
        AppendCommitmentsWithEvidenceSection(builder, context.Commitments, goalNamesById, evidenceByCommitmentId);

        AppendLine(builder, "Task:");
        AppendLine(
            builder,
            "Draft a concise evening reflection (at most 120 words) grounded strictly in today's evidence, commitment outcomes, reasons, and observed time. " +
            "Name concrete wins and gaps plainly without shaming, quote the user's \"why\" where it fits, and frame any miss around never missing twice. " +
            "Then write 1 to 2 specific, grounded reflection questions for the user to answer. " +
            "Respond as JSON matching the schema with \"draft\" (<= 120 words) and \"questions\" (1 to 2 strings).");

        return new LlmRequest(
            Job: LlmJob.EveningReflection,
            Effort: LlmEffort.Medium,
            StablePrefix: BuildStablePrefix(settings, goals),
            Prompt: builder.ToString().TrimEnd('\n'),
            JsonSchema: EveningReflectionDraftSchema);
    }

    public static LlmRequest BuildCommitmentExtractionRequest(
        UserSettings settings,
        IReadOnlyList<Goal> goals,
        DateOnly date,
        IReadOnlyList<(string Question, string Answer)> answers)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(goals);
        ArgumentNullException.ThrowIfNull(answers);

        var builder = new StringBuilder();
        AppendLine(builder, $"Date: {date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        AppendLine(builder);

        var activeGoalNames = goals
            .Where(goal => goal.IsActive)
            .OrderBy(goal => goal.Priority)
            .ThenBy(goal => goal.CreatedAt)
            .ThenBy(goal => goal.Id)
            .Select(goal => NormalizeSingleLine(goal.Name))
            .Where(name => name.Length > 0)
            .ToList();

        AppendLine(builder, "Active goal names (use an exact name only when a commitment clearly belongs to that goal; otherwise null):");
        if (activeGoalNames.Count == 0)
        {
            AppendLine(builder, "- None.");
        }
        else
        {
            foreach (var name in activeGoalNames)
            {
                AppendLine(builder, $"- {name}");
            }
        }

        AppendLine(builder);
        AppendLine(builder, "Evening reflection answers:");
        foreach (var (question, answer) in answers)
        {
            var normalizedAnswer = NormalizeNewlines(answer).Trim();
            if (normalizedAnswer.Length == 0)
            {
                continue;
            }

            var normalizedQuestion = NormalizeSingleLine(question);
            if (normalizedQuestion.Length > 0)
            {
                AppendLine(builder, $"Q: {normalizedQuestion}");
            }

            AppendLine(builder, $"A: {normalizedAnswer}");
            AppendLine(builder);
        }

        AppendLine(builder, "Task:");
        AppendLine(
            builder,
            "Extract 0 to 3 concrete commitments for the next check-in day that the user explicitly stated or clearly intends from the answers above. " +
            "Do not invent commitments that aren't in the user's answers; return an empty list when none are present. " +
            "For each item, write concise actionable \"text\" and set \"goalName\" to the exact matching active goal name or null.");

        return new LlmRequest(
            Job: LlmJob.EveningReflection,
            Effort: LlmEffort.Low,
            StablePrefix: BuildStablePrefix(settings, goals),
            Prompt: builder.ToString().TrimEnd('\n'),
            JsonSchema: CommitmentExtractionSchema);
    }

    private static void AppendCommitmentsWithEvidenceSection(
        StringBuilder builder,
        IReadOnlyList<Commitment> commitments,
        IReadOnlyDictionary<Guid, string> goalNamesById,
        IReadOnlyDictionary<Guid, CommitmentEvidence>? evidenceByCommitmentId)
    {
        AppendLine(builder, "Commitments today:");
        if (commitments.Count == 0)
        {
            AppendLine(builder, "- None recorded.");
        }
        else
        {
            foreach (var commitment in commitments)
            {
                var line = new StringBuilder();
                line.Append("- \"").Append(NormalizeSingleLine(commitment.Text)).Append('"');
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

                if (evidenceByCommitmentId is not null &&
                    evidenceByCommitmentId.TryGetValue(commitment.Id, out var evidence))
                {
                    var goalLabel = commitment.GoalId is { } goalId &&
                        goalNamesById.TryGetValue(goalId, out var name) &&
                        name.Length > 0
                        ? $" on \"{name}\""
                        : string.Empty;

                    var targetPart = evidence.TargetMinutes is { } targetMinutes
                        ? $" (target: {FormatDuration(TimeSpan.FromMinutes(targetMinutes))})"
                        : string.Empty;

                    AppendLine(builder, $"  Evidence: observed {FormatDuration(evidence.Observed)}{goalLabel}{targetPart}");
                }
            }
        }

        AppendLine(builder);
    }
}
