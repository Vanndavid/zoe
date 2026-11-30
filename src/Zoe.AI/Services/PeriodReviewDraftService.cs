using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Zoe.AI.Interfaces;
using Zoe.AI.Prompts;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.Reviews;
using Zoe.Domain.Entities;

namespace Zoe.AI.Services;

public sealed class PeriodReviewDraftService : IPeriodReviewDraftService
{
    public const int MaxQuestions = 3;

    private readonly IPeriodReviewService _periodReviewService;
    private readonly IGoalRepository _goalRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly ILlmClient _llmClient;
    private readonly ILogger<PeriodReviewDraftService> _logger;

    public PeriodReviewDraftService(
        IPeriodReviewService periodReviewService,
        IGoalRepository goalRepository,
        ISettingsRepository settingsRepository,
        ILlmClient llmClient,
        ILogger<PeriodReviewDraftService> logger)
    {
        _periodReviewService = periodReviewService ?? throw new ArgumentNullException(nameof(periodReviewService));
        _goalRepository = goalRepository ?? throw new ArgumentNullException(nameof(goalRepository));
        _settingsRepository = settingsRepository ?? throw new ArgumentNullException(nameof(settingsRepository));
        _llmClient = llmClient ?? throw new ArgumentNullException(nameof(llmClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<PeriodReviewDraft> DraftAsync(
        PeriodKind kind,
        DateOnly periodStart,
        CancellationToken ct = default)
    {
        var normalized = PeriodReviewService.NormalizePeriodStart(kind, periodStart);
        var settings = await _settingsRepository.GetAsync(ct) ?? new UserSettings();
        var goals = await _goalRepository.GetAllAsync(ct);
        var facts = await _periodReviewService.BuildFactsAsync(kind, normalized, ct);

        var request = PromptBuilder.BuildPeriodReviewDraftRequest(settings, goals, facts);
        var response = await _llmClient.CompleteAsync(request, ct);

        if (!response.IsFallback && TryParseDraftResponse(facts, response.Text, out var parsed))
        {
            return parsed;
        }

        if (!response.IsFallback)
        {
            _logger.LogWarning(
                "Could not parse {Kind} period review JSON for {PeriodStart}; using plain-text facts fallback",
                kind,
                normalized.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        return PeriodReviewFormatter.BuildFallbackDraft(facts);
    }

    internal static bool TryParseDraftResponse(
        PeriodFacts facts,
        string rawText,
        out PeriodReviewDraft draft)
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

            var trends = new List<string>();
            if (document.RootElement.TryGetProperty("trends", out var trendsElement))
            {
                if (trendsElement.ValueKind != JsonValueKind.Array)
                {
                    return false;
                }

                foreach (var item in trendsElement.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var trend = item.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(trend))
                        {
                            trends.Add(trend);
                        }
                    }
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

                var q = item.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(q) && seenQuestions.Add(q))
                {
                    questions.Add(q);
                    if (questions.Count == MaxQuestions)
                    {
                        break;
                    }
                }
            }

            if (questions.Count == 0)
            {
                return false;
            }

            PeriodReviewChange? oneChange = null;
            if (document.RootElement.TryGetProperty("oneChange", out var changeElement) &&
                changeElement.ValueKind != JsonValueKind.Null)
            {
                if (changeElement.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                var changeText = changeElement.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String
                    ? textEl.GetString()?.Trim()
                    : null;
                var changeWhy = changeElement.TryGetProperty("why", out var whyEl) && whyEl.ValueKind == JsonValueKind.String
                    ? whyEl.GetString()?.Trim() ?? string.Empty
                    : string.Empty;

                if (!string.IsNullOrWhiteSpace(changeText))
                {
                    oneChange = new PeriodReviewChange(changeText, changeWhy);
                }
            }

            draft = new PeriodReviewDraft(
                Kind: facts.Kind,
                PeriodStart: facts.PeriodStart,
                PeriodEnd: facts.PeriodEnd,
                Review: reviewText,
                Trends: trends,
                Questions: questions,
                OneChange: oneChange,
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
