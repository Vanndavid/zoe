using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Application.Services.ActivityRules;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;
using Zoe.Infrastructure.DependencyInjection;
using Zoe.Infrastructure.Persistence;
using Zoe.Infrastructure.Services;
using ActivityEvent = Zoe.Domain.Entities.ActivityEvent;

namespace Zoe.Tests;

internal static class ActivityClassifierTestServices
{
    // The real classifier over the SQLite rules table; it seeds the default rules on first use.
    public static IServiceCollection AddActivityClassifierForTests(this IServiceCollection services)
    {
        services.AddSingleton<IClassificationRuleRepository, SqliteClassificationRuleRepository>();
        services.AddSingleton<ActivityClassifier>();
        services.AddSingleton<IActivityClassifier>(provider => provider.GetRequiredService<ActivityClassifier>());
        services.AddSingleton<ISpanLabeler>(provider => provider.GetRequiredService<ActivityClassifier>());
        return services;
    }
}

public class ActivityClassifierMatchingTests
{
    private static ClassificationRule Rule(int order, string? app, string? title, ActivityCategory category, Guid? goalId = null) =>
        new() { Order = order, AppPattern = app, TitlePattern = title, Category = category, GoalId = goalId, Source = RuleSource.User };

    private static ActivityClassifier Classifier(params ClassificationRule[] rules) =>
        new(new InMemoryClassificationRuleRepository(rules));

    [Fact]
    public void Classify_TriesRulesInOrderAndTheFirstMatchWins()
    {
        var later = Rule(5, "chrome", null, ActivityCategory.Leisure);
        var earlier = Rule(1, "chrome", "jira", ActivityCategory.Work);
        var classifier = Classifier(later, earlier);

        Assert.Equal(new Classification(ActivityCategory.Work, null, earlier.Id), classifier.Classify("chrome", "PROJ-1 - Jira"));
        Assert.Equal(new Classification(ActivityCategory.Leisure, null, later.Id), classifier.Classify("chrome", "Recipes"));
    }

    [Fact]
    public void Classify_AppOnlyRule_MatchesTheExactProcessNameIgnoringCase()
    {
        var classifier = Classifier(Rule(0, "Code", null, ActivityCategory.Work));

        Assert.Equal(ActivityCategory.Work, classifier.Classify("code", null).Category);
        Assert.Equal(ActivityCategory.Work, classifier.Classify("CODE", "anything").Category);
        Assert.Equal(ActivityCategory.Unclassified, classifier.Classify("CodeHelper", null).Category);
        Assert.Equal(ActivityCategory.Unclassified, classifier.Classify("VSCode", null).Category);
    }

    [Fact]
    public void Classify_TitleOnlyRule_MatchesASubstringInAnyApp()
    {
        var classifier = Classifier(Rule(0, null, "Standup", ActivityCategory.Communication));

        Assert.Equal(ActivityCategory.Communication, classifier.Classify("Teams", "Daily STANDUP call").Category);
        Assert.Equal(ActivityCategory.Communication, classifier.Classify("zoom", "standup").Category);
        Assert.Equal(ActivityCategory.Unclassified, classifier.Classify("Teams", "Planning").Category);
        Assert.Equal(ActivityCategory.Unclassified, classifier.Classify("Teams", null).Category);
    }

    [Fact]
    public void Classify_AppWithTitleRule_NeedsBothToMatch()
    {
        var goalId = Guid.NewGuid();
        var rule = Rule(0, "firefox", "MDN", ActivityCategory.Learning, goalId);
        var classifier = Classifier(rule);

        Assert.Equal(new Classification(ActivityCategory.Learning, goalId, rule.Id), classifier.Classify("Firefox", "Array - MDN Web Docs"));
        Assert.Equal(ActivityCategory.Unclassified, classifier.Classify("chrome", "Array - MDN Web Docs").Category);
        Assert.Equal(ActivityCategory.Unclassified, classifier.Classify("firefox", "News").Category);
    }

    [Fact]
    public void Classify_RegexTitleRule_MatchesCaseInsensitively()
    {
        var classifier = Classifier(Rule(0, null, @"re:^PR #\d+", ActivityCategory.Work));

        Assert.Equal(ActivityCategory.Work, classifier.Classify("chrome", "pr #123 Fix login").Category);
        Assert.Equal(ActivityCategory.Unclassified, classifier.Classify("chrome", "Review PR #123").Category);
    }

    [Fact]
    public void Classify_RegexThatTimesOut_CountsAsNoMatchAndLaterRulesStillApply()
    {
        const string pattern = "^(a+)+$";
        var title = new string('a', 40) + "!";

        // Sanity check: on its own, this pattern does exceed the 50 ms timeout on this title.
        Assert.Throws<RegexMatchTimeoutException>(() =>
            new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, ActivityClassifier.RegexTimeout)
                .IsMatch(title));

        var fallback = Rule(1, "chrome", null, ActivityCategory.Leisure);
        var classifier = Classifier(Rule(0, null, "re:" + pattern, ActivityCategory.Distraction), fallback);

        var stopwatch = Stopwatch.StartNew();
        var classification = classifier.Classify("chrome", title);
        stopwatch.Stop();

        Assert.Equal(new Classification(ActivityCategory.Leisure, null, fallback.Id), classification);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"Classification took {stopwatch.Elapsed}");
    }

    [Fact]
    public void Classify_RuleWithoutAnyPatternOrWithABrokenRegex_NeverMatches()
    {
        var classifier = Classifier(
            Rule(0, null, null, ActivityCategory.Work),
            Rule(1, "  ", "   ", ActivityCategory.Work),
            Rule(2, null, "re:([unclosed", ActivityCategory.Work));

        Assert.Equal(ActivityCategory.Unclassified, classifier.Classify("anything", "([unclosed").Category);
    }

    [Fact]
    public void Classify_NoMatch_IsUnclassifiedWithNoRuleOrGoal()
    {
        var classifier = Classifier(Rule(0, "Code", null, ActivityCategory.Work));

        Assert.Equal(new Classification(ActivityCategory.Unclassified, null, null), classifier.Classify("notepad", "todo.txt"));
    }

    [Fact]
    public void Label_GivesSpansTheCategoryNameAndGoal()
    {
        var goalId = Guid.NewGuid();
        var classifier = Classifier(Rule(0, "Code", null, ActivityCategory.Work, goalId));

        Assert.Equal(new SpanLabel("Work", goalId), classifier.Label("Code", "main.cs"));
        Assert.Equal(new SpanLabel("Unclassified", null), classifier.Label("Paint", null));
    }

    [Fact]
    public async Task WarmUp_CachesRulesUntilInvalidate()
    {
        var repository = new InMemoryClassificationRuleRepository([Rule(0, "Code", null, ActivityCategory.Work)]);
        var classifier = new ActivityClassifier(repository);
        await classifier.WarmUpAsync();
        Assert.Equal(1, repository.GetAllCalls);

        await repository.AddAsync(Rule(-1, "Code", null, ActivityCategory.Leisure));
        Assert.Equal(ActivityCategory.Work, classifier.Classify("Code", null).Category);
        Assert.Equal(1, repository.GetAllCalls);

        classifier.Invalidate();

        Assert.Equal(ActivityCategory.Leisure, classifier.Classify("Code", null).Category);
        Assert.Equal(2, repository.GetAllCalls);
    }

    [Fact]
    public void Classify_WithoutWarmUp_LoadsLazily()
    {
        var classifier = Classifier(Rule(0, "Code", null, ActivityCategory.Work));

        Assert.Equal(ActivityCategory.Work, classifier.Classify("Code", null).Category);
    }

    [Fact]
    public async Task EmptyTable_IsSeededOnceWithTheDefaultRules()
    {
        var repository = new InMemoryClassificationRuleRepository([]);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 8, 0, 0, TimeSpan.Zero));
        var classifier = new ActivityClassifier(repository, clock);

        await classifier.WarmUpAsync();
        classifier.Invalidate();
        await classifier.WarmUpAsync();

        var rules = await repository.GetAllAsync();
        Assert.Equal(DefaultClassificationRules.Create(clock.GetUtcNow()).Count, rules.Count);
        Assert.All(rules, rule => Assert.Equal(RuleSource.Seed, rule.Source));
        Assert.All(rules, rule => Assert.Equal(clock.GetUtcNow(), rule.CreatedAt));
    }

    [Theory]
    [InlineData("devenv", null, ActivityCategory.Work)]
    [InlineData("Code", null, ActivityCategory.Work)]
    [InlineData("cursor", null, ActivityCategory.Work)]
    [InlineData("WindowsTerminal", null, ActivityCategory.Work)]
    [InlineData("powershell", null, ActivityCategory.Work)]
    [InlineData("cmd", null, ActivityCategory.Work)]
    [InlineData("notepad++", null, ActivityCategory.Work)]
    [InlineData("Discord", null, ActivityCategory.Distraction)]
    [InlineData("Steam", null, ActivityCategory.Distraction)]
    [InlineData("Spotify", null, ActivityCategory.Leisure)]
    [InlineData("chrome", "Pull requests · GitHub", ActivityCategory.Work)]
    [InlineData("msedge", "How do I - stackoverflow.com", ActivityCategory.Work)]
    [InlineData("firefox", "API docs", ActivityCategory.Work)]
    [InlineData("chrome", "reddit: the front page", ActivityCategory.Distraction)]
    [InlineData("msedge", "Music video - YouTube", ActivityCategory.Distraction)]
    [InlineData("firefox", "r/all - Reddit", ActivityCategory.Distraction)]
    [InlineData("chrome", "Online grocery order", ActivityCategory.Unclassified)]
    [InlineData("msedge", null, ActivityCategory.Unclassified)]
    [InlineData("Teams", "GitHub notifications", ActivityCategory.Unclassified)]
    [InlineData("explorer", null, ActivityCategory.Unclassified)]
    public void SeededRules_ClassifyTheOldListsTheSameWay_AndUnknownBrowserPagesAsUnclassified(
        string application,
        string? title,
        ActivityCategory expected)
    {
        var classifier = Classifier([.. DefaultClassificationRules.Create(DateTimeOffset.UnixEpoch)]);

        Assert.Equal(expected, classifier.Classify(application, title).Category);
    }

    [Fact]
    public void ApplicationProject_HasNoHardCodedAppLists()
    {
        var root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "Zoe.sln")))
        {
            root = Path.GetDirectoryName(root);
        }

        Assert.NotNull(root);
        var offenders = Directory
            .EnumerateFiles(Path.Combine(root, "src", "Zoe.Application"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => File.ReadAllText(path).Contains("HashSet<string>", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(root, path))
            .ToList();

        Assert.Empty(offenders);
    }
}

public class ActivityRuleServiceTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-rules-{Guid.NewGuid():N}.db");
    private readonly TimeZoneInfo _zone = LocalDayTests.CreateDstZone();
    private readonly FakeTimeProvider _clock = new();
    private ServiceProvider _provider = null!;
    private IActivityRuleService _rules = null!;

    public async Task InitializeAsync()
    {
        _clock.SetLocalTimeZone(_zone);
        _clock.SetUtcNow(LocalDay.At(new DateOnly(2026, 6, 15), new TimeOnly(12, 0), _zone));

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
        _rules = _provider.GetRequiredService<IActivityRuleService>();
    }

    public async Task DisposeAsync()
    {
        await _rules.WhenRelabelledAsync();
        await _provider.DisposeAsync();
        TestDatabase.Delete(_databasePath);
    }

    [Fact]
    public async Task Startup_SeedsTheDefaultRulesIntoTheTable()
    {
        var stored = await _provider.GetRequiredService<IClassificationRuleRepository>().GetAllAsync();

        Assert.Equal(DefaultClassificationRules.Create(_clock.GetUtcNow()).Count, stored.Count);
        Assert.Equal(Enumerable.Range(0, stored.Count), stored.Select(rule => rule.Order));
    }

    [Fact]
    public async Task AddAsync_PutsTheNewRuleFirstSoItWins()
    {
        var classifier = _provider.GetRequiredService<IActivityClassifier>();
        Assert.Equal(ActivityCategory.Leisure, classifier.Classify("Spotify", "Focus playlist").Category);

        var added = await _rules.AddAsync("Spotify", "focus", ActivityCategory.Work, goalId: null);

        var all = await _rules.GetAllAsync();
        Assert.Equal(added.Id, all[0].Id);
        Assert.Equal(0, all[0].Order);
        Assert.Equal(RuleSource.User, all[0].Source);
        Assert.Equal(ActivityCategory.Work, classifier.Classify("Spotify", "Focus playlist").Category);
        Assert.Equal(ActivityCategory.Leisure, classifier.Classify("Spotify", "Podcast").Category);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", "")]
    [InlineData(null, "re:")]
    [InlineData(null, "re:([unclosed")]
    public async Task AddAsync_RejectsRulesWithoutAPatternOrWithABadRegex(string? app, string? title)
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _rules.AddAsync(app, title, ActivityCategory.Work, goalId: null));
    }

    [Fact]
    public async Task UpdateAsync_KeepsThePositionAndMakesAnEditedSeedRuleTheUsers()
    {
        var goalId = Guid.NewGuid();
        var before = await _rules.GetAllAsync();
        var spotify = before.Single(rule => rule.AppPattern == "Spotify");

        var updated = await _rules.UpdateAsync(spotify.Id, " Spotify ", null, ActivityCategory.Work, goalId);

        var after = await _rules.GetAllAsync();
        var stored = after.Single(rule => rule.Id == spotify.Id);
        Assert.Equal(spotify.Order, stored.Order);
        Assert.Equal("Spotify", stored.AppPattern);
        Assert.Equal(ActivityCategory.Work, stored.Category);
        Assert.Equal(goalId, stored.GoalId);
        Assert.Equal(RuleSource.User, stored.Source);
        Assert.Equal(spotify.CreatedAt, updated.CreatedAt);
        Assert.Equal(new Classification(ActivityCategory.Work, goalId, spotify.Id),
            _provider.GetRequiredService<IActivityClassifier>().Classify("Spotify", null));
    }

    [Fact]
    public async Task MoveAsync_SwapsWithTheNeighbourAndStopsAtTheEnds()
    {
        var ids = (await _rules.GetAllAsync()).Select(rule => rule.Id).ToList();

        await _rules.MoveAsync(ids[1], -1);
        var afterUp = (await _rules.GetAllAsync()).Select(rule => rule.Id).ToList();
        Assert.Equal(ids[1], afterUp[0]);
        Assert.Equal(ids[0], afterUp[1]);

        await _rules.MoveAsync(afterUp[0], -1);
        Assert.Equal(afterUp, (await _rules.GetAllAsync()).Select(rule => rule.Id).ToList());

        await _rules.MoveAsync(afterUp[0], 1);
        Assert.Equal(ids, (await _rules.GetAllAsync()).Select(rule => rule.Id).ToList());

        await _rules.MoveAsync(ids[^1], 1);
        Assert.Equal(ids, (await _rules.GetAllAsync()).Select(rule => rule.Id).ToList());
    }

    [Fact]
    public async Task DeleteAsync_RemovesTheRuleFromTheClassifier()
    {
        var steam = (await _rules.GetAllAsync()).Single(rule => rule.AppPattern == "Steam");

        await _rules.DeleteAsync(steam.Id);

        Assert.DoesNotContain(await _rules.GetAllAsync(), rule => rule.Id == steam.Id);
        Assert.Equal(ActivityCategory.Unclassified,
            _provider.GetRequiredService<IActivityClassifier>().Classify("Steam", null).Category);
    }

    [Fact]
    public async Task RuleChange_RelabelsStoredSpansAfterTheRebuild()
    {
        var pastDay = LocalDay.Today(_clock).AddDays(-3);
        var session = Guid.NewGuid();
        using (var scope = _provider.CreateScope())
        {
            var events = scope.ServiceProvider.GetRequiredService<IEventStore>();
            await events.AppendAsync(Window("Slack", "general", LocalDay.At(pastDay, new TimeOnly(10, 0), _zone), session));
            await events.AppendAsync(Window("Code", "main.cs", LocalDay.At(pastDay, new TimeOnly(11, 0), _zone), session));
            await events.AppendAsync(ActivityEvent.Create(
                EventType.MonitoringStopped,
                "MonitoringService",
                sessionId: session,
                timestamp: LocalDay.At(pastDay, new TimeOnly(12, 0), _zone)));

            // Builds and stores the past day with today's rules.
            var spans = await scope.ServiceProvider.GetRequiredService<ISpanService>().GetSpansAsync(pastDay);
            Assert.Equal("Unclassified", spans.Single(span => span.Application == "Slack").Category);
        }

        var goalId = Guid.NewGuid();
        await _rules.AddAsync("Slack", null, ActivityCategory.Communication, goalId);
        await _rules.WhenRelabelledAsync();

        var stored = await _provider.GetRequiredService<ISpanRepository>().GetByDateAsync(pastDay);
        var slack = stored.Single(span => span.Application == "Slack");
        Assert.Equal("Communication", slack.Category);
        Assert.Equal(goalId, slack.GoalId);
        Assert.Equal("Work", stored.Single(span => span.Application == "Code").Category);
    }

    private static ActivityEvent Window(string application, string title, DateTimeOffset at, Guid session) =>
        ActivityEvent.Create(
            EventType.WindowChanged,
            "WindowMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["application"] = application,
                ["windowTitle"] = title
            }),
            sessionId: session,
            timestamp: at);
}

internal sealed class InMemoryClassificationRuleRepository : IClassificationRuleRepository
{
    private readonly List<ClassificationRule> _rules;

    public InMemoryClassificationRuleRepository(IEnumerable<ClassificationRule> rules)
    {
        _rules = rules.ToList();
    }

    public int GetAllCalls { get; private set; }

    public Task<IReadOnlyList<ClassificationRule>> GetAllAsync(CancellationToken ct = default)
    {
        GetAllCalls++;
        return Task.FromResult<IReadOnlyList<ClassificationRule>>(_rules.OrderBy(rule => rule.Order).ToList());
    }

    public Task AddAsync(ClassificationRule rule, CancellationToken ct = default)
    {
        _rules.Add(rule);
        return Task.CompletedTask;
    }

    public Task UpdateAsync(ClassificationRule rule, CancellationToken ct = default)
    {
        _rules.RemoveAll(existing => existing.Id == rule.Id);
        _rules.Add(rule);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        _rules.RemoveAll(rule => rule.Id == id);
        return Task.CompletedTask;
    }

    public Task ReorderAsync(IReadOnlyList<Guid> idsInOrder, CancellationToken ct = default) =>
        throw new NotSupportedException();
}
