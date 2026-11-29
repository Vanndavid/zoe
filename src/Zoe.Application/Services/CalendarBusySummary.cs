using Zoe.Application.Interfaces;
using Zoe.Application.Time;

namespace Zoe.Application.Services;

public sealed record DayMeetingSummary(int MeetingCount, TimeSpan TotalBusyTime);

public sealed record ClippedBusyBlock(DateTimeOffset Start, DateTimeOffset End, BusyBlock Block);

/// <summary>
/// Computes clipped, overlap-merged meeting totals for a single local day.
/// All-day events are excluded from busy time.
/// </summary>
public static class CalendarBusySummary
{
    public static IReadOnlyList<ClippedBusyBlock> ClipTimedBlocks(
        IReadOnlyList<BusyBlock> blocks,
        DateOnly date,
        TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        ArgumentNullException.ThrowIfNull(zone);

        if (blocks.Count == 0)
        {
            return [];
        }

        var (dayStart, dayEnd) = LocalDay.Range(date, zone);
        var clipped = new List<ClippedBusyBlock>();

        foreach (var block in blocks)
        {
            if (block.IsAllDay)
            {
                continue;
            }

            var start = block.Start < dayStart ? dayStart : block.Start;
            var end = block.End > dayEnd ? dayEnd : block.End;
            if (end <= start)
            {
                continue;
            }

            clipped.Add(new ClippedBusyBlock(start, end, block));
        }

        clipped.Sort(static (a, b) =>
        {
            var byStart = a.Start.CompareTo(b.Start);
            return byStart != 0 ? byStart : a.End.CompareTo(b.End);
        });

        return clipped;
    }

    public static DayMeetingSummary Summarize(
        IReadOnlyList<BusyBlock> blocks,
        DateOnly date,
        TimeZoneInfo zone)
    {
        var clipped = ClipTimedBlocks(blocks, date, zone);
        if (clipped.Count == 0)
        {
            return new DayMeetingSummary(0, TimeSpan.Zero);
        }

        long mergedTicks = 0;
        var currentStart = clipped[0].Start;
        var currentEnd = clipped[0].End;

        for (var i = 1; i < clipped.Count; i++)
        {
            var next = clipped[i];
            if (next.Start <= currentEnd)
            {
                if (next.End > currentEnd)
                {
                    currentEnd = next.End;
                }
            }
            else
            {
                mergedTicks += (currentEnd - currentStart).Ticks;
                currentStart = next.Start;
                currentEnd = next.End;
            }
        }

        mergedTicks += (currentEnd - currentStart).Ticks;
        return new DayMeetingSummary(clipped.Count, TimeSpan.FromTicks(mergedTicks));
    }
}
