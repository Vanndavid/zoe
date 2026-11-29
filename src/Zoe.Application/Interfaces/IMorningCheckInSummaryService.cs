namespace Zoe.Application.Interfaces;

public interface IMorningCheckInSummaryService
{
    /// <summary>
    /// Generates up to 3 lines (at most 200 characters total) summarizing the previous check-in day
    /// for the morning check-in toast body, or returns null when falling back to fixed text.
    /// </summary>
    Task<IReadOnlyList<string>?> BuildYesterdaySummaryAsync(DateOnly previousCheckInDay, CancellationToken ct = default);
}
