using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Infrastructure.DependencyInjection;

namespace Zoe.Tests;

public class JournalTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-journal-{Guid.NewGuid():N}.db");
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 4, 20, 12, 0, 0, TimeSpan.Zero));
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync()
    {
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
        await _provider.DisposeAsync();
        TestDatabase.Delete(_databasePath);
    }

    [Fact]
    public async Task CommitmentRepository_SearchAsync_MatchesTextAndReasonCaseInsensitivelyNewestFirst()
    {
        var commitments = _provider.GetRequiredService<ICommitmentRepository>();

        var olderTextMatch = MakeCommitment(
            new DateOnly(2026, 4, 10),
            "Refactor ALPHA module",
            new DateTimeOffset(2026, 4, 10, 9, 0, 0, TimeSpan.Zero));

        var sameDayLaterReasonMatch = MakeCommitment(
            new DateOnly(2026, 4, 10),
            "Prepare release checklist",
            new DateTimeOffset(2026, 4, 10, 14, 0, 0, TimeSpan.Zero),
            status: CommitmentStatus.Missed,
            outcomeReason: "Blocked on alpha review");

        var newestMatch = MakeCommitment(
            new DateOnly(2026, 4, 12),
            "Ship Alpha patch",
            new DateTimeOffset(2026, 4, 12, 8, 30, 0, TimeSpan.Zero));

        var wildcardLiteral = MakeCommitment(
            new DateOnly(2026, 4, 13),
            "Reach 100%_done\\verified",
            new DateTimeOffset(2026, 4, 13, 9, 0, 0, TimeSpan.Zero));

        var wildcardNonMatch = MakeCommitment(
            new DateOnly(2026, 4, 13),
            "Reach 1000Xdone\\verified",
            new DateTimeOffset(2026, 4, 13, 10, 0, 0, TimeSpan.Zero));

        var unrelated = MakeCommitment(
            new DateOnly(2026, 4, 14),
            "Draft architecture notes",
            new DateTimeOffset(2026, 4, 14, 9, 0, 0, TimeSpan.Zero),
            status: CommitmentStatus.Kept,
            outcomeReason: "Finished ahead of schedule");

        await commitments.AddAsync(olderTextMatch);
        await commitments.AddAsync(sameDayLaterReasonMatch);
        await commitments.AddAsync(newestMatch);
        await commitments.AddAsync(wildcardLiteral);
        await commitments.AddAsync(wildcardNonMatch);
        await commitments.AddAsync(unrelated);

        var allMatches = await commitments.SearchAsync("alpha");
        Assert.Equal(
            [newestMatch.Id, sameDayLaterReasonMatch.Id, olderTextMatch.Id],
            allMatches.Select(c => c.Id).ToArray());

        var limited = await commitments.SearchAsync("ALPHA", limit: 2);
        Assert.Equal(
            [newestMatch.Id, sameDayLaterReasonMatch.Id],
            limited.Select(c => c.Id).ToArray());

        var escapedMatches = await commitments.SearchAsync("100%_done\\");
        Assert.Equal([wildcardLiteral.Id], escapedMatches.Select(c => c.Id).ToArray());

        Assert.Empty(await commitments.SearchAsync(""));
        Assert.Empty(await commitments.SearchAsync("   "));
        Assert.Empty(await commitments.SearchAsync("alpha", limit: 0));
        Assert.Empty(await commitments.SearchAsync("alpha", limit: -3));
    }

    [Fact]
    public async Task GetDayAsync_AssemblesCommitmentsAndReflectionsForRequestedDay()
    {
        var commitments = _provider.GetRequiredService<ICommitmentRepository>();
        var reflections = _provider.GetRequiredService<IReflectionRepository>();

        var targetDay = new DateOnly(2026, 4, 15);
        var otherDay = new DateOnly(2026, 4, 16);

        var lateCommitment = MakeCommitment(
            targetDay,
            "Evening cleanup",
            new DateTimeOffset(2026, 4, 15, 10, 0, 0, TimeSpan.Zero),
            dueAt: new DateTimeOffset(2026, 4, 15, 18, 0, 0, TimeSpan.Zero));

        var earlyCommitment = MakeCommitment(
            targetDay,
            "Morning build fix",
            new DateTimeOffset(2026, 4, 15, 9, 0, 0, TimeSpan.Zero),
            dueAt: new DateTimeOffset(2026, 4, 15, 12, 0, 0, TimeSpan.Zero));

        var otherDayCommitment = MakeCommitment(
            otherDay,
            "Next day task",
            new DateTimeOffset(2026, 4, 16, 9, 0, 0, TimeSpan.Zero));

        var lateReflection = MakeReflection(
            targetDay,
            ReflectionKind.Evening,
            "Good wrap-up",
            new DateTimeOffset(2026, 4, 15, 20, 0, 0, TimeSpan.Zero),
            prompt: "What worked today?",
            draft: "Steady progress on the build.");

        var earlyReflection = MakeReflection(
            targetDay,
            ReflectionKind.OneLine,
            "Quick morning note",
            new DateTimeOffset(2026, 4, 15, 11, 0, 0, TimeSpan.Zero));

        var otherDayReflection = MakeReflection(
            otherDay,
            ReflectionKind.Free,
            "Different day entry",
            new DateTimeOffset(2026, 4, 16, 15, 0, 0, TimeSpan.Zero));

        await commitments.AddAsync(lateCommitment);
        await commitments.AddAsync(earlyCommitment);
        await commitments.AddAsync(otherDayCommitment);
        await reflections.AddAsync(lateReflection);
        await reflections.AddAsync(earlyReflection);
        await reflections.AddAsync(otherDayReflection);

        using var scope = _provider.CreateScope();
        var journal = scope.ServiceProvider.GetRequiredService<IJournalService>();
        Assert.IsType<JournalService>(journal);

        var day = await journal.GetDayAsync(targetDay);
        Assert.Equal(targetDay, day.Date);
        Assert.Equal([earlyCommitment.Id, lateCommitment.Id], day.Commitments.Select(c => c.Id).ToArray());
        Assert.Equal([earlyReflection.Id, lateReflection.Id], day.Reflections.Select(r => r.Id).ToArray());

        var emptyDay = await journal.GetDayAsync(new DateOnly(2026, 4, 1));
        Assert.Equal(new DateOnly(2026, 4, 1), emptyDay.Date);
        Assert.Empty(emptyDay.Commitments);
        Assert.Empty(emptyDay.Reflections);
    }

    [Fact]
    public async Task GetDaysWithEntriesAsync_ListsDistinctDaysNewestFirstWithinInclusiveBounds()
    {
        var commitments = _provider.GetRequiredService<ICommitmentRepository>();
        var reflections = _provider.GetRequiredService<IReflectionRepository>();

        var d0 = new DateOnly(2026, 4, 9);   // before range
        var d1 = new DateOnly(2026, 4, 10);  // commitment only
        var d2 = new DateOnly(2026, 4, 11);  // reflection only
        var d3 = new DateOnly(2026, 4, 12);  // both commitment and reflection (must appear once)
        var d4 = new DateOnly(2026, 4, 14);  // after range

        await commitments.AddAsync(MakeCommitment(d0, "Before", new DateTimeOffset(2026, 4, 9, 9, 0, 0, TimeSpan.Zero)));
        await commitments.AddAsync(MakeCommitment(d1, "Commitment only", new DateTimeOffset(2026, 4, 10, 9, 0, 0, TimeSpan.Zero)));
        await reflections.AddAsync(MakeReflection(d2, ReflectionKind.OneLine, "Reflection only", new DateTimeOffset(2026, 4, 11, 18, 0, 0, TimeSpan.Zero)));
        await commitments.AddAsync(MakeCommitment(d3, "Both - commitment", new DateTimeOffset(2026, 4, 12, 9, 0, 0, TimeSpan.Zero)));
        await reflections.AddAsync(MakeReflection(d3, ReflectionKind.Evening, "Both - reflection", new DateTimeOffset(2026, 4, 12, 20, 0, 0, TimeSpan.Zero)));
        await reflections.AddAsync(MakeReflection(d4, ReflectionKind.Free, "After", new DateTimeOffset(2026, 4, 14, 12, 0, 0, TimeSpan.Zero)));

        using var scope = _provider.CreateScope();
        var journal = scope.ServiceProvider.GetRequiredService<IJournalService>();

        var days = await journal.GetDaysWithEntriesAsync(d1, d3);
        Assert.Equal([d3, d2, d1], days);

        var allDays = await journal.GetDaysWithEntriesAsync(DateOnly.MinValue, DateOnly.MaxValue);
        Assert.Equal([d4, d3, d2, d1, d0], allDays);

        Assert.Empty(await journal.GetDaysWithEntriesAsync(d3, d1));
        Assert.Empty(await journal.GetDaysWithEntriesAsync(new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 10)));
    }

    [Fact]
    public async Task SearchAsync_SearchesAcrossCommitmentsAndReflectionsGroupsByDayNewestFirst()
    {
        var commitments = _provider.GetRequiredService<ICommitmentRepository>();
        var reflections = _provider.GetRequiredService<IReflectionRepository>();

        var d1 = new DateOnly(2026, 4, 10); // commitment text match + unrelated reflection
        var d2 = new DateOnly(2026, 4, 11); // reflection prompt match only
        var d3 = new DateOnly(2026, 4, 12); // both commitment reason match AND reflection draft match
        var d4 = new DateOnly(2026, 4, 13); // reflection text match only
        var d5 = new DateOnly(2026, 4, 14); // no match

        var c1 = MakeCommitment(d1, "Design focus sprint", new DateTimeOffset(2026, 4, 10, 9, 0, 0, TimeSpan.Zero));
        var c1Unrelated = MakeCommitment(d1, "Order supplies", new DateTimeOffset(2026, 4, 10, 10, 0, 0, TimeSpan.Zero));
        var r1Unrelated = MakeReflection(d1, ReflectionKind.OneLine, "Quiet evening", new DateTimeOffset(2026, 4, 10, 20, 0, 0, TimeSpan.Zero));

        var r2 = MakeReflection(
            d2,
            ReflectionKind.Evening,
            "Took a walk at noon",
            new DateTimeOffset(2026, 4, 11, 19, 0, 0, TimeSpan.Zero),
            prompt: "How was your FOCUS before lunch?");

        var c3 = MakeCommitment(
            d3,
            "Complete schema review",
            new DateTimeOffset(2026, 4, 12, 9, 0, 0, TimeSpan.Zero),
            status: CommitmentStatus.Partial,
            outcomeReason: "Lost focus after interrupts");
        var r3 = MakeReflection(
            d3,
            ReflectionKind.Evening,
            "Need quieter afternoons",
            new DateTimeOffset(2026, 4, 12, 20, 0, 0, TimeSpan.Zero),
            draft: "Two long focus blocks in the morning.");

        var r4 = MakeReflection(
            d4,
            ReflectionKind.OneLine,
            "Strong Focus all morning",
            new DateTimeOffset(2026, 4, 13, 18, 0, 0, TimeSpan.Zero));

        var c5 = MakeCommitment(d5, "Write documentation", new DateTimeOffset(2026, 4, 14, 9, 0, 0, TimeSpan.Zero));

        await commitments.AddAsync(c1);
        await commitments.AddAsync(c1Unrelated);
        await reflections.AddAsync(r1Unrelated);
        await reflections.AddAsync(r2);
        await commitments.AddAsync(c3);
        await reflections.AddAsync(r3);
        await reflections.AddAsync(r4);
        await commitments.AddAsync(c5);

        using var scope = _provider.CreateScope();
        var journal = scope.ServiceProvider.GetRequiredService<IJournalService>();

        var results = await journal.SearchAsync("  focus  ");
        Assert.Equal([d4, d3, d2, d1], results.Select(day => day.Date).ToArray());

        // d4: reflection text match only
        Assert.Empty(results[0].Commitments);
        Assert.Equal([r4.Id], results[0].Reflections.Select(r => r.Id).ToArray());

        // d3: merged commitment reason match and reflection draft match
        Assert.Equal([c3.Id], results[1].Commitments.Select(c => c.Id).ToArray());
        Assert.Equal([r3.Id], results[1].Reflections.Select(r => r.Id).ToArray());

        // d2: reflection prompt match only
        Assert.Empty(results[2].Commitments);
        Assert.Equal([r2.Id], results[2].Reflections.Select(r => r.Id).ToArray());

        // d1: commitment text match only (non-matching commitment and reflection excluded)
        Assert.Equal([c1.Id], results[3].Commitments.Select(c => c.Id).ToArray());
        Assert.Empty(results[3].Reflections);

        // Limit restricts number of returned days newest first
        var limited = await journal.SearchAsync("focus", limit: 2);
        Assert.Equal([d4, d3], limited.Select(day => day.Date).ToArray());

        Assert.Empty(await journal.SearchAsync(""));
        Assert.Empty(await journal.SearchAsync("   "));
        Assert.Empty(await journal.SearchAsync("focus", limit: 0));
    }

    [Fact]
    public async Task SearchAsync_ManyMatchesOnNewestDayDoesNotStarveOlderMatchingDays()
    {
        var commitments = _provider.GetRequiredService<ICommitmentRepository>();
        var newestDay = new DateOnly(2026, 4, 20);
        var olderDay = new DateOnly(2026, 4, 10);

        // Insert 6 matching commitments on the newest day and 1 on an older day.
        for (var i = 0; i < 6; i++)
        {
            await commitments.AddAsync(MakeCommitment(
                newestDay,
                $"Milestone task #{i}",
                new DateTimeOffset(2026, 4, 20, 8, i, 0, TimeSpan.Zero)));
        }

        await commitments.AddAsync(MakeCommitment(
            olderDay,
            "Earlier milestone task",
            new DateTimeOffset(2026, 4, 10, 9, 0, 0, TimeSpan.Zero)));

        using var scope = _provider.CreateScope();
        var journal = scope.ServiceProvider.GetRequiredService<IJournalService>();

        var results = await journal.SearchAsync("milestone", limit: 2);
        Assert.Equal([newestDay, olderDay], results.Select(day => day.Date).ToArray());
        Assert.Equal(6, results[0].Commitments.Count);
        Assert.Single(results[1].Commitments);
    }

    [Fact]
    public async Task EditAndDeleteReflectionThroughService_UpdatesJournalQueries()
    {
        var date = new DateOnly(2026, 4, 18);

        using var scope = _provider.CreateScope();
        var reflectionService = scope.ServiceProvider.GetRequiredService<IReflectionService>();
        var journal = scope.ServiceProvider.GetRequiredService<IJournalService>();

        var saved = await reflectionService.SaveAsync(
            date,
            ReflectionKind.Evening,
            "Initial reflection note",
            prompt: "What stood out?",
            draft: "Draft summary");

        Assert.Equal([date], await journal.GetDaysWithEntriesAsync(date, date));

        await reflectionService.EditAsync(saved.Id, "Updated reflection with nebula keyword");
        var afterEdit = await journal.GetDayAsync(date);
        Assert.Single(afterEdit.Reflections);
        Assert.Equal("Updated reflection with nebula keyword", afterEdit.Reflections[0].Text);

        var searchAfterEdit = await journal.SearchAsync("nebula");
        Assert.Single(searchAfterEdit);
        Assert.Equal(date, searchAfterEdit[0].Date);

        await reflectionService.DeleteAsync(saved.Id);
        Assert.Empty(await journal.GetDaysWithEntriesAsync(date, date));
        Assert.Empty((await journal.GetDayAsync(date)).Reflections);
        Assert.Empty(await journal.SearchAsync("nebula"));
    }

    private static Commitment MakeCommitment(
        DateOnly localDate,
        string text,
        DateTimeOffset createdAt,
        DateTimeOffset? dueAt = null,
        CommitmentStatus status = CommitmentStatus.Open,
        string? outcomeReason = null) =>
        new()
        {
            LocalDate = localDate,
            Text = text,
            DueAt = dueAt ?? createdAt.AddHours(8),
            Source = CommitmentSource.MorningCheckIn,
            Status = status,
            CreatedAt = createdAt,
            OutcomeReason = outcomeReason
        };

    private static Reflection MakeReflection(
        DateOnly localDate,
        ReflectionKind kind,
        string text,
        DateTimeOffset createdAt,
        string? prompt = null,
        string? draft = null) =>
        new()
        {
            LocalDate = localDate,
            Kind = kind,
            Prompt = prompt,
            Text = text,
            Draft = draft,
            CreatedAt = createdAt,
            UpdatedAt = createdAt
        };
}
