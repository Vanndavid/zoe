using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Zoe.AI.Interfaces;
using Zoe.AI.Prompts;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.Reviews;
using Zoe.Application.Time;
using Zoe.Domain.Entities;

namespace Zoe.AI.Services;

public sealed class WeeklyReviewDraftService : IWeeklyReviewDraftService
{
    public const int MaxReviewWords = 250;
    public const int MaxQuestions = 2;

    private readonly IWeeklyReviewService _weeklyReviewService;
    private readonly ICoachingContextBuilder _coachingContextBuilder;
    private readonly IGoalRepository _goalRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly ILlmClient _llmClient;
    private readonly ILogger<WeeklyReviewDraftService> _logger;

    public WeeklyReviewDraftService(
        IWeeklyReviewService weeklyReviewService,
        ICoachingContextBuilder coachingContextBuilder,
        IGoalRepository goalRepository,
        ISettingsRepository settingsRepository,
        ILlmClient llmClient,
        ILogger<WeeklyReviewDraftService> logger)
    {
        _weeklyReviewService = weeklyReviewService ?? throw new ArgumentNullException(nameof(weeklyReviewService));
        _coachingContextBuilder = coachingContextBuilder ?? throw new ArgumentNullException(nameof(coachingContextBuilder));
        _goalRepository = goalRepository ?? throw new ArgumentNullException(nameof(goalRepository));
        _settingsRepository = settingsRepository ?? throw new ArgumentNullException(nameof(settingsRepository));
        _llmClient = llmClient ?? throw new ArgumentNullException(nameof(llmClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<WeeklyReviewDraft> DraftAsync(DateOnly weekStart, CancellationToken ct = default)
    {
        var monday = LocalDay.WeekStart(weekStart);

        var settings = await _settingsRepository.GetAsync(ct) ?? new UserSettings();
        var goals = await _goalRepository.GetAllAsync(ct);
        var facts = await _weeklyReviewService.BuildFactsAsync(monday, ct);
        var context = await _coachingContextBuilder.ForWeekAsync(monday, ct);

        var request = PromptBuilder.BuildWeeklyReviewDraftRequest(settings, goals, context, facts);
        var response = await _llmClient.CompleteAsync(request, ct);

        if (!response.IsFallback && TryParseDraftResponse(response.Text, out var parsed))
        {
            return parsed;
        }

        if (!response.IsFallback)
        {
            _logger.LogWarning(
                "Could not parse weekly review JSON for week {WeekStart}; using plain-text facts fallback",
                monday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        var goalNamesById = goals.ToDictionary(goal => goal.Id, goal => goal.Name);
        return WeeklyReviewFormatter.BuildFallbackDraft(facts, goalNamesById);
    }

    internal static bool TryParseDraftResponse(string rawText, out WeeklyReviewDraft draft)
    {
        draft = null!;
        var json = UnwrapJson(rawText);
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!document.RootElement.TryGetProperty("review", out var reviewElement) ||
                reviewElement.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var reviewText = reviewElement.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(reviewText))
            {
                return false;
            }

            var wins = new List<string>();
            if (document.RootElement.TryGetProperty("wins", out var winsElement))
            {
                if (winsElement.ValueKind != JsonValueKind.Array)
                {
                    return false;
                }

                var seenWins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in winsElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }

                    var win = item.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(win) && seenWins.Add(win))
                    {
                        wins.Add(win);
                    }
                }
            }

            WeeklyReviewChange? oneChange = null;
            if (document.RootElement.TryGetProperty("oneChange", out var changeElement) &&
                changeElement.ValueKind != JsonValueKind.Null)
            {
                if (changeElement.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                var changeText = changeElement.TryGetProperty("text", out var textElement) &&
                    textElement.ValueKind == JsonValueKind.String
                    ? textElement.GetString()?.Trim()
                    : null;

                var changeWhy = changeElement.TryGetProperty("why", out var whyElement) &&
                    whyElement.ValueKind == JsonValueKind.String
                    ? whyElement.GetString()?.Trim() ?? string.Empty
                    : string.Empty;

                if (!string.IsNullOrWhiteSpace(changeText))
                {
                    oneChange = new WeeklyReviewChange(changeText, changeWhy);
                }
            }

            if (!document.RootElement.TryGetProperty("questions", out var questionsElement) ||
                questionsElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var questions = new List<string>(MaxQuestions);
            var seenQuestions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in questionsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var question = item.GetString()?.Trim();
                if (string.IsNullOrWhiteSpace(question) || !seenQuestions.Add(question))
                {
                    continue;
                }

                questions.Add(question);
                if (questions.Count == MaxQuestions)
                {
                    break;
                }
            }

            if (questions.Count == 0)
            {
                return false;
            }

            draft = new WeeklyReviewDraft(
                Review: EveningReflectionService.LimitWords(reviewText, MaxReviewWords),
                Wins: wins,
                OneChange: oneChange,
                Questions: questions,
                IsFallback: false);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string UnwrapJson(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return string.Empty;
        }

        var trimmed = rawText.Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = trimmed.IndexOf('\n');
            if (firstNewline >= 0)
            {
                trimmed = trimmed[(firstNewline + 1)..];
            }

            if (trimmed.EndsWith("```", StringComparison.Ordinal))
            {
                trimmed = trimmed[..^3];
            }

            trimmed = trimmed.Trim();
        }

        return trimmed;
    }
}
