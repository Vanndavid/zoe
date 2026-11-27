using Zoe.Domain.Enums;

namespace Zoe.Application.Interfaces;

public interface ICheckInHandler
{
    CheckInKind Kind { get; }

    Task RunAsync(DateOnly localDate, CancellationToken ct = default);
}
