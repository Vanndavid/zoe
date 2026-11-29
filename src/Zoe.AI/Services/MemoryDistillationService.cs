using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Zoe.AI.Interfaces;
using Zoe.AI.Prompts;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;

namespace Zoe.AI.Services;

public sealed class MemoryDistillationService : IMemoryDistillationService
{
    private readonly ISettingsRepository _settingsRepository;
    private readonly IGoalRepository _goalRepository;
    private readonly IGoalProgressService _goalProgressService;
    private readonly IReflectionRepository _reflectionRepository;
    private readonly ICommitmentRepository _commitmentRepository;
    private readonly IMemoryRepository _memoryRepository;
    private readonly IMemoryService _memoryService;
    private readonly IReadOnlyList<IMemorySource> _memorySources;
    private readonly ILlmClient _llmClient;
    private readonly ILogger<MemoryDistillationService> _logger;

    public MemoryDistillationService(
        ISettingsRepository settingsRepository,
        IGoalRepository goalRepository,
        IGoalProgressService goalProgressService,
        IReflectionRepository reflectionRepository,
        ICommitmentRepository commitmentRepository,
        IMemoryRepository memoryRepository,
        IMemoryService memoryService,
        IEnumerable<IMemorySource> memorySources,
        ILlmClient llmClient,
        ILogger<MemoryDistillationService> logger)
    {
        _settingsRepository = settingsRepository ?? throw new ArgumentNullException(nameof(settingsRepository));
        _goalRepository = goalRepository ?? throw new ArgumentNullException(nameof(goalRepository));
        _goalProgressService = goalProgressService ?? throw new ArgumentNullException(nameof(goalProgressService));
        _reflectionRepository = reflectionRepository ?? throw new ArgumentNullException(nameof(reflectionRepository));
        _commitmentRepository = commitmentRepository ?? throw new ArgumentNullException(nameof(commitmentRepository));
        _memoryRepository = memoryRepository ?? throw new ArgumentNullException(nameof(memoryRepository));
        _memoryService = memoryService ?? throw new ArgumentNullException(nameof(memoryService));
        _memorySources = (memorySources ?? throw new ArgumentNullException(nameof(memorySources))).ToList();
        _llmClient = llmClient ?? throw new ArgumentNullException(nameof(llmClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<MemoryDistillationApplyResult?> DistillWeekAsync(
        DateOnly weekStart,
        CancellationToken cancellationToken = default)
    {
        var weekEnd = weekStart.AddDays(6);

        var settings = await _settingsRepository.GetAsync(cancellationToken) ?? new UserSettings();
        var goals = await _goalRepository.GetAllAsync(cancellationToken);
        var weekProgress = await _goalProgressService.GetWeekAsync(weekStart, cancellationToken);
        var reflections = await _reflectionRepository.GetRangeAsync(weekStart, weekEnd, ct: cancellationToken);
        var commitments = await _commitmentRepository.GetRangeAsync(weekStart, weekEnd, cancellationToken);
        var existingMemories = await _memoryRepository.GetAllAsync(cancellationToken);
        var tombstoneHashes = await _memoryRepository.GetTombstoneHashesAsync(cancellationToken);
        var sourceDescriptions = await CollectSourcesAsync(weekStart, cancellationToken);

        var request = PromptBuilder.BuildMemoryDistillRequest(
            settings,
            goals,
            weekStart,
            weekProgress,
            reflections,
            commitments,
            existingMemories,
            sourceDescriptions,
            tombstoneHashes.Count);

        var response = await _llmClient.CompleteAsync(request, cancellationToken);
        if (response.IsFallback || string.IsNullOrWhiteSpace(response.Text))
        {
            _logger.LogDebug(
                "Skipping memory distillation apply for week {WeekStart} because LLM returned fallback or empty response",
                weekStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            return null;
        }

        if (!TryParseResponse(response.Text, out var parsed) || parsed is null)
        {
            _logger.LogWarning(
                "Could not parse memory distillation JSON for week {WeekStart}",
                weekStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            return null;
        }

        return await _memoryService.ApplyDistillationAsync(parsed, cancellationToken);
    }

    public static bool TryParseResponse(string text, out MemoryDistillationResult? result)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(text.Trim());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!TryGetPropertyIgnoreCase(root, "upserts", out var upsertsElement) ||
                upsertsElement.ValueKind != JsonValueKind.Array ||
                !TryGetPropertyIgnoreCase(root, "retire", out var retireElement) ||
                retireElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var upserts = new List<MemoryUpsert>();
            foreach (var item in upsertsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                if (!TryReadNullableGuid(item, "id", out var id, out var validId) || !validId)
                {
                    continue;
                }

                if (!TryGetPropertyIgnoreCase(item, "statement", out var statementElement) ||
                    statementElement.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                var statement = statementElement.GetString()?.Trim() ?? string.Empty;
                if (statement.Length == 0)
                {
                    continue;
                }

                var category = string.Empty;
                if (TryGetPropertyIgnoreCase(item, "category", out var categoryElement))
                {
                    if (categoryElement.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }

                    category = categoryElement.GetString()?.Trim() ?? string.Empty;
                }

                var evidence = new List<string>();
                if (TryGetPropertyIgnoreCase(item, "evidence", out var evidenceElement))
                {
                    if (evidenceElement.ValueKind != JsonValueKind.Array)
                    {
                        return false;
                    }

                    foreach (var entry in evidenceElement.EnumerateArray())
                    {
                        if (entry.ValueKind != JsonValueKind.String)
                        {
                            return false;
                        }

                        var value = entry.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(value))
                        {
                            evidence.Add(value);
                        }
                    }
                }

                if (!TryGetPropertyIgnoreCase(item, "confidence", out var confidenceElement) ||
                    confidenceElement.ValueKind != JsonValueKind.Number ||
                    !confidenceElement.TryGetDouble(out var confidence) ||
                    double.IsNaN(confidence) ||
                    double.IsInfinity(confidence))
                {
                    return false;
                }

                upserts.Add(new MemoryUpsert(
                    Id: id,
                    Statement: statement,
                    Category: category,
                    Evidence: evidence,
                    Confidence: Math.Clamp(confidence, 0.0, 1.0)));
            }

            var retire = new List<Guid>();
            foreach (var item in retireElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                if (Guid.TryParse(item.GetString(), out var parsedId))
                {
                    retire.Add(parsedId);
                }
            }

            result = new MemoryDistillationResult(upserts, retire);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<IReadOnlyList<(string Name, string Description)>> CollectSourcesAsync(
        DateOnly weekStart,
        CancellationToken cancellationToken)
    {
        if (_memorySources.Count == 0)
        {
            return [];
        }

        var descriptions = new List<(string Name, string Description)>();
        foreach (var source in _memorySources)
        {
            try
            {
                var description = await source.DescribeWeekAsync(weekStart, cancellationToken);
                if (!string.IsNullOrWhiteSpace(description))
                {
                    descriptions.Add((source.Name, description.Trim()));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Memory source {SourceName} failed for week {WeekStart}; continuing with remaining sources",
                    source.Name,
                    weekStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            }
        }

        return descriptions;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var property in obj.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool TryReadNullableGuid(
        JsonElement obj,
        string name,
        out Guid? id,
        out bool valid)
    {
        id = null;
        valid = true;

        if (!TryGetPropertyIgnoreCase(obj, name, out var element) ||
            element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            valid = false;
            return false;
        }

        var raw = element.GetString()?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return true;
        }

        if (Guid.TryParse(raw, out var parsed))
        {
            id = parsed;
            return true;
        }

        valid = false;
        return false;
    }
}
