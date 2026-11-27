using Zoe.Application.Interfaces;
using Zoe.Application.Services.ActivityRules;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services;

public sealed class MemoryService : IMemoryService
{
    private const int RecurringSiteThreshold = 3;

    private readonly ISpanService _spanService;
    private readonly IMemoryRepository _memoryRepository;
    private readonly IActivityClassifier _classifier;
    private readonly IClassificationRuleRepository _ruleRepository;
    private readonly TimeProvider _clock;

    public MemoryService(
        ISpanService spanService,
        IMemoryRepository memoryRepository,
        IActivityClassifier classifier,
        IClassificationRuleRepository ruleRepository,
        TimeProvider? clock = null)
    {
        _spanService = spanService;
        _memoryRepository = memoryRepository;
        _classifier = classifier;
        _ruleRepository = ruleRepository;
        _clock = clock ?? TimeProvider.System;
    }

    public Task<IReadOnlyList<Memory>> GetRelevantMemoriesAsync(
        int limit = 10,
        CancellationToken cancellationToken = default) =>
        _memoryRepository.GetRelevantAsync(limit, cancellationToken);

    public async Task ExtractMemoriesFromHistoryAsync(CancellationToken cancellationToken = default)
    {
        var today = LocalDay.Today(_clock);
        var spans = await _spanService.GetSpansAsync(today.AddDays(-6), today, cancellationToken);

        var distractions = await DescribeDistractionsAsync(spans, cancellationToken);

        await ExtractProductiveHoursAsync(spans, cancellationToken);
        await ExtractDistractionPatternsAsync(distractions, cancellationToken);
        await ExtractRecurringExcusesAsync(distractions, cancellationToken);
    }

    // Each Distraction span with what pulled the user away: the site when a title rule matched it
    // (for example "youtube" in a browser), otherwise the app.
    private async Task<IReadOnlyList<DistractionSpan>> DescribeDistractionsAsync(
        IReadOnlyList<ActivitySpan> spans,
        CancellationToken cancellationToken)
    {
        var distractionSpans = spans
            .Where(span => span.Kind == SpanKind.Active &&
                           span.Application is not null &&
                           ActivityCategories.Of(span) == ActivityCategory.Distraction)
            .ToList();

        if (distractionSpans.Count == 0)
        {
            return [];
        }

        var rulesById = (await _ruleRepository.GetAllAsync(cancellationToken)).ToDictionary(rule => rule.Id);

        return distractionSpans
            .Select(span =>
            {
                var ruleId = _classifier.Classify(span.Application!, span.WindowTitle).RuleId;
                var site = ruleId is { } id &&
                           rulesById.TryGetValue(id, out var rule) &&
                           !string.IsNullOrWhiteSpace(rule.TitlePattern) &&
                           !rule.TitlePattern.StartsWith(ActivityClassifier.RegexPrefix, StringComparison.OrdinalIgnoreCase)
                    ? rule.TitlePattern.Trim()
                    : null;

                return new DistractionSpan(span, site ?? span.Application!, IsSite: site is not null);
            })
            .ToList();
    }

    private async Task ExtractProductiveHoursAsync(
        IReadOnlyList<ActivitySpan> spans,
        CancellationToken cancellationToken)
    {
        var minutesByHour = new double[24];
        var zone = _clock.LocalTimeZone;

        foreach (var span in spans)
        {
            if (span.Kind != SpanKind.Active || span.Duration <= TimeSpan.Zero)
            {
                continue;
            }

            AccumulateLocalMinutesByHour(span.Start, span.End, zone, minutesByHour);
        }

        var topHours = Enumerable.Range(0, 24)
            .Where(hour => minutesByHour[hour] > 0)
            .OrderByDescending(hour => minutesByHour[hour])
            .ThenBy(hour => hour)
            .Take(3)
            .ToList();

        if (topHours.Count == 0)
        {
            return;
        }

        await _memoryRepository.ReplaceByCategoryAsync(
            "ProductiveHours",
            new Memory
            {
                Category = "ProductiveHours",
                Summary = $"Most active hours: {string.Join(", ", topHours.Select(h => $"{h:D2}:00"))}",
                RelevanceScore = 0.8
            },
            cancellationToken);
    }

    private async Task ExtractDistractionPatternsAsync(
        IReadOnlyList<DistractionSpan> distractions,
        CancellationToken cancellationToken)
    {
        if (distractions.Count == 0)
        {
            return;
        }

        var topDistraction = Rank(distractions).First();

        await _memoryRepository.ReplaceByCategoryAsync(
            "DistractionPattern",
            new Memory
            {
                Category = "DistractionPattern",
                Summary = $"Frequent distraction: {topDistraction.Source} ({topDistraction.TotalDuration.TotalMinutes:F0} min across {topDistraction.Count} spans this week)",
                RelevanceScore = 0.9
            },
            cancellationToken);
    }

    private async Task ExtractRecurringExcusesAsync(
        IReadOnlyList<DistractionSpan> distractions,
        CancellationToken cancellationToken)
    {
        var sites = distractions.Where(distraction => distraction.IsSite).ToList();
        if (sites.Count < RecurringSiteThreshold)
        {
            return;
        }

        var topSite = Rank(sites).First();
        await _memoryRepository.ReplaceByCategoryAsync(
            "RecurringExcuse",
            new Memory
            {
                Category = "RecurringExcuse",
                Summary = $"Distracting websites come up again and again this week, {topSite.Source} most of all",
                RelevanceScore = 0.85
            },
            cancellationToken);
    }

    private static IEnumerable<(string Source, TimeSpan TotalDuration, int Count)> Rank(
        IEnumerable<DistractionSpan> distractions) =>
        distractions
            .GroupBy(distraction => distraction.Source, StringComparer.OrdinalIgnoreCase)
            .Select(group => (
                Source: group.First().Source,
                TotalDuration: group.Aggregate(TimeSpan.Zero, (total, item) => total + item.Span.Duration),
                Count: group.Count()))
            .OrderByDescending(entry => entry.TotalDuration)
            .ThenByDescending(entry => entry.Count);

    private sealed record DistractionSpan(ActivitySpan Span, string Source, bool IsSite);

    private static void AccumulateLocalMinutesByHour(
        DateTimeOffset start,
        DateTimeOffset end,
        TimeZoneInfo zone,
        double[] minutesByHour)
    {
        var cursor = start;
        while (cursor < end)
        {
            var local = TimeZoneInfo.ConvertTime(cursor, zone);
            var ticksIntoHour = local.TimeOfDay.Ticks % TimeSpan.TicksPerHour;
            var remainingInHour = TimeSpan.FromTicks(TimeSpan.TicksPerHour - ticksIntoHour);
            var nextHour = cursor + remainingInHour;
            var sliceEnd = nextHour < end ? nextHour : end;

            minutesByHour[local.Hour] += (sliceEnd - cursor).TotalMinutes;
            cursor = sliceEnd;
        }
    }
}
