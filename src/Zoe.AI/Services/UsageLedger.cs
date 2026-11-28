using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Zoe.AI.Interfaces;
using Zoe.Application.Interfaces;
using Zoe.Application.Time;

namespace Zoe.AI.Services;

public sealed record ModelPricing(
    decimal InputPerMTok,
    decimal OutputPerMTok,
    decimal CacheReadPerMTok,
    decimal CacheWritePerMTok);

public sealed class UsageLedger : IUsageLedger
{
    public const string PricingConfigSection = "Claude:Pricing";

    private const decimal TokensPerMillion = 1_000_000m;

    public static IReadOnlyDictionary<string, ModelPricing> DefaultPricing { get; } =
        new Dictionary<string, ModelPricing>(StringComparer.OrdinalIgnoreCase)
        {
            [ClaudeRequestFactory.DefaultModel] = new(
                InputPerMTok: 4.00m,
                OutputPerMTok: 20.00m,
                CacheReadPerMTok: 0.20m,
                CacheWritePerMTok: 5.00m)
        };

    private readonly IOutboundLogRepository _logRepository;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<UsageLedger> _logger;
    private readonly Dictionary<string, ModelPricing> _pricing;

    public UsageLedger(
        IOutboundLogRepository logRepository,
        TimeProvider timeProvider,
        ILogger<UsageLedger> logger,
        IReadOnlyDictionary<string, ModelPricing>? pricing = null)
    {
        ArgumentNullException.ThrowIfNull(logRepository);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _logRepository = logRepository;
        _timeProvider = timeProvider;
        _logger = logger;
        _pricing = new Dictionary<string, ModelPricing>(
            pricing ?? DefaultPricing,
            StringComparer.OrdinalIgnoreCase);
    }

    public static IReadOnlyDictionary<string, ModelPricing> LoadPricing(IConfiguration? configuration)
    {
        if (configuration is null)
        {
            return DefaultPricing;
        }

        var section = configuration.GetSection(PricingConfigSection);
        var loaded = new Dictionary<string, ModelPricing>(StringComparer.OrdinalIgnoreCase);

        foreach (var child in section.GetChildren())
        {
            if (string.IsNullOrWhiteSpace(child.Key))
            {
                continue;
            }

            if (TryReadDecimal(child["InputPerMTok"], out var input) &&
                TryReadDecimal(child["OutputPerMTok"], out var output) &&
                TryReadDecimal(child["CacheReadPerMTok"], out var cacheRead) &&
                TryReadDecimal(child["CacheWritePerMTok"], out var cacheWrite))
            {
                loaded[child.Key.Trim()] = new ModelPricing(input, output, cacheRead, cacheWrite);
            }
        }

        return loaded.Count > 0 ? loaded : DefaultPricing;
    }

    public decimal Cost(LlmUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);

        if (!TryResolvePricing(usage.Model, out var pricing))
        {
            _logger.LogWarning("No pricing configured for Claude model {Model}; recording cost as $0", usage.Model);
            return 0m;
        }

        return (usage.InputTokens * pricing.InputPerMTok
            + usage.OutputTokens * pricing.OutputPerMTok
            + usage.CacheReadTokens * pricing.CacheReadPerMTok
            + usage.CacheWriteTokens * pricing.CacheWritePerMTok) / TokensPerMillion;
    }

    public async Task<decimal> GetMonthToDateAsync(CancellationToken ct = default)
    {
        var (start, end) = CurrentMonthRange();
        var entries = await _logRepository.GetByTimeRangeAsync(start, end, ct);
        return entries.Sum(entry => entry.CostUsd ?? 0m);
    }

    public async Task<IReadOnlyList<(LlmJob Job, int Calls, decimal Cost)>> GetMonthBreakdownAsync(
        CancellationToken ct = default)
    {
        var (start, end) = CurrentMonthRange();
        var entries = await _logRepository.GetByTimeRangeAsync(start, end, ct);

        return entries
            .Select(entry => (Parsed: Enum.TryParse<LlmJob>(entry.Job, ignoreCase: true, out var job) && Enum.IsDefined(job), Job: job, Cost: entry.CostUsd ?? 0m))
            .Where(item => item.Parsed)
            .GroupBy(item => item.Job)
            .Select(group => (
                Job: group.Key,
                Calls: group.Count(),
                Cost: group.Sum(item => item.Cost)))
            .OrderByDescending(item => item.Cost)
            .ThenBy(item => item.Job.ToString(), StringComparer.Ordinal)
            .ToList();
    }

    private (DateTimeOffset Start, DateTimeOffset End) CurrentMonthRange()
    {
        var today = LocalDay.Today(_timeProvider);
        var firstOfMonth = new DateOnly(today.Year, today.Month, 1);
        var firstOfNextMonth = firstOfMonth.AddMonths(1);
        var zone = _timeProvider.LocalTimeZone;

        return (
            LocalDay.Range(firstOfMonth, zone).Start,
            LocalDay.Range(firstOfNextMonth, zone).Start);
    }

    private bool TryResolvePricing(string? model, out ModelPricing pricing)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            pricing = null!;
            return false;
        }

        var trimmed = model.Trim();
        if (_pricing.TryGetValue(trimmed, out pricing!))
        {
            return true;
        }

        // Match snapshot-dated aliases such as "claude-opus-5-5-20260701" against "claude-opus-5-5".
        if (trimmed.Length > 9 &&
            trimmed[^9] == '-' &&
            IsEightDigits(trimmed.AsSpan(trimmed.Length - 8)))
        {
            var baseModel = trimmed[..^9];
            if (_pricing.TryGetValue(baseModel, out pricing!))
            {
                return true;
            }
        }

        pricing = null!;
        return false;
    }

    private static bool IsEightDigits(ReadOnlySpan<char> span)
    {
        if (span.Length != 8)
        {
            return false;
        }

        foreach (var ch in span)
        {
            if (ch < '0' || ch > '9')
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryReadDecimal(string? raw, out decimal value) =>
        decimal.TryParse(raw?.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out value);
}
