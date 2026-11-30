namespace Zoe.Application.Interfaces;

public sealed record NudgeWeek(
    DateOnly WeekStart,
    int Nudges,
    int Returned,
    double Rate,
    IReadOnlyDictionary<string, int> ButtonPresses,
    int ThisIsWorkCorrections);

public interface INudgeEffectivenessService
{
    Task<NudgeWeek> GetWeekAsync(DateOnly weekStart, CancellationToken ct = default);
}
