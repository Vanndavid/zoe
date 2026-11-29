using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Application.Time;

namespace Zoe.Infrastructure.Services;

/// <summary>
/// Reads a configured read-only iCalendar (.ics) feed, caches the last good parsed calendar in memory
/// (refreshing at most every 15 minutes), and expands occurrences for any requested local date.
/// </summary>
public sealed class IcsCalendarService : ICalendarService, ICalendarFeedTester, IDisposable
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(15);

    private readonly ISecretStore _secretStore;
    private readonly ICalendarFeedFetcher _feedFetcher;
    private readonly TimeProvider _clock;
    private readonly ILogger<IcsCalendarService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _cachedUrl;
    private CalendarCollection? _cachedCalendars;
    private DateTimeOffset? _lastFetchAttemptAt;

    public IcsCalendarService(
        ISecretStore secretStore,
        ICalendarFeedFetcher feedFetcher,
        TimeProvider clock,
        ILogger<IcsCalendarService> logger)
    {
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _feedFetcher = feedFetcher ?? throw new ArgumentNullException(nameof(feedFetcher));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public static bool TryNormalizeFeedUrl(string? rawUrl, out string normalizedUrl, out string? error)
    {
        normalizedUrl = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            error = "Enter a calendar .ics feed URL.";
            return false;
        }

        var trimmed = rawUrl.Trim();
        if (trimmed.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "https://" + trimmed["webcal://".Length..];
        }
        else if (trimmed.StartsWith("webcals://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "https://" + trimmed["webcals://".Length..];
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            error = "Calendar URL must be an http://, https://, or webcal:// address.";
            return false;
        }

        normalizedUrl = uri.AbsoluteUri;
        return true;
    }

    public async Task<IReadOnlyList<BusyBlock>> GetBusyAsync(DateOnly date, CancellationToken ct = default)
    {
        var calendars = await GetCalendarsAsync(ct);
        if (calendars is null || calendars.Count == 0)
        {
            return [];
        }

        var zone = _clock.LocalTimeZone;
        var (dayStart, dayEnd) = LocalDay.Range(date, zone);
        return ExpandRange(calendars, dayStart, dayEnd, zone);
    }

    public async Task<CalendarFeedTestResult> TestFeedAsync(string? url = null, CancellationToken ct = default)
    {
        var rawUrl = string.IsNullOrWhiteSpace(url)
            ? TryReadConfiguredUrl()
            : url;

        if (!TryNormalizeFeedUrl(rawUrl, out var normalizedUrl, out var validationError))
        {
            return new CalendarFeedTestResult(false, 0, validationError);
        }

        string icsText;
        try
        {
            icsText = await _feedFetcher.FetchAsync(normalizedUrl, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Calendar feed test fetch failed ({ErrorType})", ex.GetType().Name);
            return new CalendarFeedTestResult(false, 0, DescribeSafeError(ex));
        }

        CalendarCollection calendars;
        try
        {
            calendars = ParseCalendars(icsText);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Calendar feed test parse failed ({ErrorType})", ex.GetType().Name);
            return new CalendarFeedTestResult(false, 0, DescribeSafeError(ex));
        }

        var zone = _clock.LocalTimeZone;
        var today = LocalDay.Today(_clock);
        var weekStart = LocalDay.WeekStart(today);
        var (rangeStart, _) = LocalDay.Range(weekStart, zone);
        var (_, rangeEnd) = LocalDay.Range(weekStart.AddDays(6), zone);

        var weekEvents = ExpandRange(calendars, rangeStart, rangeEnd, zone);

        // If the tested URL matches the saved feed URL, warm the cache so Today view reuses it.
        var savedUrl = TryReadConfiguredUrl();
        if (TryNormalizeFeedUrl(savedUrl, out var normalizedSavedUrl, out _) &&
            string.Equals(normalizedUrl, normalizedSavedUrl, StringComparison.Ordinal))
        {
            await _gate.WaitAsync(ct);
            try
            {
                _cachedUrl = normalizedSavedUrl;
                _cachedCalendars = calendars;
                _lastFetchAttemptAt = _clock.GetUtcNow();
            }
            finally
            {
                _gate.Release();
            }
        }

        return new CalendarFeedTestResult(true, weekEvents.Count);
    }

    public void Dispose()
    {
        _gate.Dispose();
    }

    private async Task<CalendarCollection?> GetCalendarsAsync(CancellationToken ct)
    {
        var rawUrl = TryReadConfiguredUrl();
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            await _gate.WaitAsync(ct);
            try
            {
                ClearCache();
            }
            finally
            {
                _gate.Release();
            }

            return null;
        }

        if (!TryNormalizeFeedUrl(rawUrl, out var normalizedUrl, out _))
        {
            _logger.LogWarning("Configured calendar feed URL is invalid; ignoring calendar feed");
            await _gate.WaitAsync(ct);
            try
            {
                ClearCache();
            }
            finally
            {
                _gate.Release();
            }

            return null;
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (!string.Equals(_cachedUrl, normalizedUrl, StringComparison.Ordinal))
            {
                _cachedUrl = normalizedUrl;
                _cachedCalendars = null;
                _lastFetchAttemptAt = null;
            }

            var now = _clock.GetUtcNow();
            if (_lastFetchAttemptAt is { } lastAttempt && now - lastAttempt < RefreshInterval)
            {
                return _cachedCalendars;
            }

            _lastFetchAttemptAt = now;

            try
            {
                var icsText = await _feedFetcher.FetchAsync(normalizedUrl, ct);
                _cachedCalendars = ParseCalendars(icsText);
                _logger.LogDebug("Refreshed calendar feed ({CalendarCount} calendar(s))", _cachedCalendars.Count);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Don't consume the refresh window if the caller cancelled before completion.
                _lastFetchAttemptAt = null;
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "Failed to refresh calendar feed ({ErrorType}); keeping last good copy",
                    ex.GetType().Name);
            }

            return _cachedCalendars;
        }
        finally
        {
            _gate.Release();
        }
    }

    private string? TryReadConfiguredUrl()
    {
        try
        {
            return _secretStore.Get(SecretNames.CalendarIcsUrl);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Failed to read calendar feed URL from secret store ({ErrorType})", ex.GetType().Name);
            return null;
        }
    }

    private void ClearCache()
    {
        _cachedUrl = null;
        _cachedCalendars = null;
        _lastFetchAttemptAt = null;
    }

    private static CalendarCollection ParseCalendars(string icsText)
    {
        if (string.IsNullOrWhiteSpace(icsText) ||
            icsText.IndexOf("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase) < 0)
        {
            throw new FormatException("The URL did not return a valid iCalendar (.ics) feed.");
        }

        var calendars = CalendarCollection.Load(icsText);
        if (calendars is null || calendars.Count == 0)
        {
            throw new FormatException("The URL did not contain any iCalendar data.");
        }

        return calendars;
    }

    private static IReadOnlyList<BusyBlock> ExpandRange(
        CalendarCollection calendars,
        DateTimeOffset rangeStart,
        DateTimeOffset rangeEnd,
        TimeZoneInfo zone)
    {
        // Query with a ±1 day buffer in UTC so all-day, floating, and offset events near midnight
        // are always evaluated before exact intersection against [rangeStart, rangeEnd) in local time.
        var searchStart = new CalDateTime(rangeStart.UtcDateTime.AddDays(-1), "UTC");
        var searchEnd = new CalDateTime(rangeEnd.UtcDateTime.AddDays(1), "UTC");

        var blocks = new List<BusyBlock>();

        foreach (var calendar in calendars)
        {
            foreach (var occurrence in calendar.GetOccurrences(searchStart).TakeWhileBefore(searchEnd))
            {
                if (occurrence.Source is not CalendarEvent calEvent)
                {
                    continue;
                }

                if (string.Equals(calEvent.Status, EventStatus.Cancelled, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!TryResolvePeriod(occurrence.Period, calEvent, zone, out var start, out var end, out var isAllDay))
                {
                    continue;
                }

                if (end <= start || start >= rangeEnd || end <= rangeStart)
                {
                    continue;
                }

                var title = string.IsNullOrWhiteSpace(calEvent.Summary)
                    ? "Busy"
                    : calEvent.Summary.Trim();

                blocks.Add(new BusyBlock(start, end, title, isAllDay));
            }
        }

        blocks.Sort(static (a, b) =>
        {
            var byAllDay = b.IsAllDay.CompareTo(a.IsAllDay);
            if (byAllDay != 0)
            {
                return byAllDay;
            }

            var byStart = a.Start.CompareTo(b.Start);
            if (byStart != 0)
            {
                return byStart;
            }

            var byEnd = a.End.CompareTo(b.End);
            return byEnd != 0 ? byEnd : string.Compare(a.Title, b.Title, StringComparison.Ordinal);
        });

        return blocks;
    }

    private static bool TryResolvePeriod(
        Period? period,
        CalendarEvent calEvent,
        TimeZoneInfo zone,
        out DateTimeOffset start,
        out DateTimeOffset end,
        out bool isAllDay)
    {
        start = default;
        end = default;
        isAllDay = false;

        if (period?.StartTime is null)
        {
            return false;
        }

        isAllDay = calEvent.IsAllDay || !period.StartTime.HasTime;

        if (isAllDay)
        {
            var startDate = DateOnly.FromDateTime(period.StartTime.Value);
            var endDate = period.EffectiveEndTime is { } effectiveEnd
                ? DateOnly.FromDateTime(effectiveEnd.Value)
                : startDate.AddDays(1);

            if (endDate <= startDate)
            {
                endDate = startDate.AddDays(1);
            }

            start = LocalDay.At(startDate, TimeOnly.MinValue, zone);
            end = LocalDay.At(endDate, TimeOnly.MinValue, zone);
            return true;
        }

        var effectiveEndTime = period.EffectiveEndTime;
        if (effectiveEndTime is null)
        {
            return false;
        }

        start = ConvertCalDateTime(period.StartTime, zone);
        end = ConvertCalDateTime(effectiveEndTime, zone);
        return true;
    }

    private static DateTimeOffset ConvertCalDateTime(CalDateTime value, TimeZoneInfo localZone)
    {
        DateTimeOffset instant;
        if (value.IsUtc)
        {
            instant = new DateTimeOffset(DateTime.SpecifyKind(value.Value, DateTimeKind.Utc));
        }
        else if (!string.IsNullOrWhiteSpace(value.TzId))
        {
            instant = new DateTimeOffset(DateTime.SpecifyKind(value.AsUtc, DateTimeKind.Utc));
        }
        else
        {
            // Floating time (RFC 5545 §3.3.5): wall-clock time in the user's local time zone.
            instant = LocalDay.At(
                DateOnly.FromDateTime(value.Value),
                TimeOnly.FromDateTime(value.Value),
                localZone);
        }

        return TimeZoneInfo.ConvertTime(instant, localZone);
    }

    private static string DescribeSafeError(Exception ex) => ex switch
    {
        CalendarFeedFetchException fetchEx => fetchEx.Message,
        FormatException formatEx => formatEx.Message,
        TaskCanceledException => "The request timed out.",
        HttpRequestException httpEx when httpEx.StatusCode is { } code =>
            $"Server returned HTTP {(int)code} ({code}).",
        HttpRequestException => "Could not reach the calendar server.",
        _ => "Could not read the calendar feed."
    };
}
