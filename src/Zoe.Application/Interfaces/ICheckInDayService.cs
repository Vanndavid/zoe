using Zoe.Domain.Enums;

namespace Zoe.Application.Interfaces;

public interface ICheckInDayService
{
    Task<CheckInDayStatus> GetStatusAsync(DateOnly localDate, CancellationToken ct = default);

    Task<IReadOnlyList<(DateOnly Date, CheckInDayStatus Status)>> GetRangeAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken ct = default);
}
