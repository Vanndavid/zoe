namespace Zoe.Application.Time;

public static class LocalDay
{
    // The local date "now", in the clock's local time zone.
    public static DateOnly Today(TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        return Of(clock.GetUtcNow(), clock.LocalTimeZone);
    }

    // The local date an instant falls on.
    public static DateOnly Of(DateTimeOffset instant, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var local = TimeZoneInfo.ConvertTime(instant, zone);
        return DateOnly.FromDateTime(local.DateTime);
    }

    // [Start, End) of a local date, correct on 23- and 25-hour DST days.
    public static (DateTimeOffset Start, DateTimeOffset End) Range(DateOnly date, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        return (At(date, TimeOnly.MinValue, zone), At(date.AddDays(1), TimeOnly.MinValue, zone));
    }

    // A local wall-clock time on a date. A time inside a DST gap moves forward to the first valid instant.
    public static DateTimeOffset At(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);

        if (zone.IsInvalidTime(local))
        {
            local = FindFirstValidLocalTime(local, zone);
            return new DateTimeOffset(local, zone.GetUtcOffset(local));
        }

        if (zone.IsAmbiguousTime(local))
        {
            // Larger UTC offset corresponds to the earlier (first) occurrence of the wall-clock time.
            var offset = zone.GetAmbiguousTimeOffsets(local).Max();
            return new DateTimeOffset(local, offset);
        }

        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    // The Monday of the week containing the date.
    public static DateOnly WeekStart(DateOnly date)
    {
        var daysSinceMonday = ((int)date.DayOfWeek + 6) % 7;
        return date.AddDays(-daysSinceMonday);
    }

    private static DateTime FindFirstValidLocalTime(DateTime invalidLocal, TimeZoneInfo zone)
    {
        var maxTicks = DateTime.MaxValue.Ticks;
        var low = invalidLocal.Ticks;
        var step = TimeSpan.TicksPerHour;
        var high = Math.Min(low + step, maxTicks);

        while (high < maxTicks && zone.IsInvalidTime(new DateTime(high, DateTimeKind.Unspecified)))
        {
            low = high;
            step = Math.Min(step * 2, maxTicks - low);
            high = low + step;
        }

        while (high - low > 1)
        {
            var mid = low + (high - low) / 2;
            if (zone.IsInvalidTime(new DateTime(mid, DateTimeKind.Unspecified)))
            {
                low = mid;
            }
            else
            {
                high = mid;
            }
        }

        return new DateTime(high, DateTimeKind.Unspecified);
    }
}
