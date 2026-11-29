using Zoe.Domain.Entities;

namespace Zoe.Application.Interfaces;

public sealed record JournalDay(
    DateOnly Date,
    IReadOnlyList<Commitment> Commitments,
    IReadOnlyList<Reflection> Reflections);

public interface IJournalService
{
    Task<JournalDay> GetDayAsync(DateOnly date, CancellationToken ct = default);

    Task<IReadOnlyList<DateOnly>> GetDaysWithEntriesAsync(DateOnly from, DateOnly to, CancellationToken ct = default);

    Task<IReadOnlyList<JournalDay>> SearchAsync(string text, int limit = 20, CancellationToken ct = default);
}
