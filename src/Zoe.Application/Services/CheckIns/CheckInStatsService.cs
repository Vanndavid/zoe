using Zoe.Application.Interfaces;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services.CheckIns;

/// <summary>
/// Computes the user's check-in streak (rewarding honest engagement with "never miss twice"
/// tolerance) and rolling commitment kept rate.
/// </summary>
public sealed class CheckInStatsService : ICheckInStatsService
{
    private const int MaxLookbackDays = 3650;

    // Expanding chunks keep common recent streaks to a single range query while bounding
    // total queries to at most six even on an empty history.
    private static readonly int[] ChunkSizes = [60, 180, 365, 730, 1095, 1220];

    private readonly ICheckInDayService _dayService;
    private readonly ICommitmentRepository _commitments;

    public CheckInStatsService(
        ICheckInDayService dayService,
        ICommitmentRepository commitments)
    {
        _dayService = dayService ?? throw new ArgumentNullException(nameof(dayService));
        _commitments = commitments ?? throw new ArgumentNullException(nameof(commitments));
    }

    public async Task<StreakInfo> GetStreakAsync(DateOnly today, CancellationToken ct = default)
    {
        var earliestAllowed = today.DayNumber > MaxLookbackDays
            ? today.AddDays(-MaxLookbackDays)
            : new DateOnly(1, 1, 2);

        var answeredDays = 0;
        var consecutiveSilent = 0;
        CheckInDayStatus? mostRecentCountedStatus = null;
        var cursor = today;
        var isFirstChunk = true;

        foreach (var chunkSize in ChunkSizes)
        {
            if (cursor < earliestAllowed)
            {
                break;
            }

            var from = cursor.DayNumber - (chunkSize - 1) > earliestAllowed.DayNumber
                ? cursor.AddDays(-(chunkSize - 1))
                : earliestAllowed;

            var range = await _dayService.GetRangeAsync(from, cursor, ct);

            for (var i = range.Count - 1; i >= 0; i--)
            {
                var (date, status) = range[i];

                // Start from today only if it is already Answered; otherwise start from yesterday.
                if (isFirstChunk && date == today && status != CheckInDayStatus.Answered)
                {
                    continue;
                }

                switch (status)
                {
                    case CheckInDayStatus.Answered:
                        mostRecentCountedStatus ??= CheckInDayStatus.Answered;
                        answeredDays++;
                        consecutiveSilent = 0;
                        break;

                    case CheckInDayStatus.Silent:
                        mostRecentCountedStatus ??= CheckInDayStatus.Silent;
                        consecutiveSilent++;
                        if (consecutiveSilent >= 2)
                        {
                            var atRiskOnStop = answeredDays > 0 && mostRecentCountedStatus == CheckInDayStatus.Silent;
                            return new StreakInfo(answeredDays, atRiskOnStop);
                        }

                        break;

                    case CheckInDayStatus.NotShown:
                    case CheckInDayStatus.NotScheduled:
                        break;
                }
            }

            isFirstChunk = false;
            if (from <= earliestAllowed)
            {
                break;
            }

            cursor = from.AddDays(-1);
        }

        var atRisk = answeredDays > 0 && mostRecentCountedStatus == CheckInDayStatus.Silent;
        return new StreakInfo(answeredDays, atRisk);
    }

    public async Task<KeptRate> GetKeptRateAsync(DateOnly today, int days, CancellationToken ct = default)
    {
        if (days <= 0)
        {
            return new KeptRate(0, 0, 0, 0d);
        }

        var exclusiveStart = today.DayNumber > days
            ? today.AddDays(-days)
            : DateOnly.MinValue;
        var from = exclusiveStart == DateOnly.MinValue
            ? DateOnly.MinValue
            : exclusiveStart.AddDays(1);

        var commitments = await _commitments.GetRangeAsync(from, today, ct);

        var resolved = 0;
        var kept = 0;
        var partial = 0;

        foreach (var commitment in commitments)
        {
            if (commitment.LocalDate <= exclusiveStart || commitment.LocalDate > today)
            {
                continue;
            }

            switch (commitment.Status)
            {
                case CommitmentStatus.Kept:
                    kept++;
                    resolved++;
                    break;

                case CommitmentStatus.Partial:
                    partial++;
                    resolved++;
                    break;

                case CommitmentStatus.Missed:
                    resolved++;
                    break;
            }
        }

        var rate = resolved == 0
            ? 0d
            : (kept + 0.5d * partial) / resolved;

        return new KeptRate(resolved, kept, partial, rate);
    }
}
