using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Zoe.AI.DependencyInjection;
using Zoe.AI.Interfaces;
using Zoe.AI.Prompts;
using Zoe.AI.Services;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;
using Zoe.Infrastructure.DependencyInjection;
using Zoe.Infrastructure.Persistence;
using Zoe.Infrastructure.Services;

namespace Zoe.Tests;

public class MemoryV2Tests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-memv2-{Guid.NewGuid():N}.db");
    private readonly List<string> _extraDatabasePaths = [];
    private readonly TimeZoneInfo _zone = LocalDayTests.CreateDstZone();
    private readonly FakeTimeProvider _clock = new();
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync()
    {
        _clock.SetLocalTimeZone(_zone);
        // Monday 2026-06-15 00:00 local so every test can advance monotonically from week start.
        _clock.SetUtcNow(LocalDay.At(new DateOnly(2026, 6, 15), TimeOnly.MinValue, _zone));

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:ZoeDatabase"] = $"Data Source={_databasePath}"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddZoeInfrastructure(config);
        services.AddZoeAi();

        _provider = services.BuildServiceProvider();
        await _provider.MigrateZoeDatabaseAsync();
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        TestDatabase.Delete(_databasePath);
        foreach (var path in _extraDatabasePaths)
        {
            TestDatabase.Delete(path);
        }
    }

    [Fact]
    public void HeuristicExtractionMethod_IsRemoved()
    {
        Assert.Null(typeof(IMemoryService).GetMethod("ExtractMemoriesFromHistoryAsync"));
        Assert.Null(typeof(MemoryService).GetMethod("ExtractMemoriesFromHistoryAsync"));
    }

    [Fact]
    public async Task ApplyDistillation_InsertsAndUpdatesMemories()
    {
        using var scope = _provider.CreateScope();
        var memoryService = scope.ServiceProvider.GetRequiredService<IMemoryService>();

        var firstApply = await memoryService.ApplyDistillationAsync(new MemoryDistillationResult(
            Upserts:
            [
                new MemoryUpsert(
                    Id: null,
                    Statement: "Morning blocks before 11:00 yield the deepest coding focus",
                    Category: "strength",
                    Evidence: ["reflection:r1", "stat:4.5h morning work"],
                    Confidence: 0.72)
            ],
            Retire: []));

        Assert.Equal(1, firstApply.Inserted);
        Assert.Equal(0, firstApply.Updated);
        Assert.Equal(0, firstApply.Retired);
        Assert.Equal(0, firstApply.SkippedTombstoned);

        var created = Assert.Single(await memoryService.GetAllMemoriesAsync());
        Assert.Equal("strength", created.Category);
        Assert.Equal("Morning blocks before 11:00 yield the deepest coding focus", created.Statement);
        Assert.Equal(["reflection:r1", "stat:4.5h morning work"], created.Evidence);
        Assert.Equal(0.72, created.Confidence, precision: 4);
        Assert.Equal(_clock.GetUtcNow(), created.CreatedAt);
        Assert.Equal(_clock.GetUtcNow(), created.LastConfirmedAt);
        Assert.False(created.IsUserEdited);

        _clock.Advance(TimeSpan.FromDays(7));
        var secondApply = await memoryService.ApplyDistillationAsync(new MemoryDistillationResult(
            Upserts:
            [
                new MemoryUpsert(
                    Id: created.Id,
                    Statement: "Uninterrupted morning blocks before noon produce the most goal progress",
                    Category: "pattern",
                    Evidence: ["reflection:r2", "commitment:c1"],
                    Confidence: 0.88)
            ],
            Retire: []));

        Assert.Equal(0, secondApply.Inserted);
        Assert.Equal(1, secondApply.Updated);

        var updated = Assert.Single(await memoryService.GetAllMemoriesAsync());
        Assert.Equal(created.Id, updated.Id);
        Assert.Equal("pattern", updated.Category);
        Assert.Equal("Uninterrupted morning blocks before noon produce the most goal progress", updated.Statement);
        Assert.Equal(["reflection:r2", "commitment:c1"], updated.Evidence);
        Assert.Equal(0.88, updated.Confidence, precision: 4);
        Assert.Equal(created.CreatedAt, updated.CreatedAt);
        Assert.Equal(_clock.GetUtcNow(), updated.LastConfirmedAt);
    }

    [Fact]
    public async Task ApplyDistillation_ProtectsUserEditedStatementAndOnlyRaisesConfidence()
    {
        using var scope = _provider.CreateScope();
        var memoryService = scope.ServiceProvider.GetRequiredService<IMemoryService>();

        await memoryService.ApplyDistillationAsync(new MemoryDistillationResult(
            Upserts:
            [
                new MemoryUpsert(
                    Id: null,
                    Statement: "Initial distilled statement",
                    Category: "preference",
                    Evidence: ["reflection:r1"],
                    Confidence: 0.65)
            ],
            Retire: []));

        var original = Assert.Single(await memoryService.GetAllMemoriesAsync());

        var edited = await memoryService.EditMemoryAsync(
            original.Id,
            "My custom wording that must stay",
            "preference");
        Assert.True(edited.IsUserEdited);
        Assert.Equal("My custom wording that must stay", edited.Statement);

        // Distillation proposing a rewrite and LOWER confidence keeps wording and keeps 0.65.
        _clock.Advance(TimeSpan.FromDays(7));
        await memoryService.ApplyDistillationAsync(new MemoryDistillationResult(
            Upserts:
            [
                new MemoryUpsert(
                    Id: original.Id,
                    Statement: "Model attempted rewrite",
                    Category: "obstacle",
                    Evidence: ["stat:week2"],
                    Confidence: 0.40)
            ],
            Retire: []));

        var afterLower = Assert.Single(await memoryService.GetAllMemoriesAsync());
        Assert.Equal("My custom wording that must stay", afterLower.Statement);
        Assert.Equal("preference", afterLower.Category);
        Assert.Equal(0.65, afterLower.Confidence, precision: 4);
        Assert.Equal(["reflection:r1", "stat:week2"], afterLower.Evidence);
        Assert.Equal(_clock.GetUtcNow(), afterLower.LastConfirmedAt);
        Assert.True(afterLower.IsUserEdited);

        // Distillation proposing HIGHER confidence raises confidence while still keeping statement.
        _clock.Advance(TimeSpan.FromDays(7));
        await memoryService.ApplyDistillationAsync(new MemoryDistillationResult(
            Upserts:
            [
                new MemoryUpsert(
                    Id: original.Id,
                    Statement: "Another model rewrite",
                    Category: "strength",
                    Evidence: ["reflection:r3"],
                    Confidence: 0.92)
            ],
            Retire: []));

        var afterHigher = Assert.Single(await memoryService.GetAllMemoriesAsync());
        Assert.Equal("My custom wording that must stay", afterHigher.Statement);
        Assert.Equal("preference", afterHigher.Category);
        Assert.Equal(0.92, afterHigher.Confidence, precision: 4);
        Assert.Equal(_clock.GetUtcNow(), afterHigher.LastConfirmedAt);
        Assert.True(afterHigher.IsUserEdited);
    }

    [Fact]
    public async Task DeleteMemory_AddsTombstoneThatBlocksNormalizedRecreation()
    {
        using var scope = _provider.CreateScope();
        var memoryService = scope.ServiceProvider.GetRequiredService<IMemoryService>();
        var memoryRepo = scope.ServiceProvider.GetRequiredService<IMemoryRepository>();

        await memoryService.ApplyDistillationAsync(new MemoryDistillationResult(
            Upserts:
            [
                new MemoryUpsert(
                    Id: null,
                    Statement: "Drifts to video sites after lunch.",
                    Category: "obstacle",
                    Evidence: ["stat:3 afternoon drifts"],
                    Confidence: 0.8)
            ],
            Retire: []));

        var created = Assert.Single(await memoryService.GetAllMemoriesAsync());

        await memoryService.DeleteMemoryAsync(created.Id);

        Assert.Empty(await memoryService.GetAllMemoriesAsync());
        var tombstones = await memoryRepo.GetTombstoneHashesAsync();
        Assert.Single(tombstones);

        // Re-creating the same statement (with different casing, spacing, and trailing punctuation) is skipped.
        var apply = await memoryService.ApplyDistillationAsync(new MemoryDistillationResult(
            Upserts:
            [
                new MemoryUpsert(
                    Id: null,
                    Statement: "  DRIFTS   to video sites after lunch  ",
                    Category: "obstacle",
                    Evidence: ["stat:2 more drifts"],
                    Confidence: 0.9),
                new MemoryUpsert(
                    Id: null,
                    Statement: "Prefers 25-minute starter sprints",
                    Category: "preference",
                    Evidence: ["reflection:r9"],
                    Confidence: 0.7)
            ],
            Retire: []));

        Assert.Equal(1, apply.Inserted);
        Assert.Equal(1, apply.SkippedTombstoned);

        var surviving = Assert.Single(await memoryService.GetAllMemoriesAsync());
        Assert.Equal("Prefers 25-minute starter sprints", surviving.Statement);
    }

    [Fact]
    public async Task ApplyDistillation_RetiresWithoutCreatingTombstone()
    {
        using var scope = _provider.CreateScope();
        var memoryService = scope.ServiceProvider.GetRequiredService<IMemoryService>();
        var memoryRepo = scope.ServiceProvider.GetRequiredService<IMemoryRepository>();

        await memoryService.ApplyDistillationAsync(new MemoryDistillationResult(
            Upserts:
            [
                new MemoryUpsert(
                    Id: null,
                    Statement: "Struggles to start tasks on Mondays",
                    Category: "obstacle",
                    Evidence: ["commitment:c1"],
                    Confidence: 0.6)
            ],
            Retire: []));

        var created = Assert.Single(await memoryService.GetAllMemoriesAsync());

        var retiredApply = await memoryService.ApplyDistillationAsync(new MemoryDistillationResult(
            Upserts: [],
            Retire: [created.Id]));

        Assert.Equal(1, retiredApply.Retired);
        Assert.Empty(await memoryService.GetAllMemoriesAsync());
        Assert.Empty(await memoryRepo.GetTombstoneHashesAsync());

        // Because retiring does not tombstone, a later week with new evidence can re-create it.
        var reinsert = await memoryService.ApplyDistillationAsync(new MemoryDistillationResult(
            Upserts:
            [
                new MemoryUpsert(
                    Id: null,
                    Statement: "Struggles to start tasks on Mondays",
                    Category: "obstacle",
                    Evidence: ["commitment:c8"],
                    Confidence: 0.75)
            ],
            Retire: []));

        Assert.Equal(1, reinsert.Inserted);
        Assert.Equal(0, reinsert.SkippedTombstoned);
        Assert.Single(await memoryService.GetAllMemoriesAsync());
    }

    [Fact]
    public async Task GetRelevantMemories_OrdersByDecayedRelevanceAndOmitsUnderZeroPointOne()
    {
        var now = _clock.GetUtcNow();
        var repo = _provider.GetRequiredService<IMemoryRepository>();

        // 0.6 * 0.5^(0/30) = 0.60 -> rank 1
        var freshMedium = new Memory
        {
            Category = "pattern",
            Statement = "Fresh medium confidence",
            Confidence = 0.60,
            CreatedAt = now,
            LastConfirmedAt = now
        };

        // 0.9 * 0.5^(30/30) = 0.45 -> rank 2 (higher raw confidence, but decayed below freshMedium)
        var monthOldHigh = new Memory
        {
            Category = "strength",
            Statement = "Month-old high confidence",
            Confidence = 0.90,
            CreatedAt = now.AddDays(-30),
            LastConfirmedAt = now.AddDays(-30)
        };

        // 0.8 * 0.5^(90/30) = 0.10 -> rank 3 (exactly at 0.1 threshold -> included)
        var boundary = new Memory
        {
            Category = "preference",
            Statement = "Boundary at 0.10",
            Confidence = 0.80,
            CreatedAt = now.AddDays(-90),
            LastConfirmedAt = now.AddDays(-90)
        };

        // 0.8 * 0.5^(91/30) ~= 0.0977 < 0.1 -> excluded from prompts
        var decayedOut = new Memory
        {
            Category = "obstacle",
            Statement = "Decayed below 0.10",
            Confidence = 0.80,
            CreatedAt = now.AddDays(-91),
            LastConfirmedAt = now.AddDays(-91)
        };

        // 0.09 * 0.5^(0/30) = 0.09 < 0.1 -> excluded from prompts
        var tooLowConfidence = new Memory
        {
            Category = "obstacle",
            Statement = "Fresh but below 0.10",
            Confidence = 0.09,
            CreatedAt = now,
            LastConfirmedAt = now
        };

        await repo.AddAsync(decayedOut);
        await repo.AddAsync(monthOldHigh);
        await repo.AddAsync(tooLowConfidence);
        await repo.AddAsync(boundary);
        await repo.AddAsync(freshMedium);

        var relevant = await repo.GetRelevantAsync(limit: 10);

        Assert.Equal(3, relevant.Count);
        Assert.Equal(freshMedium.Id, relevant[0].Id);
        Assert.Equal(monthOldHigh.Id, relevant[1].Id);
        Assert.Equal(boundary.Id, relevant[2].Id);

        // GetAllMemoriesAsync still includes decayed memories so the user can view/manage them.
        using var scope = _provider.CreateScope();
        var all = await scope.ServiceProvider.GetRequiredService<IMemoryService>().GetAllMemoriesAsync();
        Assert.Equal(5, all.Count);
    }

    [Fact]
    public async Task CoachService_PuttingMemoriesInPrompt_UpdatesLastReferencedAtAndReferenceCount()
    {
        var day = new DateOnly(2026, 6, 16);
        var checkTime = LocalDay.At(day, new TimeOnly(10, 30), _zone);
        _clock.SetUtcNow(checkTime);

        var settingsRepo = _provider.GetRequiredService<ISettingsRepository>();
        await settingsRepo.SaveAsync(new UserSettings
        {
            WorkDayStart = new TimeOnly(8, 0),
            WorkDayEnd = new TimeOnly(18, 0),
            InterventionCooldownMinutes = 15,
            MaxInterventionsPerHour = 3,
            UpdatedAt = checkTime
        });

        var memoryRepo = _provider.GetRequiredService<IMemoryRepository>();
        var activeMemory = new Memory
        {
            Category = "pattern",
            Statement = "Closing chat apps helps recover from drift quickly",
            Evidence = ["reflection:r1"],
            Confidence = 0.85,
            CreatedAt = checkTime.AddDays(-2),
            LastConfirmedAt = checkTime.AddDays(-2),
            ReferenceCount = 0
        };
        var decayedMemory = new Memory
        {
            Category = "obstacle",
            Statement = "Old faded memory",
            Confidence = 0.2,
            CreatedAt = checkTime.AddDays(-60),
            LastConfirmedAt = checkTime.AddDays(-60),
            ReferenceCount = 0
        };
        await memoryRepo.AddAsync(activeMemory);
        await memoryRepo.AddAsync(decayedMemory);

        using var scope = _provider.CreateScope();
        var sp = scope.ServiceProvider;
        var commitments = sp.GetRequiredService<ICommitmentService>();
        await commitments.CreateAsync(
            "Finish API refactor",
            day,
            LocalDay.At(day, new TimeOnly(17, 0), _zone),
            CommitmentSource.MorningCheckIn);

        var eventStore = sp.GetRequiredService<IEventStore>();
        await eventStore.AppendAsync(ActivityEvent.Create(
            EventType.WindowChanged,
            "WindowMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["application"] = "chrome",
                ["windowTitle"] = "YouTube - Clips"
            }),
            timestamp: checkTime.AddMinutes(-12)));

        var llmClient = new CapturingLlmClient(new LlmResponse(
            "You committed to \"Finish API refactor\". Ready to switch back?",
            Usage: new LlmUsage("claude-opus-5-5", 100, 20, 0, 0),
            IsFallback: false));

        var coach = new CoachService(
            sp.GetRequiredService<IContextService>(),
            sp.GetRequiredService<IRuleEngine>(),
            sp.GetRequiredService<IDecisionEngine>(),
            sp.GetRequiredService<IGoalRepository>(),
            sp.GetRequiredService<ICoachingContextBuilder>(),
            sp.GetRequiredService<ISpanService>(),
            sp.GetRequiredService<IMemoryService>(),
            sp.GetRequiredService<ISettingsRepository>(),
            llmClient,
            NullLogger<CoachService>.Instance,
            sp.GetRequiredService<IPrivacyFilter>(),
            _clock);

        var intervention = await coach.EvaluateInterventionAsync();

        Assert.NotNull(intervention);
        Assert.NotNull(llmClient.LastRequest);
        Assert.Contains(activeMemory.Statement, llmClient.LastRequest.Prompt);
        Assert.DoesNotContain(decayedMemory.Statement, llmClient.LastRequest.Prompt);

        var reloadedActive = await memoryRepo.GetByIdAsync(activeMemory.Id);
        var reloadedDecayed = await memoryRepo.GetByIdAsync(decayedMemory.Id);

        Assert.NotNull(reloadedActive);
        Assert.Equal(1, reloadedActive.ReferenceCount);
        Assert.Equal(checkTime, reloadedActive.LastReferencedAt);

        Assert.NotNull(reloadedDecayed);
        Assert.Equal(0, reloadedDecayed.ReferenceCount);
        Assert.Null(reloadedDecayed.LastReferencedAt);
    }

    [Fact]
    public async Task MemoryDistillationService_GathersWeekInputsAndMemorySourcesAndAppliesJson()
    {
        var weekStart = new DateOnly(2026, 6, 15);
        var tuesday = new DateOnly(2026, 6, 16);
        var now = LocalDay.At(new DateOnly(2026, 6, 21), new TimeOnly(21, 0), _zone);
        _clock.SetUtcNow(now);

        var goal = new Goal
        {
            Name = "Ship Zoe v2",
            Why = "Build a dependable accountability system",
            Priority = 1,
            WeeklyHoursTarget = 10,
            CreatedAt = now.AddDays(-14)
        };
        await _provider.GetRequiredService<IGoalRepository>().AddAsync(goal);

        Guid commitmentId;
        Guid reflectionId;
        Guid staleMemoryId;

        using (var seedScope = _provider.CreateScope())
        {
            var commitments = seedScope.ServiceProvider.GetRequiredService<ICommitmentService>();
            var commitment = await commitments.CreateAsync(
                "Write unit tests for memory decay",
                tuesday,
                LocalDay.At(tuesday, new TimeOnly(17, 0), _zone),
                CommitmentSource.MorningCheckIn,
                goal.Id);
            await commitments.RecordOutcomeAsync(commitment.Id, CommitmentStatus.Missed, "Pulled into unexpected outage");
            commitmentId = commitment.Id;

            var reflections = seedScope.ServiceProvider.GetRequiredService<IReflectionService>();
            var reflection = await reflections.SaveAsync(
                tuesday,
                ReflectionKind.Evening,
                "Morning focus worked well; afternoons fell apart after meetings.");
            reflectionId = reflection.Id;

            var memoryRepo = seedScope.ServiceProvider.GetRequiredService<IMemoryRepository>();
            var stale = new Memory
            {
                Category = "pattern",
                Statement = "Always codes late at night",
                Confidence = 0.5,
                CreatedAt = now.AddDays(-20),
                LastConfirmedAt = now.AddDays(-20)
            };
            await memoryRepo.AddAsync(stale);
            staleMemoryId = stale.Id;
        }

        var responseJson =
            $$"""
            {
              "upserts": [
                {
                  "id": null,
                  "statement": "Afternoon meetings frequently derail planned tasks",
                  "category": "obstacle",
                  "evidence": ["reflection:{{reflectionId}}", "commitment:{{commitmentId}}", "stat:1 missed commitment"],
                  "confidence": 0.82
                }
              ],
              "retire": ["{{staleMemoryId}}"]
            }
            """;

        var fakeLlm = new CapturingLlmClient(new LlmResponse(
            responseJson,
            Usage: new LlmUsage("claude-opus-5-5", 500, 120, 0, 0),
            IsFallback: false));

        var activeSource = new FakeMemorySource("chat", "User mentioned preferring short written check-ins.");
        var silentSource = new FakeMemorySource("empty", null);

        using var scope = _provider.CreateScope();
        var sp = scope.ServiceProvider;
        var distiller = new MemoryDistillationService(
            sp.GetRequiredService<ISettingsRepository>(),
            sp.GetRequiredService<IGoalRepository>(),
            sp.GetRequiredService<IGoalProgressService>(),
            sp.GetRequiredService<IReflectionRepository>(),
            sp.GetRequiredService<ICommitmentRepository>(),
            sp.GetRequiredService<IMemoryRepository>(),
            sp.GetRequiredService<IMemoryService>(),
            [activeSource, silentSource],
            fakeLlm,
            NullLogger<MemoryDistillationService>.Instance);

        var applied = await distiller.DistillWeekAsync(weekStart);

        Assert.NotNull(applied);
        Assert.Equal(1, applied.Inserted);
        Assert.Equal(1, applied.Retired);

        Assert.NotNull(fakeLlm.LastRequest);
        Assert.Equal(LlmJob.MemoryDistill, fakeLlm.LastRequest.Job);
        Assert.Equal(LlmEffort.High, fakeLlm.LastRequest.Effort);
        Assert.Equal(PromptBuilder.MemoryDistillJsonSchema, fakeLlm.LastRequest.JsonSchema);

        var prompt = fakeLlm.LastRequest.Prompt;
        Assert.Contains($"reflection:{reflectionId}", prompt);
        Assert.Contains("Morning focus worked well; afternoons fell apart after meetings.", prompt);
        Assert.Contains($"commitment:{commitmentId}", prompt);
        Assert.Contains("Pulled into unexpected outage", prompt);
        Assert.Contains("Ship Zoe v2", prompt);
        Assert.Contains("### chat", prompt);
        Assert.Contains("User mentioned preferring short written check-ins.", prompt);
        Assert.DoesNotContain("### empty", prompt);

        var memories = await sp.GetRequiredService<IMemoryService>().GetAllMemoriesAsync();
        var created = Assert.Single(memories);
        Assert.Equal("Afternoon meetings frequently derail planned tasks", created.Statement);
        Assert.Equal("obstacle", created.Category);
        Assert.Equal(0.82, created.Confidence, precision: 4);
        Assert.Contains($"reflection:{reflectionId}", created.Evidence);
        Assert.Contains($"commitment:{commitmentId}", created.Evidence);
    }

    [Fact]
    public async Task MemoryDistillationLoop_RunsOncePerWeekOnSundayEveningAndCatchesUpForTwoDays()
    {
        var week1Start = new DateOnly(2026, 6, 15); // Mon Jun 15 .. Sun Jun 21
        var week2Start = new DateOnly(2026, 6, 22); // Mon Jun 22 .. Sun Jun 28
        var fakeDistiller = new FakeDistillationService();

        await using var provider = BuildLoopProvider(fakeDistiller);
        await provider.MigrateZoeDatabaseAsync();

        var loop = new MemoryDistillationLoopService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            _clock,
            NullLogger<MemoryDistillationLoopService>.Instance);

        // Sunday 20:59 -> before 21:00, should not run.
        _clock.SetUtcNow(LocalDay.At(new DateOnly(2026, 6, 21), new TimeOnly(20, 59), _zone));
        await loop.RunOnceAsync();
        Assert.Empty(fakeDistiller.DistilledWeeks);

        // Sunday 21:00 -> due for week 1, runs once and records MemoryDistilled.
        _clock.SetUtcNow(LocalDay.At(new DateOnly(2026, 6, 21), new TimeOnly(21, 0), _zone));
        await loop.RunOnceAsync();
        Assert.Equal([week1Start], fakeDistiller.DistilledWeeks);

        // Running again at Sunday 21:15 and Monday 09:00 -> already distilled, no second run.
        _clock.SetUtcNow(LocalDay.At(new DateOnly(2026, 6, 21), new TimeOnly(21, 15), _zone));
        await loop.RunOnceAsync();
        _clock.SetUtcNow(LocalDay.At(new DateOnly(2026, 6, 22), new TimeOnly(9, 0), _zone));
        await loop.RunOnceAsync();
        Assert.Equal([week1Start], fakeDistiller.DistilledWeeks);

        using (var scope = provider.CreateScope())
        {
            var events = await scope.ServiceProvider.GetRequiredService<IEventStore>()
                .GetByTypeAsync(EventType.MemoryDistilled);
            var recorded = Assert.Single(events);
            Assert.Equal("2026-06-15", recorded.Payload.Get("weekStart"));
        }

        // Next week: Sunday Jun 28 missed; Tuesday Jun 30 20:30 catches up for week 2!
        _clock.SetUtcNow(LocalDay.At(new DateOnly(2026, 6, 30), new TimeOnly(20, 30), _zone));
        await loop.RunOnceAsync();
        Assert.Equal([week1Start, week2Start], fakeDistiller.DistilledWeeks);

        // Tuesday 21:00 again -> already done.
        _clock.SetUtcNow(LocalDay.At(new DateOnly(2026, 6, 30), new TimeOnly(21, 0), _zone));
        await loop.RunOnceAsync();
        Assert.Equal([week1Start, week2Start], fakeDistiller.DistilledWeeks);
    }

    [Fact]
    public async Task MemoryDistillationLoop_DoesNotRunAfterTwoDayCatchUpExpiresAndRetriesAfterOffline()
    {
        var week1Start = new DateOnly(2026, 6, 15); // Sun Jun 21 21:00 .. Tue Jun 23 21:00
        var week2Start = new DateOnly(2026, 6, 22); // Sun Jun 28 21:00 .. Tue Jun 30 21:00
        var fakeDistiller = new FakeDistillationService { NextResult = null };

        await using var provider = BuildLoopProvider(fakeDistiller);
        await provider.MigrateZoeDatabaseAsync();

        var loop = new MemoryDistillationLoopService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            _clock,
            NullLogger<MemoryDistillationLoopService>.Instance);

        // Offline on Sunday 21:00 -> attempts distillation, gets null, does NOT record MemoryDistilled.
        _clock.SetUtcNow(LocalDay.At(new DateOnly(2026, 6, 21), new TimeOnly(21, 0), _zone));
        await loop.RunOnceAsync();
        Assert.Single(fakeDistiller.DistilledWeeks);

        using (var checkScope = provider.CreateScope())
        {
            var events = await checkScope.ServiceProvider.GetRequiredService<IEventStore>()
                .GetByTypeAsync(EventType.MemoryDistilled);
            Assert.Empty(events);
        }

        // Comes back online Monday 09:00 -> succeeds and records MemoryDistilled.
        fakeDistiller.NextResult = new MemoryDistillationApplyResult(1, 0, 0, 0);
        _clock.SetUtcNow(LocalDay.At(new DateOnly(2026, 6, 22), new TimeOnly(9, 0), _zone));
        await loop.RunOnceAsync();
        Assert.Equal([week1Start, week1Start], fakeDistiller.DistilledWeeks);

        // Week 2 missed past Tuesday 21:00 (Tuesday 21:01 & Wednesday 10:00) -> expired, does not run.
        _clock.SetUtcNow(LocalDay.At(new DateOnly(2026, 6, 30), new TimeOnly(21, 1), _zone));
        await loop.RunOnceAsync();
        _clock.SetUtcNow(LocalDay.At(new DateOnly(2026, 7, 1), new TimeOnly(10, 0), _zone));
        await loop.RunOnceAsync();

        Assert.DoesNotContain(week2Start, fakeDistiller.DistilledWeeks);
    }

    [Fact]
    public async Task MemoryDistillationService_ReturnsNullOnFallbackOrMalformedJsonWithoutMutating()
    {
        var weekStart = new DateOnly(2026, 6, 15);
        using var scope = _provider.CreateScope();
        var sp = scope.ServiceProvider;

        var fallbackDistiller = new MemoryDistillationService(
            sp.GetRequiredService<ISettingsRepository>(),
            sp.GetRequiredService<IGoalRepository>(),
            sp.GetRequiredService<IGoalProgressService>(),
            sp.GetRequiredService<IReflectionRepository>(),
            sp.GetRequiredService<ICommitmentRepository>(),
            sp.GetRequiredService<IMemoryRepository>(),
            sp.GetRequiredService<IMemoryService>(),
            [],
            new CapturingLlmClient(new LlmResponse("""{"upserts":[],"retire":[]}""", Usage: null, IsFallback: true)),
            NullLogger<MemoryDistillationService>.Instance);

        Assert.Null(await fallbackDistiller.DistillWeekAsync(weekStart));

        var badJsonDistiller = new MemoryDistillationService(
            sp.GetRequiredService<ISettingsRepository>(),
            sp.GetRequiredService<IGoalRepository>(),
            sp.GetRequiredService<IGoalProgressService>(),
            sp.GetRequiredService<IReflectionRepository>(),
            sp.GetRequiredService<ICommitmentRepository>(),
            sp.GetRequiredService<IMemoryRepository>(),
            sp.GetRequiredService<IMemoryService>(),
            [],
            new CapturingLlmClient(new LlmResponse("not valid json", Usage: null, IsFallback: false)),
            NullLogger<MemoryDistillationService>.Instance);

        Assert.Null(await badJsonDistiller.DistillWeekAsync(weekStart));
        Assert.Empty(await sp.GetRequiredService<IMemoryService>().GetAllMemoriesAsync());
    }

    private ServiceProvider BuildLoopProvider(IMemoryDistillationService distiller)
    {
        var loopDbPath = Path.Combine(Path.GetTempPath(), $"zoe-memloop-{Guid.NewGuid():N}.db");
        _extraDatabasePaths.Add(loopDbPath);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:ZoeDatabase"] = $"Data Source={loopDbPath}"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddZoeInfrastructure(config);
        services.AddSingleton(distiller);
        return services.BuildServiceProvider();
    }

    private sealed class CapturingLlmClient(LlmResponse response) : ILlmClient
    {
        public LlmRequest? LastRequest { get; private set; }

        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
        {
            LastRequest = request;
            return Task.FromResult(response);
        }
    }

    private sealed class FakeMemorySource(string name, string? description) : IMemorySource
    {
        public string Name => name;

        public Task<string?> DescribeWeekAsync(DateOnly weekStart, CancellationToken ct = default) =>
            Task.FromResult(description);
    }

    private sealed class FakeDistillationService : IMemoryDistillationService
    {
        public List<DateOnly> DistilledWeeks { get; } = [];

        public MemoryDistillationApplyResult? NextResult { get; set; } = new(1, 0, 0, 0);

        public Task<MemoryDistillationApplyResult?> DistillWeekAsync(
            DateOnly weekStart,
            CancellationToken cancellationToken = default)
        {
            DistilledWeeks.Add(weekStart);
            return Task.FromResult(NextResult);
        }
    }
}
