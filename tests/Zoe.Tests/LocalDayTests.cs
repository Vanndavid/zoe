using Microsoft.Extensions.Time.Testing;
using Zoe.Application.Time;

namespace Zoe.Tests;

public class LocalDayTests
{
    private static readonly TimeZoneInfo DstZone = CreateDstZone();

    /// <summary>
    /// Custom UTC-5 / UTC-4 zone with DST rules that behave identically on Windows and Linux:
    /// spring forward on the 2nd Sunday of March at 02:00 -> 03:00 (2026-03-08, 23h day),
    /// fall back on the 1st Sunday of November at 02:00 -> 01:00 (2026-11-01, 25h day).
    /// </summary>
    internal static TimeZoneInfo CreateDstZone()
    {
        var startTransition = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(
            timeOfDay: new DateTime(1, 1, 1, 2, 0, 0),
            month: 3,
            week: 2,
            dayOfWeek: DayOfWeek.Sunday);

        var endTransition = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(
            timeOfDay: new DateTime(1, 1, 1, 2, 0, 0),
            month: 11,
            week: 1,
            dayOfWeek: DayOfWeek.Sunday);

        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            dateStart: DateTime.MinValue.Date,
            dateEnd: DateTime.MaxValue.Date,
            daylightDelta: TimeSpan.FromHours(1),
            daylightTransitionStart: startTransition,
            daylightTransitionEnd: endTransition);

        return TimeZoneInfo.CreateCustomTimeZone(
            id: "Zoe-Test-DST",
            baseUtcOffset: TimeSpan.FromHours(-5),
            displayName: "(UTC-05:00) Zoe Test DST",
            standardDisplayName: "Zoe Test Standard Time",
            daylightDisplayName: "Zoe Test Daylight Time",
            adjustmentRules: [rule]);
    }

    [Fact]
    public void Today_UsesClockLocalTimeZone()
    {
        // 2026-06-15 02:30 UTC is still 2026-06-14 22:30 in UTC-4 (DST).
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 15, 2, 30, 0, TimeSpan.Zero));
        clock.SetLocalTimeZone(DstZone);

        Assert.Equal(new DateOnly(2026, 6, 14), LocalDay.Today(clock));
    }

    [Fact]
    public void Of_ResolvesLocalDateAcrossUtcMidnight()
    {
        // Just before local midnight on 2026-01-15 in UTC-5 -> 2026-01-16 04:59:59 UTC.
        var beforeMidnight = new DateTimeOffset(2026, 1, 16, 4, 59, 59, TimeSpan.Zero);
        // Exact local midnight of 2026-01-16 in UTC-5 -> 2026-01-16 05:00:00 UTC.
        var atMidnight = new DateTimeOffset(2026, 1, 16, 5, 0, 0, TimeSpan.Zero);

        Assert.Equal(new DateOnly(2026, 1, 15), LocalDay.Of(beforeMidnight, DstZone));
        Assert.Equal(new DateOnly(2026, 1, 16), LocalDay.Of(atMidnight, DstZone));
    }

    [Fact]
    public void Range_NormalDay_Spans24Hours()
    {
        var (start, end) = LocalDay.Range(new DateOnly(2026, 6, 15), DstZone);

        Assert.Equal(new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.FromHours(-4)), start);
        Assert.Equal(new DateTimeOffset(2026, 6, 16, 0, 0, 0, TimeSpan.FromHours(-4)), end);
        Assert.Equal(TimeSpan.FromHours(24), end - start);
    }

    [Fact]
    public void Range_SpringForwardDay_Spans23Hours()
    {
        // 2026-03-08: 02:00 jumps to 03:00 (UTC-5 -> UTC-4).
        var (start, end) = LocalDay.Range(new DateOnly(2026, 3, 8), DstZone);

        Assert.Equal(new DateTimeOffset(2026, 3, 8, 0, 0, 0, TimeSpan.FromHours(-5)), start);
        Assert.Equal(new DateTimeOffset(2026, 3, 9, 0, 0, 0, TimeSpan.FromHours(-4)), end);
        Assert.Equal(TimeSpan.FromHours(23), end - start);
    }

    [Fact]
    public void Range_FallBackDay_Spans25Hours()
    {
        // 2026-11-01: 02:00 repeats 01:00 (UTC-4 -> UTC-5).
        var (start, end) = LocalDay.Range(new DateOnly(2026, 11, 1), DstZone);

        Assert.Equal(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.FromHours(-4)), start);
        Assert.Equal(new DateTimeOffset(2026, 11, 2, 0, 0, 0, TimeSpan.FromHours(-5)), end);
        Assert.Equal(TimeSpan.FromHours(25), end - start);
    }

    [Theory]
    [InlineData(2, 0, 0)]
    [InlineData(2, 30, 0)]
    [InlineData(2, 59, 59)]
    public void At_TimeInsideDstGap_MovesForwardToFirstValidInstant(int hour, int minute, int second)
    {
        var springForward = new DateOnly(2026, 3, 8);
        var result = LocalDay.At(springForward, new TimeOnly(hour, minute, second), DstZone);

        // First valid instant after the [02:00, 03:00) gap is 03:00:00-04:00.
        Assert.Equal(new DateTimeOffset(2026, 3, 8, 3, 0, 0, TimeSpan.FromHours(-4)), result);
    }

    [Fact]
    public void At_AmbiguousTimeOnFallBackDay_ReturnsFirstOccurrence()
    {
        // 01:30 occurs twice on 2026-11-01: first at -04:00 (DST), then at -05:00 (Standard).
        var result = LocalDay.At(new DateOnly(2026, 11, 1), new TimeOnly(1, 30), DstZone);

        Assert.Equal(new DateTimeOffset(2026, 11, 1, 1, 30, 0, TimeSpan.FromHours(-4)), result);
    }

    [Theory]
    [InlineData(2026, 3, 2, 2026, 3, 2)]   // Monday
    [InlineData(2026, 3, 3, 2026, 3, 2)]   // Tuesday
    [InlineData(2026, 3, 4, 2026, 3, 2)]   // Wednesday
    [InlineData(2026, 3, 5, 2026, 3, 2)]   // Thursday
    [InlineData(2026, 3, 6, 2026, 3, 2)]   // Friday
    [InlineData(2026, 3, 7, 2026, 3, 2)]   // Saturday
    [InlineData(2026, 3, 8, 2026, 3, 2)]   // Sunday
    [InlineData(2026, 1, 1, 2025, 12, 29)] // Year boundary (Thursday -> prior Monday)
    public void WeekStart_ReturnsMondayOfContainingWeek(
        int year, int month, int day,
        int expectedYear, int expectedMonth, int expectedDay)
    {
        var actual = LocalDay.WeekStart(new DateOnly(year, month, day));

        Assert.Equal(new DateOnly(expectedYear, expectedMonth, expectedDay), actual);
    }
}
