namespace Zoe.Application.Interfaces;

public sealed record StreakInfo(int Days, bool AtRisk);

public sealed record KeptRate(int Resolved, int Kept, int Partial, double Rate);

public interface ICheckInStatsService
{
    Task<StreakInfo> GetStreakAsync(DateOnly today, CancellationToken ct = default);

    Task<KeptRate> GetKeptRateAsync(DateOnly today, int days, CancellationToken ct = default); // LocalDate in (today - days, today]
}
