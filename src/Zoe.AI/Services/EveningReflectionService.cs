using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Zoe.AI.Interfaces;
using Zoe.AI.Prompts;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Application.Services.CheckIns;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.AI.Services;

public sealed class EveningReflectionService : IEveningReflectionService
{
    public const int MaxDraftWords = 120;
    public const int MaxQuestions = 2;
    public const int MaxExtractedCommitments = 3;

    public static readonly IReadOnlyList<string> FallbackQuestions =
    [
        "What went well today?",
        "What would make tomorrow better?"
    ];

    private readonly ICoachingContextBuilder _coachingContextBuilder;
    private readonly ICommitmentEvidenceService _evidenceService;
    private readonly IGoalRepository _goalRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly ILlmClient _llmClient;
    private readonly ILogger<EveningReflectionService> _logger;

    public EveningReflectionService(
        ICoachingContextBuilder coachingContextBuilder,
        ICommitmentEvidenceService evidenceService,
        IGoalRepository goalRepository,
        ISettingsRepository settingsRepository,
        ILlmClient llmClient,
        ILogger<EveningReflectionService> logger)
    {
        _coachingContextBuilder = coachingContextBuilder ?? throw new ArgumentNullException(nameof(coachingContextBuilder));
        _evidenceService = evidenceService ?? throw new ArgumentNullException(nameof(evidenceService));
        _goalRepository = goalRepository ?? throw new ArgumentNullException(nameof(goalRepository));
        _settingsRepository = settingsRepository ?? throw new ArgumentNullException(nameof(settingsRepository));
        _llmClient = llmClient ?? throw new ArgumentNullException(nameof(llmClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<ReflectionDraft> DraftAsync(DateOnly date, CancellationToken ct = default)
    {
        var settings = await _settingsRepository.GetAsync(ct) ?? new UserSettings();
        var goals = await _goalRepository.GetAllAsync(ct);
        var context = await _coachingContextBuilder.ForDayAsync(date, ct);
        var evidenceByCommitmentId = await LoadEvidenceAsync(context.Commitments, ct);

        var request = PromptBuilder.BuildEveningReflectionDraftRequest(
            settings,
            goals,
            context,
            evidenceByCommitmentId);

        var response = await _llmClient.CompleteAsync(request, ct);
        if (!response.IsFallback && TryParseDraftResponse(response.Text, out var parsedDraft))
        {
            return parsedDraft;
        }

        if (!response.IsFallback)
        {
            _logger.LogWarning(
                "Could not parse evening reflection JSON for {Date}; using fact-based fallback draft",
                date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        return BuildFallbackDraft(context, evidenceByCommitmentId);
    }

    public async Task<IReadOnlyList<ProposedCommitment>> ExtractCommitmentsAsync(
        DateOnly date,
        IReadOnlyList<(string Question, string Answer)> answers,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(answers);

        var nonEmptyAnswers = answers
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Answer))
            .Select(pair => (pair.Question ?? string.Empty, pair.Answer.Trim()))
            .ToList();

        if (nonEmptyAnswers.Count == 0)
        {
            return [];
        }

        var settings = await _settingsRepository.GetAsync(ct) ?? new UserSettings();
        var goals = await _goalRepository.GetAllAsync(ct);

        var request = PromptBuilder.BuildCommitmentExtractionRequest(settings, goals, date, nonEmptyAnswers);
        var response = await _llmClient.CompleteAsync(request, ct);

        if (response.IsFallback)
        {
            return [];
        }

        if (TryParseExtractedCommitments(response.Text, goals, out var extracted))
        {
            return extracted;
        }

        _logger.LogWarning(
            "Could not parse extracted commitments JSON for {Date}; returning no proposals",
            date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        return [];
    }

    private async Task<Dictionary<Guid, CommitmentEvidence>> LoadEvidenceAsync(
        IReadOnlyList<Commitment> commitments,
        CancellationToken ct)
    {
        var evidenceById = new Dictionary<Guid, CommitmentEvidence>();
        foreach (var commitment in commitments)
        {
            var evidence = await _evidenceService.GetAsync(commitment, ct);
            if (evidence is not null)
            {
                evidenceById[commitment.Id] = evidence;
            }
        }

        return evidenceById;
    }

    private static bool TryParseDraftResponse(string rawText, out ReflectionDraft draft)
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

            if (!document.RootElement.TryGetProperty("draft", out var draftElement) ||
                draftElement.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var draftText = draftElement.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(draftText))
            {
                return false;
            }

            if (!document.RootElement.TryGetProperty("questions", out var questionsElement) ||
                questionsElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var questions = new List<string>(MaxQuestions);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in questionsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var question = item.GetString()?.Trim();
                if (string.IsNullOrWhiteSpace(question) || !seen.Add(question))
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

            draft = new ReflectionDraft(
                Draft: LimitWords(draftText, MaxDraftWords),
                Questions: questions,
                IsFallback: false);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryParseExtractedCommitments(
        string rawText,
        IReadOnlyList<Goal> goals,
        out IReadOnlyList<ProposedCommitment> proposals)
    {
        proposals = [];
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

            if (!document.RootElement.TryGetProperty("commitments", out var commitmentsElement) ||
                commitmentsElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var activeGoalsByName = BuildActiveGoalLookup(goals);
            var results = new List<ProposedCommitment>(MaxExtractedCommitments);
            var seenText = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in commitmentsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!item.TryGetProperty("text", out var textElement) ||
                    textElement.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var text = textElement.GetString()?.Trim();
                if (string.IsNullOrWhiteSpace(text) || !seenText.Add(text))
                {
                    continue;
                }

                Guid? goalId = null;
                if (item.TryGetProperty("goalName", out var goalNameElement) &&
                    goalNameElement.ValueKind == JsonValueKind.String)
                {
                    var goalName = goalNameElement.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(goalName) &&
                        activeGoalsByName.TryGetValue(goalName, out var matchedGoalId))
                    {
                        goalId = matchedGoalId;
                    }
                }

                results.Add(new ProposedCommitment(text, goalId));
                if (results.Count == MaxExtractedCommitments)
                {
                    break;
                }
            }

            proposals = results;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static Dictionary<string, Guid> BuildActiveGoalLookup(IReadOnlyList<Goal> goals)
    {
        var lookup = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        foreach (var goal in goals
            .Where(goal => goal.IsActive)
            .OrderBy(goal => goal.Priority)
            .ThenBy(goal => goal.CreatedAt)
            .ThenBy(goal => goal.Id))
        {
            var trimmedName = goal.Name?.Trim();
            if (!string.IsNullOrWhiteSpace(trimmedName))
            {
                lookup.TryAdd(trimmedName, goal.Id);
            }
        }

        return lookup;
    }

    private static ReflectionDraft BuildFallbackDraft(
        CoachingContext context,
        IReadOnlyDictionary<Guid, CommitmentEvidence> evidenceByCommitmentId)
    {
        var sentences = new List<string>();

        var totalTracked = TimeSpan.Zero;
        foreach (var category in context.Categories)
        {
            if (category.Time > TimeSpan.Zero)
            {
                totalTracked += category.Time;
            }
        }

        if (totalTracked > TimeSpan.Zero)
        {
            var topCategories = context.Categories
                .Where(category => category.Time > TimeSpan.Zero)
                .OrderByDescending(category => category.Time)
                .Take(3)
                .Select(category => $"{category.Category} {CommitmentEvidenceService.FormatDuration(category.Time)}")
                .ToList();

            var breakdown = topCategories.Count > 0
                ? $" ({string.Join(", ", topCategories)})"
                : string.Empty;

            sentences.Add(
                $"Tracked {CommitmentEvidenceService.FormatDuration(totalTracked)} today{breakdown}.");
        }
        else
        {
            sentences.Add("No tracked activity was recorded today.");
        }

        if (context.Commitments.Count == 0)
        {
            sentences.Add("No commitments were scheduled for today.");
        }
        else
        {
            var statusSummary = BuildCommitmentStatusSummary(context.Commitments);
            var detailParts = context.Commitments
                .Take(3)
                .Select(commitment => FormatCommitmentFact(commitment, evidenceByCommitmentId))
                .ToList();

            sentences.Add($"Commitments ({statusSummary}): {string.Join("; ", detailParts)}.");
        }

        var draftText = LimitWords(string.Join(" ", sentences), MaxDraftWords);
        return new ReflectionDraft(draftText, FallbackQuestions, IsFallback: true);
    }

    private static string BuildCommitmentStatusSummary(IReadOnlyList<Commitment> commitments)
    {
        var counts = commitments
            .GroupBy(commitment => commitment.Status)
            .OrderBy(group => group.Key)
            .Select(group => $"{group.Count()} {CheckInPrompts.StatusWord(group.Key)}")
            .ToList();

        return string.Join(", ", counts);
    }

    private static string FormatCommitmentFact(
        Commitment commitment,
        IReadOnlyDictionary<Guid, CommitmentEvidence> evidenceByCommitmentId)
    {
        var builder = new StringBuilder();
        builder.Append('"').Append(commitment.Text.Trim()).Append("\" — ")
            .Append(CheckInPrompts.StatusWord(commitment.Status));

        if (evidenceByCommitmentId.TryGetValue(commitment.Id, out var evidence))
        {
            builder.Append(", ").Append(CommitmentEvidenceService.FormatDuration(evidence.Observed)).Append(" observed");
        }

        if (!string.IsNullOrWhiteSpace(commitment.OutcomeReason))
        {
            builder.Append(" (").Append(commitment.OutcomeReason.Trim()).Append(')');
        }

        return builder.ToString();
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

    internal static string LimitWords(string text, int maxWords)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0 || maxWords <= 0)
        {
            return string.Empty;
        }

        var words = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length <= maxWords)
        {
            return trimmed;
        }

        return string.Join(' ', words.Take(maxWords));
    }
}
