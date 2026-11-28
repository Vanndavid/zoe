using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.ActivityRules;
using Zoe.Application.Services.Spans;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;
using Zoe.Infrastructure.DependencyInjection;
using ActivityEvent = Zoe.Domain.Entities.ActivityEvent;

namespace Zoe.Tests;

public class ClassificationCorrectionTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-correction-{Guid.NewGuid():N}.db");
    private readonly TimeZoneInfo _zone = LocalDayTests.CreateDstZone();
    private readonly FakeTimeProvider _clock = new();
    private readonly DateOnly _today = new(2026, 6, 17);
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync()
    {
        _clock.SetLocalTimeZone(_zone);
        _clock.SetUtcNow(LocalDay.At(_today, new TimeOnly(12, 0), _zone));

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:ZoeDatabase"] = $"Data Source={_databasePath}"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddZoeInfrastructure(configuration);

        _provider = services.BuildServiceProvider();
        await _provider.MigrateZoeDatabaseAsync();
    }

    public async Task DisposeAsync()
    {
        await _provider.GetRequiredService<IActivityRuleService>().WhenRelabelledAsync();
        await _provider.DisposeAsync();
        TestDatabase.Delete(_databasePath);
    }

    [Fact]
    public async Task ThisSpan_ChangesOnlyThatSpan_AppliesToStoredAndLiveDays_AndSurvivesRebuild()
    {
        var pastDay = _today.AddDays(-2);
        var sessionPast = Guid.NewGuid();
        var sessionToday = Guid.NewGuid();
        var goalId = Guid.NewGuid();

        await AppendEventsAsync(
            Window("chrome", "Grocery shopping - Google Chrome", At(pastDay, 9, 0), sessionPast),
            Window("Code", "Program.cs", At(pastDay, 9, 30), sessionPast),
            Window("chrome", "Recipes - Google Chrome", At(pastDay, 10, 0), sessionPast),
            Stopped(At(pastDay, 10, 30), sessionPast),
            Window("chrome", "Docs draft - Google Chrome", At(_today, 9, 0), sessionToday),
            Window("Code", "App.cs", At(_today, 10, 0), sessionToday),
            Window("chrome", "News - Google Chrome", At(_today, 11, 0), sessionToday));

        // Materialize past day and inspect initial spans.
        var initialPastSpans = await GetSpansAsync(pastDay);
        var firstChromePast = initialPastSpans.Single(s => s.Start == At(pastDay, 9, 0));
        var secondChromePast = initialPastSpans.Single(s => s.Start == At(pastDay, 10, 0));
        Assert.Equal("Unclassified", firstChromePast.Category);
        Assert.Equal("Unclassified", secondChromePast.Category);

        // Apply ThisSpan override to ONLY the first chrome span on the past day.
        await CorrectAsync(firstChromePast, ActivityCategory.Learning, goalId, CorrectionScope.ThisSpan);

        var storedAfterOverride = await _provider.GetRequiredService<ISpanRepository>().GetByDateAsync(pastDay);
        var updatedFirst = storedAfterOverride.Single(s => s.Start == At(pastDay, 9, 0));
        var untouchedSecond = storedAfterOverride.Single(s => s.Start == At(pastDay, 10, 0));
        Assert.Equal("Learning", updatedFirst.Category);
        Assert.Equal(goalId, updatedFirst.GoalId);
        Assert.Equal("Unclassified", untouchedSecond.Category);
        Assert.Null(untouchedSecond.GoalId);

        // Also apply ThisSpan override to the first chrome span on today (live day).
        var initialTodaySpans = await GetSpansAsync(_today);
        var firstChromeToday = initialTodaySpans.Single(s => s.Start == At(_today, 9, 0));
        await CorrectAsync(firstChromeToday, ActivityCategory.Work, goalId, CorrectionScope.ThisSpan);

        var liveAfterOverride = await GetSpansAsync(_today);
        Assert.Equal("Work", liveAfterOverride.Single(s => s.Start == At(_today, 9, 0)).Category);
        Assert.Equal(goalId, liveAfterOverride.Single(s => s.Start == At(_today, 9, 0)).GoalId);
        Assert.Equal("Unclassified", liveAfterOverride.Single(s => s.Start == At(_today, 11, 0)).Category);

        // Add a conflicting rule for chrome and rebuild both days: overrides must survive.
        var ruleService = _provider.GetRequiredService<IActivityRuleService>();
        await ruleService.AddAsync("chrome", null, ActivityCategory.Distraction, goalId: null);
        await ruleService.WhenRelabelledAsync();

        await RebuildAsync(pastDay, _today);

        var pastAfterRebuild = await GetSpansAsync(pastDay);
        Assert.Equal("Learning", pastAfterRebuild.Single(s => s.Start == At(pastDay, 9, 0)).Category);
        Assert.Equal(goalId, pastAfterRebuild.Single(s => s.Start == At(pastDay, 9, 0)).GoalId);
        Assert.Equal("Distraction", pastAfterRebuild.Single(s => s.Start == At(pastDay, 10, 0)).Category);

        var todayAfterRebuild = await GetSpansAsync(_today);
        Assert.Equal("Work", todayAfterRebuild.Single(s => s.Start == At(_today, 9, 0)).Category);
        Assert.Equal(goalId, todayAfterRebuild.Single(s => s.Start == At(_today, 9, 0)).GoalId);
        Assert.Equal("Distraction", todayAfterRebuild.Single(s => s.Start == At(_today, 11, 0)).Category);
    }

    [Fact]
    public async Task ThisSpan_ReCorrectingSameSpanWithDifferentAppCasing_UpsertsSingleOverride()
    {
        var pastDay = _today.AddDays(-1);
        var session = Guid.NewGuid();
        var goal1 = Guid.NewGuid();
        var goal2 = Guid.NewGuid();

        await AppendEventsAsync(
            Window("Notepad", "notes.txt", At(pastDay, 9, 0), session),
            Stopped(At(pastDay, 10, 0), session));

        var span = Assert.Single(await GetSpansAsync(pastDay));
        await CorrectAsync(span, ActivityCategory.Admin, goal1, CorrectionScope.ThisSpan);

        var differentCaseSpan = new ActivitySpan
        {
            LocalDate = span.LocalDate,
            Start = span.Start,
            End = span.End,
            Kind = SpanKind.Active,
            Application = "NOTEPAD",
            WindowTitle = span.WindowTitle,
            Category = "Admin",
            GoalId = goal1
        };

        await CorrectAsync(differentCaseSpan, ActivityCategory.Work, goal2, CorrectionScope.ThisSpan);

        var (dayStart, dayEnd) = LocalDay.Range(pastDay, _zone);
        var overrides = await _provider.GetRequiredService<ISpanOverrideRepository>()
            .GetByTimeRangeAsync(dayStart, dayEnd);
        var storedOverride = Assert.Single(overrides);
        Assert.Equal(ActivityCategory.Work, storedOverride.Category);
        Assert.Equal(goal2, storedOverride.GoalId);

        var updatedSpan = Assert.Single(await GetSpansAsync(pastDay));
        Assert.Equal("Work", updatedSpan.Category);
        Assert.Equal(goal2, updatedSpan.GoalId);
    }

    [Fact]
    public async Task App_CreatesCorrectionRuleOrderedFirst_AndRelabelsMatchingSpansWithin30Days()
    {
        var olderDay = _today.AddDays(-35);
        var recentDay = _today.AddDays(-10);
        var sessionOld = Guid.NewGuid();
        var sessionRecent = Guid.NewGuid();
        var sessionToday = Guid.NewGuid();
        var goalId = Guid.NewGuid();

        await AppendEventsAsync(
            Window("Spotify", "Focus mix", At(olderDay, 9, 0), sessionOld),
            Stopped(At(olderDay, 10, 0), sessionOld),
            Window("Spotify", "Deep work", At(recentDay, 9, 0), sessionRecent),
            Window("Code", "Main.cs", At(recentDay, 10, 0), sessionRecent),
            Stopped(At(recentDay, 11, 0), sessionRecent),
            Window("Spotify", "Study beats", At(_today, 9, 0), sessionToday));

        // Materialize past days first: seeded rule classifies Spotify as Leisure.
        Assert.Equal("Leisure", Assert.Single(await GetSpansAsync(olderDay)).Category);
        var recentSpans = await GetSpansAsync(recentDay);
        var spotifyRecent = recentSpans.Single(s => s.Application == "Spotify");
        Assert.Equal("Leisure", spotifyRecent.Category);

        await CorrectAsync(spotifyRecent, ActivityCategory.Work, goalId, CorrectionScope.App);

        // Rule is placed first (Order == 0) with RuleSource.Correction, beating the seeded Leisure rule.
        var rules = await _provider.GetRequiredService<IClassificationRuleRepository>().GetAllAsync();
        Assert.Equal(0, rules[0].Order);
        Assert.Equal("Spotify", rules[0].AppPattern);
        Assert.Null(rules[0].TitlePattern);
        Assert.Equal(ActivityCategory.Work, rules[0].Category);
        Assert.Equal(goalId, rules[0].GoalId);
        Assert.Equal(RuleSource.Correction, rules[0].Source);
        Assert.Equal(Enumerable.Range(0, rules.Count), rules.Select(r => r.Order));

        // Classifier cache was invalidated immediately.
        var classified = _provider.GetRequiredService<IActivityClassifier>().Classify("spotify", "Anything");
        Assert.Equal(ActivityCategory.Work, classified.Category);
        Assert.Equal(goalId, classified.GoalId);
        Assert.Equal(rules[0].Id, classified.RuleId);

        // Recent past day and today are relabelled; Code is untouched; day older than 30 days is untouched.
        var storedRecent = await _provider.GetRequiredService<ISpanRepository>().GetByDateAsync(recentDay);
        var relabelledSpotify = storedRecent.Single(s => s.Application == "Spotify");
        Assert.Equal("Work", relabelledSpotify.Category);
        Assert.Equal(goalId, relabelledSpotify.GoalId);
        Assert.Equal("Work", storedRecent.Single(s => s.Application == "Code").Category);
        Assert.Null(storedRecent.Single(s => s.Application == "Code").GoalId);

        var todaySpotify = Assert.Single(await GetSpansAsync(_today));
        Assert.Equal("Work", todaySpotify.Category);
        Assert.Equal(goalId, todaySpotify.GoalId);

        var storedOlder = await _provider.GetRequiredService<ISpanRepository>().GetByDateAsync(olderDay);
        Assert.Equal("Leisure", Assert.Single(storedOlder).Category);
    }

    [Fact]
    public async Task TitleContains_CreatesCorrectionRuleOrderedFirst_AndRelabelsOnlyMatchingAppAndTitle()
    {
        var pastDay = _today.AddDays(-5);
        var session = Guid.NewGuid();
        var goalId = Guid.NewGuid();

        await AppendEventsAsync(
            Window("chrome", "System Design Lecture - YouTube - Google Chrome", At(pastDay, 9, 0), session),
            Window("chrome", "Cat Compilation - YouTube - Google Chrome", At(pastDay, 10, 0), session),
            Window("firefox", "System Design Lecture - YouTube - Mozilla Firefox", At(pastDay, 11, 0), session),
            Stopped(At(pastDay, 12, 0), session));

        var initial = await GetSpansAsync(pastDay);
        Assert.All(initial, span => Assert.Equal("Distraction", span.Category));

        var lectureSpan = initial.Single(s => s.Start == At(pastDay, 9, 0));
        await CorrectAsync(
            lectureSpan,
            ActivityCategory.Learning,
            goalId,
            CorrectionScope.TitleContains,
            titleFragment: "  System Design Lecture  ");

        var rules = await _provider.GetRequiredService<IClassificationRuleRepository>().GetAllAsync();
        Assert.Equal(0, rules[0].Order);
        Assert.Equal("chrome", rules[0].AppPattern);
        Assert.Equal("System Design Lecture", rules[0].TitlePattern);
        Assert.Equal(ActivityCategory.Learning, rules[0].Category);
        Assert.Equal(goalId, rules[0].GoalId);
        Assert.Equal(RuleSource.Correction, rules[0].Source);

        var stored = await _provider.GetRequiredService<ISpanRepository>().GetByDateAsync(pastDay);
        var updatedLecture = stored.Single(s => s.Start == At(pastDay, 9, 0));
        var catsChrome = stored.Single(s => s.Start == At(pastDay, 10, 0));
        var lectureFirefox = stored.Single(s => s.Start == At(pastDay, 11, 0));

        Assert.Equal("Learning", updatedLecture.Category);
        Assert.Equal(goalId, updatedLecture.GoalId);
        Assert.Equal("Distraction", catsChrome.Category);
        Assert.Null(catsChrome.GoalId);
        Assert.Equal("Distraction", lectureFirefox.Category);
        Assert.Null(lectureFirefox.GoalId);
    }

    [Fact]
    public async Task EveryScope_PublishesClassificationCorrectedEventWithExpectedPayload()
    {
        var pastDay = _today.AddDays(-1);
        var goalId = Guid.NewGuid();

        var spanWithNullCategory = new ActivitySpan
        {
            LocalDate = pastDay,
            Start = At(pastDay, 9, 0),
            End = At(pastDay, 9, 30),
            Kind = SpanKind.Active,
            Application = "Obsidian",
            WindowTitle = "Notes",
            Category = null
        };

        var spanWithCategory = new ActivitySpan
        {
            LocalDate = pastDay,
            Start = At(pastDay, 10, 0),
            End = At(pastDay, 10, 30),
            Kind = SpanKind.Active,
            Application = "chrome",
            WindowTitle = "Lecture - YouTube - Google Chrome",
            Category = "Distraction"
        };

        await CorrectAsync(spanWithNullCategory, ActivityCategory.Learning, goalId: null, CorrectionScope.ThisSpan);
        await CorrectAsync(spanWithCategory, ActivityCategory.Work, goalId, CorrectionScope.App, origin: "nudge");
        await CorrectAsync(
            spanWithCategory,
            ActivityCategory.Learning,
            goalId,
            CorrectionScope.TitleContains,
            titleFragment: "Lecture",
            origin: "nudge");

        IReadOnlyList<ActivityEvent> events;
        using (var scope = _provider.CreateScope())
        {
            events = await scope.ServiceProvider.GetRequiredService<IEventStore>()
                .GetByTypeAsync(EventType.ClassificationCorrected);
        }

        Assert.Equal(3, events.Count);

        Assert.Equal("ThisSpan", events[0].Payload.Get("scope"));
        Assert.Equal("Unclassified", events[0].Payload.Get("fromCategory"));
        Assert.Equal("Learning", events[0].Payload.Get("toCategory"));
        Assert.Equal(string.Empty, events[0].Payload.Get("goalId"));
        Assert.Equal("today-view", events[0].Payload.Get("origin"));

        Assert.Equal("App", events[1].Payload.Get("scope"));
        Assert.Equal("Distraction", events[1].Payload.Get("fromCategory"));
        Assert.Equal("Work", events[1].Payload.Get("toCategory"));
        Assert.Equal(goalId.ToString(), events[1].Payload.Get("goalId"));
        Assert.Equal("nudge", events[1].Payload.Get("origin"));

        Assert.Equal("TitleContains", events[2].Payload.Get("scope"));
        Assert.Equal("Distraction", events[2].Payload.Get("fromCategory"));
        Assert.Equal("Learning", events[2].Payload.Get("toCategory"));
        Assert.Equal(goalId.ToString(), events[2].Payload.Get("goalId"));
        Assert.Equal("nudge", events[2].Payload.Get("origin"));
    }

    [Fact]
    public async Task CorrectAsync_ValidatesSpanAndTitleFragment()
    {
        var idleSpan = new ActivitySpan
        {
            LocalDate = _today,
            Start = At(_today, 9, 0),
            End = At(_today, 9, 15),
            Kind = SpanKind.Idle
        };

        var appLessSpan = new ActivitySpan
        {
            LocalDate = _today,
            Start = At(_today, 9, 15),
            End = At(_today, 9, 30),
            Kind = SpanKind.Active,
            Application = "  "
        };

        var validSpan = new ActivitySpan
        {
            LocalDate = _today,
            Start = At(_today, 9, 30),
            End = At(_today, 10, 0),
            Kind = SpanKind.Active,
            Application = "chrome",
            WindowTitle = "Docs - Google Chrome"
        };

        await Assert.ThrowsAsync<ArgumentException>(() =>
            CorrectAsync(idleSpan, ActivityCategory.Work, null, CorrectionScope.ThisSpan));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            CorrectAsync(appLessSpan, ActivityCategory.Work, null, CorrectionScope.ThisSpan));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            CorrectAsync(validSpan, ActivityCategory.Work, null, CorrectionScope.TitleContains, titleFragment: "   "));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            CorrectAsync(validSpan, ActivityCategory.Work, null, CorrectionScope.TitleContains, titleFragment: "re:([broken"));
    }

    [Theory]
    [InlineData("chrome", "Pull Request #42 - GitHub - Google Chrome", "Pull Request #42 - GitHub")]
    [InlineData("CHROME", "Design Doc - Google Chrome", "Design Doc")]
    [InlineData("msedge", "Zoe Roadmap - Notion - Work - Microsoft​ Edge", "Zoe Roadmap - Notion - Work")]
    [InlineData("firefox", "Array.prototype.map - MDN - Mozilla Firefox", "Array.prototype.map - MDN")]
    [InlineData("Brave", "Algorithms - YouTube - Brave", "Algorithms - YouTube")]
    [InlineData("opera", "Docs - Opera", "Docs")]
    [InlineData("vivaldi", "Release Notes - Vivaldi", "Release Notes")]
    [InlineData("chrome", "SingleTitleWithoutSeparator", "SingleTitleWithoutSeparator")]
    [InlineData("chrome", " - Google Chrome", "- Google Chrome")]
    [InlineData("Code", "SpanService.cs - zoe - Visual Studio Code", "SpanService.cs - zoe - Visual Studio Code")]
    [InlineData("devenv", "  Zoe.sln - Microsoft Visual Studio  ", "Zoe.sln - Microsoft Visual Studio")]
    [InlineData("chrome", null, "")]
    [InlineData("chrome", "   ", "")]
    [InlineData(null, "Some Title - App", "Some Title - App")]
    public void TitleFragmentSuggester_ExtractsTextBeforeLastDashForBrowsers(
        string? application,
        string? windowTitle,
        string expected)
    {
        Assert.Equal(expected, TitleFragmentSuggester.Suggest(application, windowTitle));
    }

    [Fact]
    public void DisplaySpanMerger_PreservesUnderlyingSourceSpansForMergedRows()
    {
        var day = _today;
        var span1 = new ActivitySpan
        {
            LocalDate = day,
            Start = At(day, 9, 0),
            End = At(day, 9, 15),
            Kind = SpanKind.Active,
            Application = "Code",
            WindowTitle = "First.cs",
            Category = "Work"
        };
        var span2 = new ActivitySpan
        {
            LocalDate = day,
            Start = At(day, 9, 15),
            End = At(day, 9, 45),
            Kind = SpanKind.Active,
            Application = "Code",
            WindowTitle = "Second.cs",
            Category = "Work"
        };

        var merged = DisplaySpanMerger.Merge([span2, span1]);

        var row = Assert.Single(merged);
        Assert.Equal(2, row.MergedCount);
        Assert.NotNull(row.SourceSpans);
        Assert.Equal([span1, span2], row.SourceSpans);
    }

    private DateTimeOffset At(DateOnly day, int hour, int minute) =>
        LocalDay.At(day, new TimeOnly(hour, minute), _zone);

    private async Task AppendEventsAsync(params ActivityEvent[] events)
    {
        using var scope = _provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IEventStore>();
        foreach (var activityEvent in events)
        {
            await store.AppendAsync(activityEvent);
        }
    }

    private async Task<IReadOnlyList<ActivitySpan>> GetSpansAsync(DateOnly date)
    {
        using var scope = _provider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ISpanService>().GetSpansAsync(date);
    }

    private async Task RebuildAsync(DateOnly from, DateOnly to)
    {
        using var scope = _provider.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ISpanService>().RebuildAsync(from, to);
    }

    private async Task CorrectAsync(
        ActivitySpan span,
        ActivityCategory category,
        Guid? goalId,
        CorrectionScope scope,
        string? titleFragment = null,
        string origin = "today-view")
    {
        using var diScope = _provider.CreateScope();
        var service = diScope.ServiceProvider.GetRequiredService<IClassificationCorrectionService>();
        await service.CorrectAsync(span, category, goalId, scope, titleFragment, origin);
    }

    private static ActivityEvent Window(string application, string title, DateTimeOffset timestamp, Guid sessionId) =>
        ActivityEvent.Create(
            EventType.WindowChanged,
            "WindowMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["application"] = application,
                ["windowTitle"] = title
            }),
            sessionId: sessionId,
            timestamp: timestamp);

    private static ActivityEvent Stopped(DateTimeOffset timestamp, Guid sessionId) =>
        ActivityEvent.Create(
            EventType.MonitoringStopped,
            "MonitoringService",
            EventPayload.FromDictionary(new Dictionary<string, string> { ["sessionId"] = sessionId.ToString() }),
            sessionId: sessionId,
            timestamp: timestamp);
}
