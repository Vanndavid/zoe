namespace Zoe.AI.Interfaces;

public interface IUsageLedger
{
    decimal Cost(LlmUsage usage);

    Task<decimal> GetMonthToDateAsync(CancellationToken ct = default);

    Task<IReadOnlyList<(LlmJob Job, int Calls, decimal Cost)>> GetMonthBreakdownAsync(CancellationToken ct = default);
}
