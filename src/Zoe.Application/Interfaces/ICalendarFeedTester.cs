namespace Zoe.Application.Interfaces;

public sealed record CalendarFeedTestResult(
    bool Succeeded,
    int EventsThisWeek,
    string? ErrorMessage = null);

public interface ICalendarFeedTester
{
    Task<CalendarFeedTestResult> TestFeedAsync(string? url = null, CancellationToken ct = default);
}
