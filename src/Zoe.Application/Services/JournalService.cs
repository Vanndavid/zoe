using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;

namespace Zoe.Application.Services;

public sealed class JournalService : IJournalService
{
    private const int SearchFetchMultiplier = 5;
    private const int MinSearchFetchLimit = 50;

    private readonly ICommitmentRepository _commitments;
    private readonly IReflectionRepository _reflections;

    public JournalService(
        ICommitmentRepository commitments,
        IReflectionRepository reflections)
    {
        _commitments = commitments ?? throw new ArgumentNullException(nameof(commitments));
        _reflections = reflections ?? throw new ArgumentNullException(nameof(reflections));
    }

    public async Task<JournalDay> GetDayAsync(DateOnly date, CancellationToken ct = default)
    {
        var commitments = await _commitments.GetForDateAsync(date, ct);
        var reflections = await _reflections.GetRangeAsync(date, date, kind: null, ct: ct);
        return new JournalDay(date, commitments, reflections);
    }

    public async Task<IReadOnlyList<DateOnly>> GetDaysWithEntriesAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken ct = default)
    {
        if (from > to)
        {
            return [];
        }

        var commitments = await _commitments.GetRangeAsync(from, to, ct);
        var reflections = await _reflections.GetRangeAsync(from, to, kind: null, ct: ct);

        var dates = new HashSet<DateOnly>();
        foreach (var commitment in commitments)
        {
            dates.Add(commitment.LocalDate);
        }

        foreach (var reflection in reflections)
        {
            dates.Add(reflection.LocalDate);
        }

        return dates
            .OrderByDescending(date => date)
            .ToList();
    }

    public async Task<IReadOnlyList<JournalDay>> SearchAsync(
        string text,
        int limit = 20,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text) || limit <= 0)
        {
            return [];
        }

        var query = text.Trim();
        var fetchLimit = limit > int.MaxValue / SearchFetchMultiplier
            ? int.MaxValue
            : Math.Max(limit * SearchFetchMultiplier, MinSearchFetchLimit);

        var matchingCommitments = await _commitments.SearchAsync(query, fetchLimit, ct);
        var matchingReflections = await _reflections.SearchAsync(query, fetchLimit, ct);

        var commitmentsByDate = matchingCommitments
            .GroupBy(commitment => commitment.LocalDate)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<Commitment>)group
                    .OrderBy(c => c.DueAt)
                    .ThenBy(c => c.CreatedAt)
                    .ToList());

        var reflectionsByDate = matchingReflections
            .GroupBy(reflection => reflection.LocalDate)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<Reflection>)group
                    .OrderBy(r => r.CreatedAt)
                    .ToList());

        var dates = new HashSet<DateOnly>(commitmentsByDate.Keys);
        dates.UnionWith(reflectionsByDate.Keys);

        return dates
            .OrderByDescending(date => date)
            .Take(limit)
            .Select(date => new JournalDay(
                date,
                commitmentsByDate.GetValueOrDefault(date) ?? [],
                reflectionsByDate.GetValueOrDefault(date) ?? []))
            .ToList();
    }
}
