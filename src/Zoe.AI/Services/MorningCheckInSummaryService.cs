using Zoe.AI.Interfaces;
using Zoe.AI.Prompts;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;

namespace Zoe.AI.Services;

public sealed class MorningCheckInSummaryService : IMorningCheckInSummaryService
{
    public const int MaxLines = 3;
    public const int MaxCharacters = 200;

    private readonly ICoachingContextBuilder _coachingContextBuilder;
    private readonly IGoalRepository _goalRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly ILlmClient _llmClient;

    public MorningCheckInSummaryService(
        ICoachingContextBuilder coachingContextBuilder,
        IGoalRepository goalRepository,
        ISettingsRepository settingsRepository,
        ILlmClient llmClient)
    {
        _coachingContextBuilder = coachingContextBuilder ?? throw new ArgumentNullException(nameof(coachingContextBuilder));
        _goalRepository = goalRepository ?? throw new ArgumentNullException(nameof(goalRepository));
        _settingsRepository = settingsRepository ?? throw new ArgumentNullException(nameof(settingsRepository));
        _llmClient = llmClient ?? throw new ArgumentNullException(nameof(llmClient));
    }

    public async Task<IReadOnlyList<string>?> BuildYesterdaySummaryAsync(
        DateOnly previousCheckInDay,
        CancellationToken ct = default)
    {
        var settings = await _settingsRepository.GetAsync(ct) ?? new UserSettings();
        var goals = await _goalRepository.GetAllAsync(ct);
        var context = await _coachingContextBuilder.ForDayAsync(previousCheckInDay, ct);

        var request = PromptBuilder.BuildMorningCheckInRequest(settings, goals, context);
        var response = await _llmClient.CompleteAsync(request, ct);

        if (response.IsFallback || string.IsNullOrWhiteSpace(response.Text))
        {
            return null;
        }

        return FormatSummaryLines(response.Text);
    }

    internal static IReadOnlyList<string>? FormatSummaryLines(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var rawLines = text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Take(MaxLines)
            .ToList();

        if (rawLines.Count == 0)
        {
            return null;
        }

        var result = new List<string>(rawLines.Count);
        var remaining = MaxCharacters;

        for (var i = 0; i < rawLines.Count; i++)
        {
            if (i > 0)
            {
                // Account for the newline separator when enforcing total character budget.
                remaining -= 1;
            }

            if (remaining <= 0)
            {
                break;
            }

            var line = rawLines[i];
            if (line.Length <= remaining)
            {
                result.Add(line);
                remaining -= line.Length;
                continue;
            }

            var truncated = TruncateLine(line, remaining);
            if (!string.IsNullOrWhiteSpace(truncated))
            {
                result.Add(truncated);
            }

            break;
        }

        return result.Count == 0 ? null : result;
    }

    private static string TruncateLine(string line, int maxLength)
    {
        if (maxLength <= 0)
        {
            return string.Empty;
        }

        if (line.Length <= maxLength)
        {
            return line;
        }

        if (maxLength == 1)
        {
            return "…";
        }

        var slice = line[..(maxLength - 1)].TrimEnd();
        if (slice.Length == 0)
        {
            return line[..maxLength];
        }

        // Prefer breaking at the last space when it keeps most of the line intact.
        var lastSpace = slice.LastIndexOf(' ');
        if (lastSpace >= slice.Length / 2)
        {
            var candidate = slice[..lastSpace].TrimEnd();
            if (candidate.Length > 0)
            {
                slice = candidate;
            }
        }

        return slice + "…";
    }
}
