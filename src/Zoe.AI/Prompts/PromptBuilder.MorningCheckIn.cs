using System.Globalization;
using System.Text;
using Zoe.AI.Interfaces;
using Zoe.Domain.Entities;

namespace Zoe.AI.Prompts;

public sealed record WeekdayCapacity(
    DayOfWeek DayOfWeek,
    TimeSpan AverageActiveTime,
    int SampleDays);

public static partial class PromptBuilder
{
    public const string CommitmentCheckJsonSchema =
        """{"type":"object","properties":{"verdict":{"type":"string","enum":["ok","vague","overloaded"]},"suggestion":{"type":"string"},"ifThen":{"type":["string","null"]}},"required":["verdict","suggestion","ifThen"],"additionalProperties":false}""";

    public static LlmRequest BuildMorningCheckInRequest(
        UserSettings settings,
        IReadOnlyList<Goal> goals,
        CoachingContext previousDayContext)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(goals);
        ArgumentNullException.ThrowIfNull(previousDayContext);

        var builder = new StringBuilder();
        AppendLine(
            builder,
            $"Previous check-in day: {previousDayContext.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} ({previousDayContext.From.DayOfWeek})");
        AppendLine(builder);

        AppendGoalsSection(builder, previousDayContext.Goals);
        AppendCategoriesSection(builder, "Time by category on that day:", previousDayContext.Categories);
        AppendTopActivitiesSection(builder, previousDayContext.TopActivities);
        AppendCommitmentsSection(builder, previousDayContext.Commitments, includeDate: false);

        AppendLine(builder, "Task:");
        AppendLine(
            builder,
            "Write 'yesterday in three lines' as the body of the user's morning check-in notification, grounded strictly in the data above. " +
            "Use at most 3 short lines and at most 200 characters total (including newlines). Plain text only, no markdown. " +
            "Name concrete evidence from the previous check-in day and any commitment outcome (framing a miss around never missing twice), then invite today's one thing.");

        return new LlmRequest(
            Job: LlmJob.MorningCheckIn,
            Effort: LlmEffort.Low,
            StablePrefix: BuildStablePrefix(settings, goals),
            Prompt: builder.ToString().TrimEnd('\n'));
    }

    public static LlmRequest BuildCommitmentCheckRequest(
        UserSettings settings,
        IReadOnlyList<Goal> goals,
        Commitment commitment,
        IReadOnlyList<Commitment> otherCommitmentsToday,
        WeekdayCapacity? capacity)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(goals);
        ArgumentNullException.ThrowIfNull(commitment);
        ArgumentNullException.ThrowIfNull(otherCommitmentsToday);

        var builder = new StringBuilder();
        AppendLine(
            builder,
            $"Date: {commitment.LocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} ({commitment.LocalDate.DayOfWeek})");
        AppendLine(builder);

        AppendLine(builder, "New commitment:");
        AppendLine(builder, $"- \"{NormalizeSingleLine(commitment.Text)}\"");
        if (commitment.GoalId is { } goalId)
        {
            var linkedGoal = goals.FirstOrDefault(goal => goal.Id == goalId);
            if (linkedGoal is not null)
            {
                AppendLine(builder, $"- Linked goal: {NormalizeSingleLine(linkedGoal.Name)}");
            }
        }

        if (commitment.TargetMinutes is { } targetMinutes and > 0)
        {
            AppendLine(builder, $"- Target time: {FormatDuration(TimeSpan.FromMinutes(targetMinutes))}");
        }

        AppendLine(builder);

        AppendLine(builder, "Other commitments already set for today:");
        if (otherCommitmentsToday.Count == 0)
        {
            AppendLine(builder, "- None.");
        }
        else
        {
            foreach (var other in otherCommitmentsToday)
            {
                var line = new StringBuilder();
                line.Append("- \"").Append(NormalizeSingleLine(other.Text)).Append('"');
                line.Append(" [status: ").Append(other.Status).Append(']');
                if (other.TargetMinutes is { } otherMinutes and > 0)
                {
                    line.Append(" (target: ").Append(FormatDuration(TimeSpan.FromMinutes(otherMinutes))).Append(')');
                }

                AppendLine(builder, line.ToString());
            }
        }

        AppendLine(builder);

        AppendLine(builder, $"Typical {commitment.LocalDate.DayOfWeek} capacity:");
        if (capacity is not null)
        {
            AppendLine(
                builder,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "- Average active time on {0}s over the last 4 weeks ({1} recorded days): {2}.",
                    capacity.DayOfWeek,
                    capacity.SampleDays,
                    FormatDuration(capacity.AverageActiveTime)));
        }
        else
        {
            AppendLine(
                builder,
                $"- Not enough {commitment.LocalDate.DayOfWeek} history yet (fewer than 2 recorded days in the last 4 weeks); do not assume a historical time limit.");
        }

        AppendLine(builder);

        AppendLine(builder, "Task:");
        AppendLine(
            builder,
            "Evaluate the new commitment for clarity and realism, taking today's other commitments and typical capacity (when available) into account. " +
            "Return JSON matching the schema: " +
            "verdict is \"ok\" if the commitment is concrete and realistic, " +
            "\"vague\" if it lacks a clear finish line or observable output, or " +
            "\"overloaded\" if it packs too much into the day alongside today's other commitments or typical capacity. " +
            "When verdict is \"vague\" or \"overloaded\", write a sharper, realistic \"suggestion\" (one concise sentence) and optionally a practical \"ifThen\" plan (e.g. \"If X happens, I will Y\") or null. " +
            "When verdict is \"ok\", set \"suggestion\" to \"\" and \"ifThen\" to null.");

        return new LlmRequest(
            Job: LlmJob.CommitmentCheck,
            Effort: LlmEffort.Low,
            StablePrefix: BuildStablePrefix(settings, goals),
            Prompt: builder.ToString().TrimEnd('\n'),
            JsonSchema: CommitmentCheckJsonSchema);
    }
}
