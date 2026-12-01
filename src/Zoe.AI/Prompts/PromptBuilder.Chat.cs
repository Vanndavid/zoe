using Zoe.Domain.Entities;

namespace Zoe.AI.Prompts;

public static partial class PromptBuilder
{
    public const string ChatSystemInstructions =
        "You are chatting with the user inside Zoe. Use the available read-only tools to look up their goals, tracked time, activity spans, commitments, reflections, journal entries, and long-term memories before making factual claims. " +
        "Cite exact dates, hours, counts, and journal entries from tool results, and say plainly when data is missing instead of guessing. " +
        "Never pretend a change has already been applied: when suggesting a goal update, a new commitment, or moving a commitment, call the matching proposal tool and explain that it is waiting for the user to confirm.";

    public static string BuildChatSystemPrompt(UserSettings settings, IReadOnlyList<Goal> goals)
    {
        var stablePrefix = BuildStablePrefix(settings, goals);
        return $"{stablePrefix}\n\n{ChatSystemInstructions}";
    }
}
