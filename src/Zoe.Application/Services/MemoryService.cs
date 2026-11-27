using Zoe.Application.Interfaces;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services;

public sealed class MemoryService : IMemoryService
{
    private readonly ISpanService _spanService;
    private readonly IMemoryRepository _memoryRepository;
    private readonly TimeProvider _clock;

    private static readonly HashSet<string> DistractionApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "Discord", "Steam"
    };

    public MemoryService(
        ISpanService spanService,
        IMemoryRepository memoryRepository,
        TimeProvider? clock = null)
    {
        _spanService = spanService;
        _memoryRepository = memoryRepository;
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

        await ExtractProductiveHoursAsync(spans, cancellationToken);
        await ExtractDistractionPatternsAsync(spans, cancellationToken);
        await ExtractRecurringExcusesAsync(spans, cancellationToken);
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
        IReadOnlyList<ActivitySpan> spans,
        CancellationToken cancellationToken)
    {
        var topDistraction = spans
            .Where(span => span.Kind == SpanKind.Active &&
                           span.Application is not null &&
                           DistractionApps.Contains(span.Application))
            .GroupBy(span => span.Application!, StringComparer.OrdinalIgnoreCase)
            .Select(group => new
            {
                Application = group.First().Application!,
                TotalDuration = group.Aggregate(TimeSpan.Zero, (total, span) => total + span.Duration),
                Count = group.Count()
            })
            .OrderByDescending(entry => entry.TotalDuration)
            .ThenByDescending(entry => entry.Count)
            .FirstOrDefault();

        if (topDistraction is null)
        {
            return;
        }

        await _memoryRepository.ReplaceByCategoryAsync(
            "DistractionPattern",
            new Memory
            {
                Category = "DistractionPattern",
                Summary = $"Frequent distraction: {topDistraction.Application} ({topDistraction.TotalDuration.TotalMinutes:F0} min across {topDistraction.Count} spans this week)",
                RelevanceScore = 0.9
            },
            cancellationToken);
    }

    private async Task ExtractRecurringExcusesAsync(
        IReadOnlyList<ActivitySpan> spans,
        CancellationToken cancellationToken)
    {
        var count = spans
            .Where(span => span.Kind == SpanKind.Active)
            .Select(span => span.WindowTitle ?? string.Empty)
            .Count(title => title.Contains("reddit", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("youtube", StringComparison.OrdinalIgnoreCase));

        if (count < 3)
        {
            return;
        }

        await _memoryRepository.ReplaceByCategoryAsync(
            "RecurringExcuse",
            new Memory
            {
                Category = "RecurringExcuse",
                Summary = "Social media and entertainment browsing recurs during work hours",
                RelevanceScore = 0.85
            },
            cancellationToken);
    }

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
