using System.Runtime.Versioning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Win32;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.Spans;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;
using Zoe.Infrastructure.DependencyInjection;
using Zoe.Infrastructure.Persistence;
using Zoe.Windows.Monitors;
using Zoe.Windows.Services;

namespace Zoe.Tests;

public class SpanBuilderTests
{
    private readonly TimeZoneInfo _zone = LocalDayTests.CreateDstZone();

    [Fact]
    public void BuildForDay_PlainWindowSequence_CreatesContiguousActiveSpans()
    {
        var day = new DateOnly(2026, 6, 15);
        var session = Guid.NewGuid();
        var goalId = Guid.NewGuid();
        var labeler = new StubSpanLabeler(app =>
            app == "devenv" ? new SpanLabel("Work", goalId) : new SpanLabel("Browsing", null));

        var events = new[]
        {
            WindowEvent("devenv", "Program.cs", At(day, 9, 0), session),
            WindowEvent("chrome", "Docs", At(day, 10, 30), session),
            WindowEvent("WindowsTerminal", "pwsh", At(day, 11, 0), session),
            MonitoringStoppedEvent(At(day, 11, 45), session)
        };

        var spans = SpanBuilder.BuildForDay(events, day, _zone, labeler);

        Assert.Equal(3, spans.Count);

        Assert.Equal(SpanKind.Active, spans[0].Kind);
        Assert.Equal("devenv", spans[0].Application);
        Assert.Equal("Program.cs", spans[0].WindowTitle);
        Assert.Equal(At(day, 9, 0), spans[0].Start);
        Assert.Equal(At(day, 10, 30), spans[0].End);
        Assert.Equal(TimeSpan.FromMinutes(90), spans[0].Duration);
        Assert.Equal("Work", spans[0].Category);
        Assert.Equal(goalId, spans[0].GoalId);
        Assert.Equal(session, spans[0].SessionId);

        Assert.Equal("chrome", spans[1].Application);
        Assert.Equal(TimeSpan.FromMinutes(30), spans[1].Duration);
        Assert.Equal("Browsing", spans[1].Category);
        Assert.Null(spans[1].GoalId);

        Assert.Equal("WindowsTerminal", spans[2].Application);
        Assert.Equal(TimeSpan.FromMinutes(45), spans[2].Duration);
    }

    [Fact]
    public void BuildForDay_IdleWithIdleSince_EndsActiveAtIdleSinceAndResumesLastWindowAfterIdleEnded()
    {
        var day = new DateOnly(2026, 6, 15);
        var session = Guid.NewGuid();
        var idleSince = At(day, 10, 0);

        var events = new[]
        {
            WindowEvent("Code", "SpanBuilder.cs", At(day, 9, 0), session),
            ActivityEvent.Create(
                EventType.IdleStarted,
                "IdleMonitor",
                EventPayload.FromDictionary(new Dictionary<string, string>
                {
                    ["idleSince"] = idleSince.ToString("O")
                }),
                sessionId: session,
                timestamp: At(day, 10, 3)),
            ActivityEvent.Create(EventType.IdleEnded, "IdleMonitor", sessionId: session, timestamp: At(day, 10, 20)),
            MonitoringStoppedEvent(At(day, 10, 45), session)
        };

        var spans = SpanBuilder.BuildForDay(events, day, _zone);

        Assert.Equal(3, spans.Count);

        Assert.Equal(SpanKind.Active, spans[0].Kind);
        Assert.Equal("Code", spans[0].Application);
        Assert.Equal(At(day, 9, 0), spans[0].Start);
        Assert.Equal(At(day, 10, 0), spans[0].End);

        Assert.Equal(SpanKind.Idle, spans[1].Kind);
        Assert.Null(spans[1].Application);
        Assert.Null(spans[1].WindowTitle);
        Assert.Equal(At(day, 10, 0), spans[1].Start);
        Assert.Equal(At(day, 10, 20), spans[1].End);

        Assert.Equal(SpanKind.Active, spans[2].Kind);
        Assert.Equal("Code", spans[2].Application);
        Assert.Equal("SpanBuilder.cs", spans[2].WindowTitle);
        Assert.Equal(At(day, 10, 20), spans[2].Start);
        Assert.Equal(At(day, 10, 45), spans[2].End);
    }

    [Fact]
    public void BuildForDay_IdleWithoutIdleSince_DefaultsToTwoMinutesBeforeEvent()
    {
        var day = new DateOnly(2026, 6, 15);
        var session = Guid.NewGuid();

        var events = new[]
        {
            WindowEvent("Code", "App.cs", At(day, 9, 0), session),
            ActivityEvent.Create(EventType.IdleStarted, "IdleMonitor", sessionId: session, timestamp: At(day, 10, 0)),
            ActivityEvent.Create(EventType.IdleEnded, "IdleMonitor", sessionId: session, timestamp: At(day, 10, 15)),
            MonitoringStoppedEvent(At(day, 10, 15), session)
        };

        var spans = SpanBuilder.BuildForDay(events, day, _zone);

        Assert.Equal(2, spans.Count);

        Assert.Equal(SpanKind.Active, spans[0].Kind);
        Assert.Equal(At(day, 9, 0), spans[0].Start);
        Assert.Equal(At(day, 9, 58), spans[0].End);
        Assert.Equal(TimeSpan.FromMinutes(58), spans[0].Duration);

        Assert.Equal(SpanKind.Idle, spans[1].Kind);
        Assert.Equal(At(day, 9, 58), spans[1].Start);
        Assert.Equal(At(day, 10, 15), spans[1].End);
        Assert.Equal(TimeSpan.FromMinutes(17), spans[1].Duration);
    }

    [Fact]
    public void BuildForDay_SuspendAndResume_LeavesGapDuringSleepAndResumesLastWindow()
    {
        var day = new DateOnly(2026, 6, 15);
        var session = Guid.NewGuid();

        var events = new[]
        {
            WindowEvent("devenv", "Zoe.sln", At(day, 9, 0), session),
            ActivityEvent.Create(EventType.SystemSuspended, "PowerEventsMonitor", sessionId: session, timestamp: At(day, 10, 0)),
            ActivityEvent.Create(EventType.SystemResumed, "PowerEventsMonitor", sessionId: session, timestamp: At(day, 10, 10)),
            MonitoringStoppedEvent(At(day, 11, 0), session)
        };

        var spans = SpanBuilder.BuildForDay(events, day, _zone);

        Assert.Equal(2, spans.Count);

        Assert.Equal(SpanKind.Active, spans[0].Kind);
        Assert.Equal("devenv", spans[0].Application);
        Assert.Equal(At(day, 9, 0), spans[0].Start);
        Assert.Equal(At(day, 10, 0), spans[0].End);

        // No span covers the 10:00-10:10 sleep interval.
        Assert.Equal(SpanKind.Active, spans[1].Kind);
        Assert.Equal("devenv", spans[1].Application);
        Assert.Equal("Zoe.sln", spans[1].WindowTitle);
        Assert.Equal(At(day, 10, 10), spans[1].Start);
        Assert.Equal(At(day, 11, 0), spans[1].End);
    }

    [Fact]
    public void BuildForDay_MonitoringStopped_EndsSpanCleanlyWithoutResuming()
    {
        var day = new DateOnly(2026, 6, 15);
        var session = Guid.NewGuid();

        var events = new[]
        {
            MonitoringStartedEvent(At(day, 8, 0), session),
            WindowEvent("devenv", "Main.cs", At(day, 8, 0), session),
            // 6 hours in one window ending cleanly at MonitoringStopped is NOT crash-capped.
            MonitoringStoppedEvent(At(day, 14, 0), session),
            // A stray IdleEnded after stop must not resurrect the stopped session's window.
            ActivityEvent.Create(EventType.IdleEnded, "IdleMonitor", sessionId: session, timestamp: At(day, 14, 5))
        };

        var spans = SpanBuilder.BuildForDay(events, day, _zone);

        var span = Assert.Single(spans);
        Assert.Equal(SpanKind.Active, span.Kind);
        Assert.Equal(TimeSpan.FromHours(6), span.Duration);
        Assert.Equal(At(day, 8, 0), span.Start);
        Assert.Equal(At(day, 14, 0), span.End);
    }

    [Fact]
    public void BuildForDay_CrashCap_EndsAtNextEventOrFourHoursMaximum()
    {
        var day = new DateOnly(2026, 6, 15);
        var session1 = Guid.NewGuid();
        var session2 = Guid.NewGuid();

        // Case 1: Crash with a non-boundary event 20 minutes later -> ends at that event.
        var shortCrash = SpanBuilder.BuildForDay(
            [
                WindowEvent("Code", "A.cs", At(day, 9, 0), session1),
                ActivityEvent.Create(EventType.InterventionTriggered, "Delivery", timestamp: At(day, 9, 20))
            ],
            day,
            _zone);
        Assert.Equal(TimeSpan.FromMinutes(20), Assert.Single(shortCrash).Duration);

        // Case 2: Crash with a non-boundary event 7 hours later -> capped at 4 hours.
        var longCrashWithEvent = SpanBuilder.BuildForDay(
            [
                WindowEvent("Code", "B.cs", At(day, 9, 0), session1),
                ActivityEvent.Create(EventType.InterventionTriggered, "Delivery", timestamp: At(day, 16, 0))
            ],
            day,
            _zone);
        Assert.Equal(TimeSpan.FromHours(4), Assert.Single(longCrashWithEvent).Duration);

        // Case 3: Crash followed by a new session 8 hours later -> capped at 4 hours.
        var crashThenRestart = SpanBuilder.BuildForDay(
            [
                WindowEvent("Code", "C.cs", At(day, 9, 0), session1),
                MonitoringStartedEvent(At(day, 17, 0), session2),
                WindowEvent("chrome", "News", At(day, 17, 0), session2),
                MonitoringStoppedEvent(At(day, 17, 30), session2)
            ],
            day,
            _zone);
        Assert.Equal(2, crashThenRestart.Count);
        Assert.Equal(TimeSpan.FromHours(4), crashThenRestart[0].Duration);
        Assert.Equal(TimeSpan.FromMinutes(30), crashThenRestart[1].Duration);

        // Case 4: Crash with no subsequent event at all on a past day -> capped at 4 hours.
        var silentCrash = SpanBuilder.BuildForDay(
            [WindowEvent("Code", "D.cs", At(day, 9, 0), session1)],
            day,
            _zone);
        Assert.Equal(TimeSpan.FromHours(4), Assert.Single(silentCrash).Duration);
    }

    [Fact]
    public void Build_MidnightSplitAndDstDays_SplitsAtLocalMidnightAndMeasuresExactElapsedDuration()
    {
        var day1 = new DateOnly(2026, 6, 15);
        var day2 = new DateOnly(2026, 6, 16);
        var session = Guid.NewGuid();

        var midnightEvents = new[]
        {
            WindowEvent("Code", "LateNight.cs", At(day1, 23, 30), session),
            MonitoringStoppedEvent(At(day2, 0, 45), session)
        };

        var splitSpans = SpanBuilder.Build(midnightEvents, _zone);

        Assert.Equal(2, splitSpans.Count);
        Assert.Equal(day1, splitSpans[0].LocalDate);
        Assert.Equal(TimeSpan.FromMinutes(30), splitSpans[0].Duration);
        Assert.Equal(day2, splitSpans[1].LocalDate);
        Assert.Equal(At(day2, 0, 0), splitSpans[1].Start);
        Assert.Equal(TimeSpan.FromMinutes(45), splitSpans[1].Duration);

        // Spring-forward 23-hour day (2026-03-08: 02:00 -> 03:00).
        var springDay = new DateOnly(2026, 3, 8);
        var springSpans = SpanBuilder.BuildForDay(
            [
                WindowEvent("Code", "Spring.cs", At(springDay, 0, 0), session),
                MonitoringStoppedEvent(At(springDay.AddDays(1), 0, 0), session)
            ],
            springDay,
            _zone);
        Assert.Equal(TimeSpan.FromHours(23), Assert.Single(springSpans).Duration);

        // Fall-back 25-hour day (2026-11-01: 02:00 -> 01:00).
        var fallDay = new DateOnly(2026, 11, 1);
        var fallSpans = SpanBuilder.BuildForDay(
            [
                WindowEvent("Code", "Fall.cs", At(fallDay, 0, 0), session),
                MonitoringStoppedEvent(At(fallDay.AddDays(1), 0, 0), session)
            ],
            fallDay,
            _zone);
        Assert.Equal(TimeSpan.FromHours(25), Assert.Single(fallSpans).Duration);
    }

    [Fact]
    public void BuildForDay_LiveDay_EndsOpenSpanAtNowAndIgnoresFutureEvents()
    {
        var today = new DateOnly(2026, 6, 15);
        var now = At(today, 10, 30);
        var session = Guid.NewGuid();

        var events = new[]
        {
            WindowEvent("Code", "Work.cs", At(today, 9, 0), session),
            WindowEvent("chrome", "Docs", At(today, 10, 0), session),
            WindowEvent("Steam", "Future", At(today, 11, 0), session)
        };

        var spans = SpanBuilder.BuildForDay(events, today, _zone, now: now);

        Assert.Equal(2, spans.Count);
        Assert.Equal("Code", spans[0].Application);
        Assert.Equal(TimeSpan.FromHours(1), spans[0].Duration);
        Assert.Equal("chrome", spans[1].Application);
        Assert.Equal(now, spans[1].End);
        Assert.Equal(TimeSpan.FromMinutes(30), spans[1].Duration);
    }

    private DateTimeOffset At(DateOnly date, int hour, int minute) =>
        LocalDay.At(date, new TimeOnly(hour, minute), _zone);

    private static ActivityEvent WindowEvent(string app, string title, DateTimeOffset timestamp, Guid sessionId) =>
        ActivityEvent.Create(
            EventType.WindowChanged,
            "WindowMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["application"] = app,
                ["windowTitle"] = title
            }),
            sessionId: sessionId,
            timestamp: timestamp);

    private static ActivityEvent MonitoringStartedEvent(DateTimeOffset timestamp, Guid sessionId) =>
        ActivityEvent.Create(
            EventType.MonitoringStarted,
            "MonitoringService",
            EventPayload.FromDictionary(new Dictionary<string, string> { ["sessionId"] = sessionId.ToString() }),
            sessionId: sessionId,
            timestamp: timestamp);

    private static ActivityEvent MonitoringStoppedEvent(DateTimeOffset timestamp, Guid sessionId) =>
        ActivityEvent.Create(
            EventType.MonitoringStopped,
            "MonitoringService",
            EventPayload.FromDictionary(new Dictionary<string, string> { ["sessionId"] = sessionId.ToString() }),
            sessionId: sessionId,
            timestamp: timestamp);

    private sealed class StubSpanLabeler : ISpanLabeler
    {
        private readonly Func<string, SpanLabel> _label;

        public StubSpanLabeler(Func<string, SpanLabel> label) => _label = label;

        public SpanLabel Label(string application, string? windowTitle) => _label(application);
    }
}

public class SpanServiceTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-spans-{Guid.NewGuid():N}.db");
    private readonly TimeZoneInfo _zone = LocalDayTests.CreateDstZone();
    private readonly FakeTimeProvider _clock = new();
    private ServiceProvider _serviceProvider = null!;

    public async Task InitializeAsync()
    {
        _clock.SetLocalTimeZone(_zone);
        _clock.SetUtcNow(LocalDay.At(new DateOnly(2026, 6, 16), new TimeOnly(11, 0), _zone));

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddDbContextFactory<ZoeDbContext>(options => options.UseSqlite($"Data Source={_databasePath}"));
        services.AddScoped<IEventStore, EventStoreRepository>();
        services.AddSingleton<ISpanRepository, SqliteSpanRepository>();
        services.AddSingleton<ISpanLabeler, NullSpanLabeler>();
        services.AddScoped<ISpanService, SpanService>();

        _serviceProvider = services.BuildServiceProvider();
        await _serviceProvider.MigrateZoeDatabaseAsync();
    }

    public async Task DisposeAsync()
    {
        await _serviceProvider.DisposeAsync();
        TestDatabase.Delete(_databasePath);
    }

    [Fact]
    public async Task GetSpansAsync_PastDay_IsMaterializedOnceThenReadFromTable()
    {
        var pastDay = new DateOnly(2026, 6, 15);
        var session = Guid.NewGuid();

        await SeedAsync(
            WindowEvent("devenv", "Service.cs", LocalDay.At(pastDay, new TimeOnly(9, 0), _zone), session),
            MonitoringStoppedEvent(LocalDay.At(pastDay, new TimeOnly(10, 30), _zone), session));

        using var scope = _serviceProvider.CreateScope();
        var innerStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
        var countingStore = new CountingEventStore(innerStore);
        var repository = scope.ServiceProvider.GetRequiredService<ISpanRepository>();
        var spanService = new SpanService(countingStore, repository, NullSpanLabeler.Instance, _clock);

        var first = await spanService.GetSpansAsync(pastDay);
        var second = await spanService.GetSpansAsync(pastDay);

        Assert.Equal(1, countingStore.RangeQueryCount);
        Assert.Single(first);
        Assert.Single(second);
        Assert.Equal(first[0].Id, second[0].Id);
        Assert.Equal(first[0].Start, second[0].Start);
        Assert.Equal(first[0].Application, second[0].Application);
        Assert.Equal(TimeSpan.FromMinutes(90), second[0].Duration);
    }

    [Fact]
    public async Task RebuildAsync_ReplacesStoredRowsWithRebuiltSpans()
    {
        var pastDay = new DateOnly(2026, 6, 15);
        var session = Guid.NewGuid();
        var goalId = Guid.NewGuid();

        await SeedAsync(
            WindowEvent("devenv", "Core.cs", LocalDay.At(pastDay, new TimeOnly(9, 0), _zone), session),
            MonitoringStoppedEvent(LocalDay.At(pastDay, new TimeOnly(10, 0), _zone), session));

        using (var firstScope = _serviceProvider.CreateScope())
        {
            var initial = await firstScope.ServiceProvider.GetRequiredService<ISpanService>().GetSpansAsync(pastDay);
            var span = Assert.Single(initial);
            Assert.Null(span.Category);
            Assert.Null(span.GoalId);
        }

        using (var rebuildScope = _serviceProvider.CreateScope())
        {
            var eventStore = rebuildScope.ServiceProvider.GetRequiredService<IEventStore>();
            var repository = rebuildScope.ServiceProvider.GetRequiredService<ISpanRepository>();
            var updatedLabeler = new FixedLabeler("Coding", goalId);
            var spanService = new SpanService(eventStore, repository, updatedLabeler, _clock);

            await spanService.RebuildAsync(pastDay, pastDay);
            var rebuilt = await spanService.GetSpansAsync(pastDay);

            var span = Assert.Single(rebuilt);
            Assert.Equal(LocalDay.At(pastDay, new TimeOnly(9, 0), _zone), span.Start);
            Assert.Equal("devenv", span.Application);
            Assert.Equal("Coding", span.Category);
            Assert.Equal(goalId, span.GoalId);
        }

        var stored = await _serviceProvider.GetRequiredService<ISpanRepository>().GetByDateAsync(pastDay);
        var persisted = Assert.Single(stored);
        Assert.Equal("Coding", persisted.Category);
        Assert.Equal(goalId, persisted.GoalId);
    }

    [Fact]
    public async Task GetSpansAsync_AndRebuildAsync_NeverStoreToday()
    {
        var yesterday = new DateOnly(2026, 6, 15);
        var today = new DateOnly(2026, 6, 16);
        var session = Guid.NewGuid();

        await SeedAsync(
            WindowEvent("Code", "Yesterday.cs", LocalDay.At(yesterday, new TimeOnly(15, 0), _zone), session),
            MonitoringStoppedEvent(LocalDay.At(yesterday, new TimeOnly(16, 0), _zone), session),
            WindowEvent("devenv", "Today.cs", LocalDay.At(today, new TimeOnly(9, 0), _zone), session));

        using var scope = _serviceProvider.CreateScope();
        var spanService = scope.ServiceProvider.GetRequiredService<ISpanService>();
        var repository = scope.ServiceProvider.GetRequiredService<ISpanRepository>();

        var todaySpans = await spanService.GetSpansAsync(today);
        Assert.Equal(TimeSpan.FromHours(2), Assert.Single(todaySpans).Duration);
        Assert.Empty(await repository.GetByDateAsync(today));

        var rangeSpans = await spanService.GetSpansAsync(yesterday, today);
        Assert.Equal(2, rangeSpans.Count);
        Assert.Single(await repository.GetByDateAsync(yesterday));
        Assert.Empty(await repository.GetByDateAsync(today));

        await spanService.RebuildAsync(yesterday, today);
        Assert.Single(await repository.GetByDateAsync(yesterday));
        Assert.Empty(await repository.GetByDateAsync(today));

        // Live day reflects advancing clock without needing a rebuild.
        _clock.Advance(TimeSpan.FromMinutes(30));
        var updatedToday = await spanService.GetSpansAsync(today);
        Assert.Equal(TimeSpan.FromMinutes(150), Assert.Single(updatedToday).Duration);
        Assert.Empty(await repository.GetByDateAsync(today));
    }

    private async Task SeedAsync(params ActivityEvent[] events)
    {
        using var scope = _serviceProvider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IEventStore>();
        foreach (var activityEvent in events)
        {
            await store.AppendAsync(activityEvent);
        }
    }

    private static ActivityEvent WindowEvent(string app, string title, DateTimeOffset timestamp, Guid sessionId) =>
        ActivityEvent.Create(
            EventType.WindowChanged,
            "WindowMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["application"] = app,
                ["windowTitle"] = title
            }),
            sessionId: sessionId,
            timestamp: timestamp);

    private static ActivityEvent MonitoringStoppedEvent(DateTimeOffset timestamp, Guid sessionId) =>
        ActivityEvent.Create(
            EventType.MonitoringStopped,
            "MonitoringService",
            EventPayload.FromDictionary(new Dictionary<string, string> { ["sessionId"] = sessionId.ToString() }),
            sessionId: sessionId,
            timestamp: timestamp);

    private sealed class CountingEventStore : IEventStore
    {
        private readonly IEventStore _inner;

        public CountingEventStore(IEventStore inner) => _inner = inner;

        public int RangeQueryCount { get; private set; }

        public Task AppendAsync(ActivityEvent activityEvent, CancellationToken cancellationToken = default) =>
            _inner.AppendAsync(activityEvent, cancellationToken);

        public Task<IReadOnlyList<ActivityEvent>> GetByTimeRangeAsync(
            DateTimeOffset from,
            DateTimeOffset to,
            CancellationToken cancellationToken = default)
        {
            RangeQueryCount++;
            return _inner.GetByTimeRangeAsync(from, to, cancellationToken);
        }

        public Task<IReadOnlyList<ActivityEvent>> GetByTypeAsync(
            EventType type,
            DateTimeOffset? from = null,
            DateTimeOffset? to = null,
            CancellationToken cancellationToken = default) =>
            _inner.GetByTypeAsync(type, from, to, cancellationToken);
    }

    private sealed class FixedLabeler : ISpanLabeler
    {
        private readonly string _category;
        private readonly Guid _goalId;

        public FixedLabeler(string category, Guid goalId)
        {
            _category = category;
            _goalId = goalId;
        }

        public SpanLabel Label(string application, string? windowTitle) => new(_category, _goalId);
    }
}

[SupportedOSPlatform("windows")]
public class MonitoringFactsTests
{
    [Fact]
    public async Task IdleMonitor_PublishesIdleSincePayloadOnIdleStarted()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var bus = new CapturingEventBus();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 15, 10, 5, 0, TimeSpan.Zero));
        var session = Guid.NewGuid();
        using var monitor = new IdleMonitor(bus, NullLogger<IdleMonitor>.Instance, timeProvider: clock);
        monitor.SetSessionId(session);

        await monitor.PollOnceAsync(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(15));
        clock.Advance(TimeSpan.FromMinutes(10));
        await monitor.PollOnceAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(2, bus.Events.Count);
        Assert.Equal(EventType.IdleStarted, bus.Events[0].Type);
        Assert.Equal(session, bus.Events[0].SessionId);
        Assert.Equal(
            new DateTimeOffset(2026, 6, 15, 10, 2, 45, TimeSpan.Zero).ToString("O"),
            bus.Events[0].Payload.Get("idleSince"));
        Assert.Equal(EventType.IdleEnded, bus.Events[1].Type);
        Assert.Equal(session, bus.Events[1].SessionId);
    }

    [Fact]
    public async Task PowerEventsMonitor_PublishesSystemSuspendedAndResumed()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var bus = new CapturingEventBus();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 15, 10, 0, 0, TimeSpan.Zero));
        var session = Guid.NewGuid();
        using var monitor = new PowerEventsMonitor(bus, NullLogger<PowerEventsMonitor>.Instance, clock);
        monitor.SetSessionId(session);

        await monitor.HandlePowerModeAsync(PowerModes.Suspend);
        await monitor.HandlePowerModeAsync(PowerModes.StatusChange);
        clock.Advance(TimeSpan.FromMinutes(10));
        await monitor.HandlePowerModeAsync(PowerModes.Resume);

        Assert.Equal(2, bus.Events.Count);
        Assert.Equal(EventType.SystemSuspended, bus.Events[0].Type);
        Assert.Equal(session, bus.Events[0].SessionId);
        Assert.Equal(EventType.SystemResumed, bus.Events[1].Type);
        Assert.Equal(session, bus.Events[1].SessionId);
    }

    [Fact]
    public async Task MonitoringService_PublishesMonitoringStartedAndStoppedWithSessionId()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var bus = new CapturingEventBus();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 15, 9, 0, 0, TimeSpan.Zero));
        using var windowMonitor = new WindowMonitor(bus, NullLogger<WindowMonitor>.Instance, TimeSpan.FromHours(1));
        using var idleMonitor = new IdleMonitor(bus, NullLogger<IdleMonitor>.Instance, TimeSpan.FromHours(1), timeProvider: clock);
        using var powerMonitor = new PowerEventsMonitor(bus, NullLogger<PowerEventsMonitor>.Instance, clock);
        var service = new MonitoringService(windowMonitor, idleMonitor, powerMonitor, bus, NullLogger<MonitoringService>.Instance, clock);

        await service.StartAsync();
        var sessionId = service.CurrentSessionId;
        Assert.NotNull(sessionId);

        clock.Advance(TimeSpan.FromMinutes(30));
        await service.StopAsync();

        var started = Assert.Single(bus.Events, e => e.Type == EventType.MonitoringStarted);
        var stopped = Assert.Single(bus.Events, e => e.Type == EventType.MonitoringStopped);

        Assert.Equal(sessionId, started.SessionId);
        Assert.Equal(sessionId.Value.ToString(), started.Payload.Get("sessionId"));
        Assert.Equal(sessionId, stopped.SessionId);
        Assert.Equal(sessionId.Value.ToString(), stopped.Payload.Get("sessionId"));
    }

    private sealed class CapturingEventBus : IEventBus
    {
        public List<ActivityEvent> Events { get; } = [];

        public Task PublishAsync(ActivityEvent activityEvent, CancellationToken cancellationToken = default)
        {
            lock (Events)
            {
                Events.Add(activityEvent);
            }

            return Task.CompletedTask;
        }

        public IDisposable Subscribe<THandler>() where THandler : IEventHandler => NullDisposable.Instance;

        private sealed class NullDisposable : IDisposable
        {
            public static NullDisposable Instance { get; } = new();
            public void Dispose() { }
        }
    }
}
