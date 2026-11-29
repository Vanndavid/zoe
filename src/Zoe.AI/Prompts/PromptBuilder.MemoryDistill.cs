using System.Globalization;
using System.Text;
using Zoe.AI.Interfaces;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;

namespace Zoe.AI.Prompts;

public static partial class PromptBuilder
{
    public const string MemoryDistillJsonSchema =
        """{"type":"object","properties":{"upserts":{"type":"array","items":{"type":"object","properties":{"id":{"type":["string","null"]},"statement":{"type":"string"},"category":{"type":"string"},"evidence":{"type":"array","items":{"type":"string"}},"confidence":{"type":"number"}},"required":["id","statement","category","evidence","confidence"],"additionalProperties":false}},"retire":{"type":"array","items":{"type":"string"}}},"required":["upserts","retire"],"additionalProperties":false}""";

    public static LlmRequest BuildMemoryDistillRequest(
        UserSettings settings,
        IReadOnlyList<Goal> goals,
        DateOnly weekStart,
        WeekProgress weekProgress,
        IReadOnlyList<Reflection> reflections,
        IReadOnlyList<Commitment> commitments,
        IReadOnlyList<Memory> existingMemories,
        IReadOnlyList<(string Name, string Description)> sourceDescriptions,
        int tombstoneCount = 0)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(goals);
        ArgumentNullException.ThrowIfNull(weekProgress);
        ArgumentNullException.ThrowIfNull(reflections);
        ArgumentNullException.ThrowIfNull(commitments);
        ArgumentNullException.ThrowIfNull(existingMemories);
        ArgumentNullException.ThrowIfNull(sourceDescriptions);

        var weekEnd = weekStart.AddDays(6);
        var builder = new StringBuilder();

        AppendLine(
            builder,
            $"Week: {weekStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} to {weekEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        AppendLine(builder);

        AppendLine(builder, "Goal progress this week:");
        if (weekProgress.Goals.Count == 0)
        {
            AppendLine(builder, "- No goal-linked time recorded.");
        }
        else
        {
            foreach (var goal in weekProgress.Goals)
            {
                var progress = goal.WeeklyHoursTarget is { } target
                    ? string.Format(
                        CultureInfo.InvariantCulture,
                        "{0:0.0}h / {1:0.##}h target",
                        goal.Time.TotalHours,
                        target)
                    : string.Format(
                        CultureInfo.InvariantCulture,
                        "{0:0.0}h (no weekly target)",
                        goal.Time.TotalHours);

                AppendLine(builder, $"- {NormalizeSingleLine(goal.GoalName)}: {progress}");
            }
        }

        AppendLine(builder);
        AppendCategoriesSection(builder, "Time by category this week:", weekProgress.Categories);

        AppendLine(builder, "Commitments this week:");
        if (commitments.Count == 0)
        {
            AppendLine(builder, "- None recorded.");
        }
        else
        {
            foreach (var commitment in commitments
                .OrderBy(item => item.LocalDate)
                .ThenBy(item => item.CreatedAt)
                .ThenBy(item => item.Id))
            {
                var line = new StringBuilder();
                line.Append("- [commitment:").Append(commitment.Id).Append("] ");
                line.Append(commitment.LocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(": ");
                line.Append('"').Append(NormalizeSingleLine(commitment.Text)).Append('"');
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

        AppendLine(builder);
        AppendLine(builder, "Reflections this week:");
        if (reflections.Count == 0)
        {
            AppendLine(builder, "- None recorded.");
        }
        else
        {
            foreach (var reflection in reflections
                .OrderBy(item => item.LocalDate)
                .ThenBy(item => item.CreatedAt)
                .ThenBy(item => item.Id))
            {
                AppendLine(
                    builder,
                    $"- [reflection:{reflection.Id}] {reflection.LocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} ({reflection.Kind}):");
                var prompt = NormalizeSingleLine(reflection.Prompt);
                if (prompt.Length > 0)
                {
                    AppendLine(builder, $"  Prompt: {prompt}");
                }

                var text = NormalizeNewlines(reflection.Text).Trim();
                if (text.Length > 0)
                {
                    AppendLine(builder, $"  Text: {text}");
                }
            }
        }

        if (sourceDescriptions.Count > 0)
        {
            AppendLine(builder);
            AppendLine(builder, "Additional weekly sources:");
            foreach (var (name, description) in sourceDescriptions)
            {
                var trimmedDescription = NormalizeNewlines(description).Trim();
                if (trimmedDescription.Length == 0)
                {
                    continue;
                }

                AppendLine(builder, $"### {NormalizeSingleLine(name)}");
                AppendLine(builder, trimmedDescription);
            }
        }

        AppendLine(builder);
        AppendLine(builder, "Existing memories:");
        if (existingMemories.Count == 0)
        {
            AppendLine(builder, "- None yet.");
        }
        else
        {
            foreach (var memory in existingMemories
                .OrderByDescending(item => item.Confidence)
                .ThenByDescending(item => item.LastConfirmedAt)
                .ThenBy(item => item.Id))
            {
                var editedTag = memory.IsUserEdited ? ", user-edited" : string.Empty;
                AppendLine(
                    builder,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "- [id: {0}] [{1}, confidence: {2:0.00}{3}] {4}",
                        memory.Id,
                        NormalizeSingleLine(memory.Category),
                        memory.Confidence,
                        editedTag,
                        NormalizeSingleLine(memory.Statement)));

                if (memory.Evidence.Count > 0)
                {
                    AppendLine(builder, $"  Evidence: {string.Join(", ", memory.Evidence)}");
                }
            }
        }

        if (tombstoneCount > 0)
        {
            AppendLine(builder);
            AppendLine(
                builder,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Deleted memories: the user has explicitly deleted {0} previous memory statement(s). Do not re-create deleted memories; only propose genuinely well-evidenced current insights.",
                    tombstoneCount));
        }

        AppendLine(builder);
        AppendLine(builder, "Task:");
        AppendLine(
            builder,
            "Distill durable, evidence-backed memories about the user from this week's reflections, commitments, goal progress, and additional sources. " +
            "Each memory must be concise, factual, and grounded directly in the evidence above (never invent facts). " +
            "Use a short free-text category such as \"pattern\", \"preference\", \"obstacle\", or \"strength\". " +
            "Populate \"evidence\" with references in the form \"reflection:<id>\", \"commitment:<id>\", or \"stat:<concise metric>\". " +
            "Set \"confidence\" between 0 and 1 reflecting how strongly the evidence supports the statement. " +
            "To confirm or refine an existing memory, include its \"id\" in \"upserts\" (for memories marked user-edited, preserve the user's statement and only confirm or raise confidence). " +
            "To add a new memory, set \"id\" to null. " +
            "To retire an existing memory that is contradicted or no longer relevant, add its \"id\" to \"retire\". " +
            "Respond as JSON matching the schema.");

        return new LlmRequest(
            Job: LlmJob.MemoryDistill,
            Effort: LlmEffort.High,
            StablePrefix: BuildStablePrefix(settings, goals),
            Prompt: builder.ToString().TrimEnd('\n'),
            JsonSchema: MemoryDistillJsonSchema,
            MaxTokens: 3000);
    }
}
