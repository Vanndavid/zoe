using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Zoe.AI.Interfaces;
using Zoe.AI.Services;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Application.Services.Secrets;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Infrastructure.DependencyInjection;
using Zoe.Infrastructure.Services;

namespace Zoe.Tests;

public class CalendarTests
{
    private static readonly TimeZoneInfo Zone = LocalDayTests.CreateDstZone();
    private static readonly DateOnly Monday = new(2026, 6, 15);
    private static readonly DateOnly Tuesday = new(2026, 6, 16);
    private static readonly DateOnly Wednesday = new(2026, 6, 17);
    private static readonly DateOnly Thursday = new(2026, 6, 18);
    private static readonly DateOnly Saturday = new(2026, 6, 20);

    private const string SampleFeedUrl = "https://calendar.example.test/private-secret-token/basic.ics";

    private static string LoadSampleIcs() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "sample-calendar.ics"));

    private static FakeTimeProvider CreateClock(DateOnly date, TimeOnly time)
    {
        var clock = new FakeTimeProvider(LocalDay.At(date, time, Zone));
        clock.SetLocalTimeZone(Zone);
        return clock;
    }

    // ---- Fixture parsing: recurring, all-day, time-zone, cancelled, multi-day, floating -------

    [Fact]
    public async Task ParseFixture_ExpandsRecurringAllDayAndTimeZoneEventsAccurately()
    {
        var secrets = new InMemorySecretStore();
        secrets.Set(SecretNames.CalendarIcsUrl, SampleFeedUrl);
        var fetcher = new StubCalendarFeedFetcher(_ => LoadSampleIcs());
        var clock = CreateClock(Tuesday, new TimeOnly(8, 0));

        using var service = new IcsCalendarService(
            secrets,
            fetcher,
            clock,
            NullLogger<IcsCalendarService>.Instance);

        var tuesdayBlocks = await service.GetBusyAsync(Tuesday);

        // Cancelled event must be excluded; remaining 4 blocks:
        // 1 all-day (Company Planning Day) + 3 timed (Daily Standup, London Architecture Sync, Design Review).
        Assert.Equal(4, tuesdayBlocks.Count);
        Assert.DoesNotContain(tuesdayBlocks, b => b.Title.Contains("Cancelled", StringComparison.OrdinalIgnoreCase));

        // 1. All-day event
        var allDay = Assert.Single(tuesdayBlocks, b => b.IsAllDay);
        Assert.Equal("Company Planning Day", allDay.Title);
        Assert.Equal(LocalDay.At(Tuesday, TimeOnly.MinValue, Zone), allDay.Start);
        Assert.Equal(LocalDay.At(Wednesday, TimeOnly.MinValue, Zone), allDay.End);

        // 2. Recurring event (RRULE daily Mon-Fri, TZID=America/New_York 09:00-09:30 EDT == 09:00-09:30 in Zone)
        var standup = Assert.Single(tuesdayBlocks, b => b.Title == "Daily Standup");
        Assert.False(standup.IsAllDay);
        Assert.Equal(LocalDay.At(Tuesday, new TimeOnly(9, 0), Zone), standup.Start);
        Assert.Equal(LocalDay.At(Tuesday, new TimeOnly(9, 30), Zone), standup.End);

        // 3. Time-zone event (TZID=Europe/London 16:00-17:00 BST = 15:00-16:00 UTC = 11:00-12:00 in UTC-4 Zone)
        var londonSync = Assert.Single(tuesdayBlocks, b => b.Title == "London Architecture Sync");
        Assert.False(londonSync.IsAllDay);
        Assert.Equal(LocalDay.At(Tuesday, new TimeOnly(11, 0), Zone), londonSync.Start);
        Assert.Equal(LocalDay.At(Tuesday, new TimeOnly(12, 0), Zone), londonSync.End);

        // 4. UTC event (15:30-16:30Z = 11:30-12:30 in UTC-4 Zone, overlapping London Sync)
        var designReview = Assert.Single(tuesdayBlocks, b => b.Title == "Design Review");
        Assert.False(designReview.IsAllDay);
        Assert.Equal(LocalDay.At(Tuesday, new TimeOnly(11, 30), Zone), designReview.Start);
        Assert.Equal(LocalDay.At(Tuesday, new TimeOnly(12, 30), Zone), designReview.End);

        // Summary excludes all-day event and merges overlapping 11:00-12:00 + 11:30-12:30 into 90m (+ 30m standup = 2h).
        var summary = CalendarBusySummary.Summarize(tuesdayBlocks, Tuesday, Zone);
        Assert.Equal(3, summary.MeetingCount);
        Assert.Equal(TimeSpan.FromHours(2), summary.TotalBusyTime);

        // Recurrence does NOT expand onto Saturday.
        var saturdayBlocks = await service.GetBusyAsync(Saturday);
        Assert.Empty(saturdayBlocks);
    }

    [Fact]
    public async Task ParseFixture_HandlesMultiDayAllDayAndFloatingTimeEvents()
    {
        var secrets = new InMemorySecretStore();
        secrets.Set(SecretNames.CalendarIcsUrl, SampleFeedUrl);
        var fetcher = new StubCalendarFeedFetcher(_ => LoadSampleIcs());
        var clock = CreateClock(Wednesday, new TimeOnly(8, 0));

        using var service = new IcsCalendarService(
            secrets,
            fetcher,
            clock,
            NullLogger<IcsCalendarService>.Instance);

        var wednesdayBlocks = await service.GetBusyAsync(Wednesday);
        Assert.Contains(wednesdayBlocks, b => b.Title == "Annual Summit" && b.IsAllDay);
        Assert.Contains(wednesdayBlocks, b => b.Title == "Daily Standup" && !b.IsAllDay);

        var thursdayBlocks = await service.GetBusyAsync(Thursday);
        Assert.Contains(thursdayBlocks, b => b.Title == "Annual Summit" && b.IsAllDay);

        var lunch = Assert.Single(thursdayBlocks, b => b.Title == "Team Lunch");
        Assert.False(lunch.IsAllDay);
        Assert.Equal(LocalDay.At(Thursday, new TimeOnly(12, 0), Zone), lunch.Start);
        Assert.Equal(LocalDay.At(Thursday, new TimeOnly(13, 0), Zone), lunch.End);

        // Multi-day all-day event (Jun 17-19 exclusive) must not spill onto Friday Jun 19.
        var fridayBlocks = await service.GetBusyAsync(new DateOnly(2026, 6, 19));
        Assert.DoesNotContain(fridayBlocks, b => b.Title == "Annual Summit");
    }

    [Fact]
    public void CalendarBusySummary_ClipsOvernightMeetingsToLocalDayAndMergesOverlaps()
    {
        // Overnight meeting from Tue 23:30 to Wed 00:45 + overlapping Tue 23:00-23:45.
        var blocks = new List<BusyBlock>
        {
            new(
                LocalDay.At(Tuesday, new TimeOnly(23, 0), Zone),
                LocalDay.At(Tuesday, new TimeOnly(23, 45), Zone),
                "Late Call A",
                IsAllDay: false),
            new(
                LocalDay.At(Tuesday, new TimeOnly(23, 30), Zone),
                LocalDay.At(Wednesday, new TimeOnly(0, 45), Zone),
                "Overnight Release",
                IsAllDay: false),
            new(
                LocalDay.At(Tuesday, TimeOnly.MinValue, Zone),
                LocalDay.At(Wednesday, TimeOnly.MinValue, Zone),
                "All Day Flag",
                IsAllDay: true)
        };

        // On Tuesday: 23:00-23:45 merged with 23:30-24:00 = 23:00-24:00 = 60m (2 timed meetings, all-day excluded).
        var tuesdaySummary = CalendarBusySummary.Summarize(blocks, Tuesday, Zone);
        Assert.Equal(2, tuesdaySummary.MeetingCount);
        Assert.Equal(TimeSpan.FromMinutes(60), tuesdaySummary.TotalBusyTime);

        // On Wednesday: overnight meeting clips to 00:00-00:45 = 45m (1 timed meeting).
        var wednesdaySummary = CalendarBusySummary.Summarize(blocks, Wednesday, Zone);
        Assert.Equal(1, wednesdaySummary.MeetingCount);
        Assert.Equal(TimeSpan.FromMinutes(45), wednesdaySummary.TotalBusyTime);
    }

    [Fact]
    public async Task ParseLongMultiDayAllDayEvent_MatchesFourthDay()
    {
        const string ics = """
            BEGIN:VCALENDAR
            VERSION:2.0
            PRODID:-//Zoe//Test//EN
            BEGIN:VEVENT
            UID:weeklong@example.com
            DTSTAMP:20260601T000000Z
            SUMMARY:Weeklong Offsite
            DTSTART;VALUE=DATE:20260615
            DTEND;VALUE=DATE:20260620
            END:VEVENT
            END:VCALENDAR
            """;

        var secrets = new InMemorySecretStore();
        secrets.Set(SecretNames.CalendarIcsUrl, SampleFeedUrl);
        var fetcher = new StubCalendarFeedFetcher(_ => ics);
        var clock = CreateClock(Thursday, new TimeOnly(9, 0));

        using var service = new IcsCalendarService(
            secrets,
            fetcher,
            clock,
            NullLogger<IcsCalendarService>.Instance);

        // Day 4 (Thursday Jun 18) is > 1 day after DTSTART (Jun 15).
        var thursdayBlocks = await service.GetBusyAsync(Thursday);
        var block = Assert.Single(thursdayBlocks);
        Assert.True(block.IsAllDay);
        Assert.Equal("Weeklong Offsite", block.Title);
    }

    // ---- Caching, unconfigured, failure resilience, URL changes, and feed testing -------------

    [Fact]
    public async Task GetBusyAsync_WhenUnconfigured_ReturnsEmptyWithoutFetching()
    {
        var secrets = new InMemorySecretStore();
        var fetcher = new StubCalendarFeedFetcher(_ => LoadSampleIcs());
        var clock = CreateClock(Tuesday, new TimeOnly(8, 0));

        using var service = new IcsCalendarService(
            secrets,
            fetcher,
            clock,
            NullLogger<IcsCalendarService>.Instance);

        var blocks = await service.GetBusyAsync(Tuesday);

        Assert.Empty(blocks);
        Assert.Equal(0, fetcher.CallCount);
    }

    [Fact]
    public async Task GetBusyAsync_CachesForFifteenMinutesAndKeepsLastGoodCopyOnFailure()
    {
        var secrets = new InMemorySecretStore();
        secrets.Set(SecretNames.CalendarIcsUrl, SampleFeedUrl);
        var sampleIcs = LoadSampleIcs();
        var shouldFail = false;

        var fetcher = new StubCalendarFeedFetcher(_ =>
        {
            if (shouldFail)
            {
                throw new HttpRequestException("Simulated network outage");
            }

            return sampleIcs;
        });

        var clock = CreateClock(Tuesday, new TimeOnly(8, 0));
        using var service = new IcsCalendarService(
            secrets,
            fetcher,
            clock,
            NullLogger<IcsCalendarService>.Instance);

        var first = await service.GetBusyAsync(Tuesday);
        Assert.Equal(4, first.Count);
        Assert.Equal(1, fetcher.CallCount);

        // 14m59s later: still served from cache, no second HTTP fetch.
        clock.Advance(TimeSpan.FromMinutes(14) + TimeSpan.FromSeconds(59));
        var cached = await service.GetBusyAsync(Monday);
        Assert.Single(cached);
        Assert.Equal(1, fetcher.CallCount);

        // At 15m00s, refresh triggers; simulate a transient failure and confirm last good copy is kept.
        shouldFail = true;
        clock.Advance(TimeSpan.FromSeconds(1));
        var afterFailure = await service.GetBusyAsync(Tuesday);
        Assert.Equal(4, afterFailure.Count);
        Assert.Equal(2, fetcher.CallCount);

        // Another call right away does not hammer the failing server before the next 15-minute window.
        var stillCached = await service.GetBusyAsync(Tuesday);
        Assert.Equal(4, stillCached.Count);
        Assert.Equal(2, fetcher.CallCount);

        // 15 minutes later when server recovers, it refreshes cleanly.
        shouldFail = false;
        clock.Advance(IcsCalendarService.RefreshInterval);
        var recovered = await service.GetBusyAsync(Tuesday);
        Assert.Equal(4, recovered.Count);
        Assert.Equal(3, fetcher.CallCount);
    }

    [Fact]
    public async Task GetBusyAsync_InvalidatesCacheWhenUrlChangesOrIsRemoved()
    {
        var secrets = new InMemorySecretStore();
        secrets.Set(SecretNames.CalendarIcsUrl, SampleFeedUrl);
        var fetcher = new StubCalendarFeedFetcher(_ => LoadSampleIcs());
        var clock = CreateClock(Tuesday, new TimeOnly(8, 0));

        using var service = new IcsCalendarService(
            secrets,
            fetcher,
            clock,
            NullLogger<IcsCalendarService>.Instance);

        Assert.Equal(4, (await service.GetBusyAsync(Tuesday)).Count);
        Assert.Equal(1, fetcher.CallCount);

        // Changing the URL immediately forces a fresh fetch even within 15 minutes.
        secrets.Set(SecretNames.CalendarIcsUrl, "https://calendar.example.test/other-feed/basic.ics");
        Assert.Equal(4, (await service.GetBusyAsync(Tuesday)).Count);
        Assert.Equal(2, fetcher.CallCount);

        // Removing the URL immediately returns empty without fetching.
        secrets.Delete(SecretNames.CalendarIcsUrl);
        Assert.Empty(await service.GetBusyAsync(Tuesday));
        Assert.Equal(2, fetcher.CallCount);
    }

    [Fact]
    public async Task TestFeedAsync_CountsEventsThisWeekAndValidatesUrlAndContent()
    {
        var secrets = new InMemorySecretStore();
        var fetcher = new StubCalendarFeedFetcher(url => url.Contains("html", StringComparison.Ordinal)
            ? "<html><body>Sign in</body></html>"
            : LoadSampleIcs());
        var clock = CreateClock(Tuesday, new TimeOnly(8, 0));

        using var service = new IcsCalendarService(
            secrets,
            fetcher,
            clock,
            NullLogger<IcsCalendarService>.Instance);

        // Supports webcal:// normalization and counts all non-cancelled occurrences in the current week (Mon-Sun).
        var ok = await service.TestFeedAsync("webcal://calendar.example.test/private-secret-token/basic.ics");
        Assert.True(ok.Succeeded);
        Assert.Equal(10, ok.EventsThisWeek);
        Assert.Equal("https://calendar.example.test/private-secret-token/basic.ics", fetcher.LastUrl);

        // Rejects non-ICS HTML responses cleanly.
        var html = await service.TestFeedAsync("https://calendar.example.test/html-login");
        Assert.False(html.Succeeded);
        Assert.NotNull(html.ErrorMessage);

        // Rejects invalid schemes.
        var badScheme = await service.TestFeedAsync("file:///etc/passwd");
        Assert.False(badScheme.Succeeded);
        Assert.NotNull(badScheme.ErrorMessage);
    }

    // ---- Capacity subtraction & privacy (meeting titles never in LlmRequest) ------------------

    [Fact]
    public async Task CapacityCheck_SubtractsMeetingTimeExcludesAllDayAndClampsAtZero()
    {
        var clock = CreateClock(Tuesday, new TimeOnly(8, 30));

        // Usual Tuesday active capacity: (4h + 6h) / 2 = 5h.
        var spansByDate = new Dictionary<DateOnly, IReadOnlyList<ActivitySpan>>
        {
            [Tuesday.AddDays(-7)] = [ActiveSpan(Tuesday.AddDays(-7), 9, 0, TimeSpan.FromHours(4))],
            [Tuesday.AddDays(-14)] = [ActiveSpan(Tuesday.AddDays(-14), 9, 0, TimeSpan.FromHours(6))]
        };

        var calendar = new StubCalendarService(new Dictionary<DateOnly, IReadOnlyList<BusyBlock>>
        {
            [Tuesday] =
            [
                // All-day event must NOT subtract from capacity.
                new BusyBlock(
                    LocalDay.At(Tuesday, TimeOnly.MinValue, Zone),
                    LocalDay.At(Wednesday, TimeOnly.MinValue, Zone),
                    "Confidential Offsite All Day",
                    IsAllDay: true),
                // Two timed meetings: 09:00-10:00 (1h) + 14:00-15:30 (1h 30m) = 2h 30m.
                new BusyBlock(
                    LocalDay.At(Tuesday, new TimeOnly(9, 0), Zone),
                    LocalDay.At(Tuesday, new TimeOnly(10, 0), Zone),
                    "Private 1:1 with Alex",
                    IsAllDay: false),
                new BusyBlock(
                    LocalDay.At(Tuesday, new TimeOnly(14, 0), Zone),
                    LocalDay.At(Tuesday, new TimeOnly(15, 30), Zone),
                    "Secret Acquisition Review",
                    IsAllDay: false)
            ]
        });

        var llm = new CapturingLlmClient();
        var checkService = CreateCommitmentCheckService(spansByDate, llm, calendar, clock);

        var capacity = await checkService.CalculateWeekdayCapacityAsync(Tuesday);
        Assert.NotNull(capacity);
        Assert.Equal(TimeSpan.FromHours(5), capacity.AverageActiveTime);
        Assert.Equal(2, capacity.MeetingCount);
        Assert.Equal(TimeSpan.FromMinutes(150), capacity.MeetingTime);
        Assert.Equal(TimeSpan.FromMinutes(150), capacity.AvailableActiveTime);

        // When meetings exceed usual capacity (6h > 5h), remaining capacity clamps at zero.
        var heavyCalendar = new StubCalendarService(new Dictionary<DateOnly, IReadOnlyList<BusyBlock>>
        {
            [Tuesday] =
            [
                new BusyBlock(
                    LocalDay.At(Tuesday, new TimeOnly(9, 0), Zone),
                    LocalDay.At(Tuesday, new TimeOnly(15, 0), Zone),
                    "Six Hour Workshop",
                    IsAllDay: false)
            ]
        });

        var heavyService = CreateCommitmentCheckService(spansByDate, llm, heavyCalendar, clock);
        var clampedCapacity = await heavyService.CalculateWeekdayCapacityAsync(Tuesday);
        Assert.NotNull(clampedCapacity);
        Assert.Equal(TimeSpan.FromHours(6), clampedCapacity.MeetingTime);
        Assert.Equal(TimeSpan.Zero, clampedCapacity.AvailableActiveTime);
    }

    [Fact]
    public async Task CommitmentCheck_IncludesMeetingCountAndMinutesButNeverMeetingTitlesInLlmRequest()
    {
        var clock = CreateClock(Tuesday, new TimeOnly(8, 30));

        // Usual Tuesday active capacity: (4h + 6h) / 2 = 5h.
        var spansByDate = new Dictionary<DateOnly, IReadOnlyList<ActivitySpan>>
        {
            [Tuesday.AddDays(-7)] = [ActiveSpan(Tuesday.AddDays(-7), 9, 0, TimeSpan.FromHours(4))],
            [Tuesday.AddDays(-14)] = [ActiveSpan(Tuesday.AddDays(-14), 9, 0, TimeSpan.FromHours(6))]
        };

        const string secretTitle1 = "TOP_SECRET_BOARD_MEETING_991";
        const string secretTitle2 = "MEDICAL_APPOINTMENT_PRIVATE_442";
        const string secretAllDay = "PERSONAL_LEAVE_ALL_DAY_778";

        var calendar = new StubCalendarService(new Dictionary<DateOnly, IReadOnlyList<BusyBlock>>
        {
            [Tuesday] =
            [
                new BusyBlock(
                    LocalDay.At(Tuesday, TimeOnly.MinValue, Zone),
                    LocalDay.At(Wednesday, TimeOnly.MinValue, Zone),
                    secretAllDay,
                    IsAllDay: true),
                new BusyBlock(
                    LocalDay.At(Tuesday, new TimeOnly(10, 0), Zone),
                    LocalDay.At(Tuesday, new TimeOnly(11, 0), Zone),
                    secretTitle1,
                    IsAllDay: false),
                new BusyBlock(
                    LocalDay.At(Tuesday, new TimeOnly(13, 0), Zone),
                    LocalDay.At(Tuesday, new TimeOnly(14, 30), Zone),
                    secretTitle2,
                    IsAllDay: false)
            ]
        });

        var llm = new CapturingLlmClient();
        var checkService = CreateCommitmentCheckService(spansByDate, llm, calendar, clock);

        var commitment = new Commitment
        {
            LocalDate = Tuesday,
            Text = "Finish module refactor and write tests",
            DueAt = LocalDay.At(Tuesday, new TimeOnly(18, 0), Zone),
            CreatedAt = clock.GetUtcNow(),
            Source = CommitmentSource.MorningCheckIn
        };

        await checkService.CheckAsync(commitment);

        var request = Assert.Single(llm.Requests);
        Assert.Contains("2 meetings (2h 30m total)", request.Prompt);
        Assert.Contains("Remaining capacity after meetings: 2h 30m", request.Prompt);

        // Meeting titles must NEVER appear anywhere in the outbound LLM request.
        Assert.DoesNotContain(secretTitle1, request.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretTitle2, request.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretAllDay, request.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretTitle1, request.StablePrefix, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretTitle2, request.StablePrefix, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretAllDay, request.StablePrefix, StringComparison.OrdinalIgnoreCase);

        // Also verify privacy and meeting count when there is no 4-week span history yet.
        var llmNoHistory = new CapturingLlmClient();
        var noHistoryService = CreateCommitmentCheckService([], llmNoHistory, calendar, clock);
        await noHistoryService.CheckAsync(commitment);

        var noHistoryRequest = Assert.Single(llmNoHistory.Requests);
        Assert.Contains("2 meetings (2h 30m total)", noHistoryRequest.Prompt);
        Assert.DoesNotContain(secretTitle1, noHistoryRequest.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretTitle2, noHistoryRequest.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretAllDay, noHistoryRequest.Prompt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AddZoeInfrastructure_RegistersCalendarServiceAndTesterAsSameSingleton()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:ZoeDatabase"] = "Data Source=:memory:"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddZoeInfrastructure(config);

        using var provider = services.BuildServiceProvider();
        var calendarService = provider.GetRequiredService<ICalendarService>();
        var feedTester = provider.GetRequiredService<ICalendarFeedTester>();

        Assert.IsType<IcsCalendarService>(calendarService);
        Assert.Same(calendarService, feedTester);
    }

    // ---- Helpers ------------------------------------------------------------------------------

    private static CommitmentCheckService CreateCommitmentCheckService(
        Dictionary<DateOnly, IReadOnlyList<ActivitySpan>> spansByDate,
        ILlmClient llmClient,
        ICalendarService calendarService,
        TimeProvider clock)
    {
        return new CommitmentCheckService(
            new StubSpanService(spansByDate),
            new InMemoryCommitmentRepository(),
            new StubGoalRepository(),
            new FixedSettingsRepository(new UserSettings()),
            llmClient,
            NullLogger<CommitmentCheckService>.Instance,
            calendarService,
            clock);
    }

    private static ActivitySpan ActiveSpan(DateOnly date, int startHour, int startMinute, TimeSpan duration)
    {
        var start = LocalDay.At(date, new TimeOnly(startHour, startMinute), Zone);
        return new ActivitySpan
        {
            LocalDate = date,
            Start = start,
            End = start + duration,
            Kind = SpanKind.Active,
            Application = "Code",
            Category = nameof(ActivityCategory.Work)
        };
    }

    private sealed class StubCalendarFeedFetcher : ICalendarFeedFetcher
    {
        private readonly Func<string, string> _handler;

        public StubCalendarFeedFetcher(Func<string, string> handler) => _handler = handler;

        public int CallCount { get; private set; }

        public string? LastUrl { get; private set; }

        public Task<string> FetchAsync(string url, CancellationToken ct = default)
        {
            CallCount++;
            LastUrl = url;
            return Task.FromResult(_handler(url));
        }
    }

    private sealed class StubCalendarService : ICalendarService
    {
        private readonly Dictionary<DateOnly, IReadOnlyList<BusyBlock>> _blocks;

        public StubCalendarService(Dictionary<DateOnly, IReadOnlyList<BusyBlock>> blocks) => _blocks = blocks;

        public Task<IReadOnlyList<BusyBlock>> GetBusyAsync(DateOnly date, CancellationToken ct = default) =>
            Task.FromResult(_blocks.TryGetValue(date, out var list) ? list : Array.Empty<BusyBlock>());
    }

    private sealed class CapturingLlmClient : ILlmClient
    {
        public List<LlmRequest> Requests { get; } = [];

        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.FromResult(new LlmResponse(
                """{"verdict":"ok","suggestion":"","ifThen":null}""",
                Usage: null,
                IsFallback: false));
        }
    }

    private sealed class StubSpanService : ISpanService
    {
        private readonly Dictionary<DateOnly, IReadOnlyList<ActivitySpan>> _spans;

        public StubSpanService(Dictionary<DateOnly, IReadOnlyList<ActivitySpan>> spans) => _spans = spans;

        public Task<IReadOnlyList<ActivitySpan>> GetSpansAsync(DateOnly localDate, CancellationToken ct = default) =>
            Task.FromResult(_spans.TryGetValue(localDate, out var list) ? list : Array.Empty<ActivitySpan>());

        public Task<IReadOnlyList<ActivitySpan>> GetSpansAsync(DateOnly from, DateOnly to, CancellationToken ct = default)
        {
            var result = new List<ActivitySpan>();
            for (var day = from; day <= to; day = day.AddDays(1))
            {
                if (_spans.TryGetValue(day, out var list))
                {
                    result.AddRange(list);
                }
            }

            return Task.FromResult<IReadOnlyList<ActivitySpan>>(result);
        }

        public Task RebuildAsync(DateOnly from, DateOnly to, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubGoalRepository : IGoalRepository
    {
        public Task<IReadOnlyList<Goal>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Goal>>([]);

        public Task<IReadOnlyList<Goal>> GetActiveAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Goal>>([]);

        public Task<Goal?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult<Goal?>(null);

        public Task AddAsync(Goal goal, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpdateAsync(Goal goal, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
