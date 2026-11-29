namespace Zoe.Application.Interfaces;

public sealed record BusyBlock(DateTimeOffset Start, DateTimeOffset End, string Title, bool IsAllDay);

public interface ICalendarService
{
    Task<IReadOnlyList<BusyBlock>> GetBusyAsync(DateOnly date, CancellationToken ct = default);
}
