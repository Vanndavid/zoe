using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Infrastructure.DependencyInjection;
using Zoe.Infrastructure.Persistence;

namespace Zoe.Tests;

public class SqliteReflectionRepositoryTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-reflections-repo-{Guid.NewGuid():N}.db");
    private ServiceProvider _serviceProvider = null!;
    private IReflectionRepository _repository = null!;

    public async Task InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddDbContextFactory<ZoeDbContext>(options => options.UseSqlite($"Data Source={_databasePath}"));
        services.AddSingleton<IReflectionRepository, SqliteReflectionRepository>();
        _serviceProvider = services.BuildServiceProvider();

        await _serviceProvider.MigrateZoeDatabaseAsync();
        _repository = _serviceProvider.GetRequiredService<IReflectionRepository>();
    }

    public async Task DisposeAsync()
    {
        await _serviceProvider.DisposeAsync();
        TestDatabase.Delete(_databasePath);
    }

    [Fact]
    public async Task AddAndGetById_RoundTripsAllFields()
    {
        var commitmentId = Guid.NewGuid();
        var createdAt = new DateTimeOffset(2026, 4, 15, 20, 15, 30, TimeSpan.Zero);
        var updatedAt = createdAt.AddMinutes(5);

        var reflection = new Reflection
        {
            LocalDate = new DateOnly(2026, 4, 15),
            Kind = ReflectionKind.Evening,
            Prompt = "What went well today?",
            Text = "Finished the migration work cleanly.",
            Draft = "You spent three hours in the editor.",
            CommitmentId = commitmentId,
            CreatedAt = createdAt,
            UpdatedAt = updatedAt
        };

        await _repository.AddAsync(reflection);

        var loaded = await _repository.GetByIdAsync(reflection.Id);
        Assert.NotNull(loaded);
        Assert.Equal(reflection.Id, loaded.Id);
        Assert.Equal(new DateOnly(2026, 4, 15), loaded.LocalDate);
        Assert.Equal(ReflectionKind.Evening, loaded.Kind);
        Assert.Equal("What went well today?", loaded.Prompt);
        Assert.Equal("Finished the migration work cleanly.", loaded.Text);
        Assert.Equal("You spent three hours in the editor.", loaded.Draft);
        Assert.Equal(commitmentId, loaded.CommitmentId);
        Assert.Equal(createdAt, loaded.CreatedAt);
        Assert.Equal(updatedAt, loaded.UpdatedAt);
    }

    [Fact]
    public async Task UpdateAsync_UpdatesExistingAndIgnoresMissing()
    {
        var createdAt = new DateTimeOffset(2026, 4, 15, 18, 0, 0, TimeSpan.Zero);
        var original = new Reflection
        {
            LocalDate = new DateOnly(2026, 4, 15),
            Kind = ReflectionKind.OneLine,
            Text = "Initial thought",
            CreatedAt = createdAt,
            UpdatedAt = createdAt
        };

        await _repository.AddAsync(original);

        var updatedAt = createdAt.AddMinutes(10);
        var edited = new Reflection
        {
            Id = original.Id,
            LocalDate = original.LocalDate,
            Kind = original.Kind,
            Prompt = "Added prompt",
            Text = "Revised thought",
            Draft = "Added draft",
            CommitmentId = original.CommitmentId,
            CreatedAt = original.CreatedAt,
            UpdatedAt = updatedAt
        };

        await _repository.UpdateAsync(edited);

        var loaded = await _repository.GetByIdAsync(original.Id);
        Assert.NotNull(loaded);
        Assert.Equal("Revised thought", loaded.Text);
        Assert.Equal("Added prompt", loaded.Prompt);
        Assert.Equal("Added draft", loaded.Draft);
        Assert.Equal(createdAt, loaded.CreatedAt);
        Assert.Equal(updatedAt, loaded.UpdatedAt);

        // Updating a non-existent id should be a safe no-op.
        await _repository.UpdateAsync(new Reflection
        {
            Id = Guid.NewGuid(),
            LocalDate = new DateOnly(2026, 4, 15),
            Kind = ReflectionKind.Free,
            Text = "Missing",
            CreatedAt = createdAt,
            UpdatedAt = createdAt
        });
    }

    [Fact]
    public async Task DeleteAsync_RemovesExistingAndIgnoresMissing()
    {
        var timestamp = new DateTimeOffset(2026, 4, 15, 19, 0, 0, TimeSpan.Zero);
        var reflection = new Reflection
        {
            LocalDate = new DateOnly(2026, 4, 15),
            Kind = ReflectionKind.Free,
            Text = "To be deleted",
            CreatedAt = timestamp,
            UpdatedAt = timestamp
        };

        await _repository.AddAsync(reflection);
        Assert.NotNull(await _repository.GetByIdAsync(reflection.Id));

        await _repository.DeleteAsync(reflection.Id);
        Assert.Null(await _repository.GetByIdAsync(reflection.Id));

        // Deleting an unknown id should not throw.
        await _repository.DeleteAsync(Guid.NewGuid());
    }

    [Fact]
    public async Task GetRangeAsync_InclusiveBoundsOrderedByLocalDateThenCreatedAt()
    {
        var day1 = new DateOnly(2026, 4, 10);
        var day2 = new DateOnly(2026, 4, 11);
        var day3 = new DateOnly(2026, 4, 12);
        var day4 = new DateOnly(2026, 4, 13);
        var day5 = new DateOnly(2026, 4, 14);

        var beforeRange = MakeReflection(day1, ReflectionKind.OneLine, "Before", new DateTimeOffset(2026, 4, 10, 12, 0, 0, TimeSpan.Zero));
        var day2Late = MakeReflection(day2, ReflectionKind.Evening, "Day 2 late", new DateTimeOffset(2026, 4, 11, 21, 0, 0, TimeSpan.Zero));
        var day2Early = MakeReflection(day2, ReflectionKind.OneLine, "Day 2 early", new DateTimeOffset(2026, 4, 11, 9, 0, 0, TimeSpan.Zero));
        var day3Entry = MakeReflection(day3, ReflectionKind.Weekly, "Day 3 weekly", new DateTimeOffset(2026, 4, 12, 17, 0, 0, TimeSpan.Zero));
        var day4Entry = MakeReflection(day4, ReflectionKind.OneLine, "Day 4 boundary", new DateTimeOffset(2026, 4, 13, 14, 0, 0, TimeSpan.Zero));
        var afterRange = MakeReflection(day5, ReflectionKind.Free, "After", new DateTimeOffset(2026, 4, 14, 8, 0, 0, TimeSpan.Zero));

        // Insert intentionally out of order.
        await _repository.AddAsync(day4Entry);
        await _repository.AddAsync(beforeRange);
        await _repository.AddAsync(day2Late);
        await _repository.AddAsync(afterRange);
        await _repository.AddAsync(day3Entry);
        await _repository.AddAsync(day2Early);

        var allInRange = await _repository.GetRangeAsync(day2, day4);
        Assert.Equal(
            [day2Early.Id, day2Late.Id, day3Entry.Id, day4Entry.Id],
            allInRange.Select(r => r.Id).ToArray());

        var oneLinesOnly = await _repository.GetRangeAsync(day2, day4, ReflectionKind.OneLine);
        Assert.Equal(
            [day2Early.Id, day4Entry.Id],
            oneLinesOnly.Select(r => r.Id).ToArray());

        var weeklyOnly = await _repository.GetRangeAsync(day2, day4, ReflectionKind.Weekly);
        Assert.Equal([day3Entry.Id], weeklyOnly.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task SearchAsync_MatchesPromptTextAndDraftCaseInsensitivelyNewestFirst()
    {
        var t1 = new DateTimeOffset(2026, 4, 10, 10, 0, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 4, 11, 10, 0, 0, TimeSpan.Zero);
        var t3 = new DateTimeOffset(2026, 4, 12, 10, 0, 0, TimeSpan.Zero);
        var t4 = new DateTimeOffset(2026, 4, 13, 10, 0, 0, TimeSpan.Zero);

        var matchPrompt = new Reflection
        {
            LocalDate = new DateOnly(2026, 4, 10),
            Kind = ReflectionKind.Evening,
            Prompt = "How was your ENERGY level?",
            Text = "Steady afternoon",
            Draft = null,
            CreatedAt = t1,
            UpdatedAt = t1
        };

        var matchText = new Reflection
        {
            LocalDate = new DateOnly(2026, 4, 11),
            Kind = ReflectionKind.OneLine,
            Prompt = null,
            Text = "Low energy before coffee",
            Draft = null,
            CreatedAt = t2,
            UpdatedAt = t2
        };

        var matchDraft = new Reflection
        {
            LocalDate = new DateOnly(2026, 4, 12),
            Kind = ReflectionKind.Weekly,
            Prompt = "Weekly summary",
            Text = "Solid progress on roadmap",
            Draft = "You had strong Energy on Tuesday",
            CreatedAt = t3,
            UpdatedAt = t3
        };

        var unrelated = new Reflection
        {
            LocalDate = new DateOnly(2026, 4, 13),
            Kind = ReflectionKind.Free,
            Prompt = null,
            Text = "Hit 100% of planned items",
            Draft = null,
            CreatedAt = t4,
            UpdatedAt = t4
        };

        var wildcardNonMatch = new Reflection
        {
            LocalDate = new DateOnly(2026, 4, 13),
            Kind = ReflectionKind.Free,
            Text = "Hit 1000 of planned items",
            CreatedAt = t4.AddMinutes(1),
            UpdatedAt = t4.AddMinutes(1)
        };

        await _repository.AddAsync(matchPrompt);
        await _repository.AddAsync(matchText);
        await _repository.AddAsync(matchDraft);
        await _repository.AddAsync(unrelated);
        await _repository.AddAsync(wildcardNonMatch);

        var matches = await _repository.SearchAsync("energy");
        Assert.Equal(
            [matchDraft.Id, matchText.Id, matchPrompt.Id],
            matches.Select(r => r.Id).ToArray());

        var limited = await _repository.SearchAsync("ENERGY", limit: 2);
        Assert.Equal(
            [matchDraft.Id, matchText.Id],
            limited.Select(r => r.Id).ToArray());

        var percentMatches = await _repository.SearchAsync("100%");
        Assert.Equal([unrelated.Id], percentMatches.Select(r => r.Id).ToArray());

        Assert.Empty(await _repository.SearchAsync("   "));
        Assert.Empty(await _repository.SearchAsync("energy", limit: 0));
    }

    private static Reflection MakeReflection(
        DateOnly localDate,
        ReflectionKind kind,
        string text,
        DateTimeOffset createdAt) =>
        new()
        {
            LocalDate = localDate,
            Kind = kind,
            Text = text,
            CreatedAt = createdAt,
            UpdatedAt = createdAt
        };
}

public class ReflectionServiceTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 4, 15, 20, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SaveAsync_TrimsTextSetsTimestampsAndPublishesEventWithoutText()
    {
        var repository = new InMemoryReflectionRepository();
        var eventBus = new RecordingEventBus();
        var clock = new FakeTimeProvider(BaseTime);
        var service = new ReflectionService(repository, eventBus, clock);
        var commitmentId = Guid.NewGuid();
        var secretText = "Private note about focus struggles";
        var secretPrompt = "What distracted you today?";
        var secretDraft = "Private draft summary";

        var saved = await service.SaveAsync(
            new DateOnly(2026, 4, 15),
            ReflectionKind.Evening,
            $"  {secretText}  \n",
            prompt: secretPrompt,
            draft: secretDraft,
            commitmentId: commitmentId);

        Assert.Equal(secretText, saved.Text);
        Assert.Equal(new DateOnly(2026, 4, 15), saved.LocalDate);
        Assert.Equal(ReflectionKind.Evening, saved.Kind);
        Assert.Equal(secretPrompt, saved.Prompt);
        Assert.Equal(secretDraft, saved.Draft);
        Assert.Equal(commitmentId, saved.CommitmentId);
        Assert.Equal(BaseTime, saved.CreatedAt);
        Assert.Equal(BaseTime, saved.UpdatedAt);

        var stored = await repository.GetByIdAsync(saved.Id);
        Assert.NotNull(stored);
        Assert.Equal(secretText, stored.Text);

        var published = Assert.Single(eventBus.Published);
        Assert.Equal(EventType.UserReflection, published.Type);
        Assert.Equal(BaseTime, published.Timestamp);
        Assert.Equal(saved.Id.ToString(), published.Payload.Get("reflectionId"));
        Assert.Equal(nameof(ReflectionKind.Evening), published.Payload.Get("kind"));
        Assert.Equal("2026-04-15", published.Payload.Get("localDate"));
        Assert.Null(published.Payload.Get("deleted"));
        Assert.Equal(3, published.Payload.Data.Count);
        AssertPayloadContainsNoReflectionContent(published, secretText, secretPrompt, secretDraft);
    }

    [Fact]
    public async Task EditAsync_UpdatesTextAndTimestampAndPublishesEventWithoutText()
    {
        var repository = new InMemoryReflectionRepository();
        var eventBus = new RecordingEventBus();
        var clock = new FakeTimeProvider(BaseTime);
        var service = new ReflectionService(repository, eventBus, clock);

        var originalText = "First private reflection";
        var saved = await service.SaveAsync(
            new DateOnly(2026, 4, 15),
            ReflectionKind.Weekly,
            originalText,
            prompt: "Weekly review prompt",
            draft: "Weekly draft");

        clock.Advance(TimeSpan.FromMinutes(15));
        var editTime = clock.GetUtcNow();
        var updatedText = "Edited private reflection";

        var edited = await service.EditAsync(saved.Id, $"  {updatedText}\t");

        Assert.Equal(saved.Id, edited.Id);
        Assert.Equal(updatedText, edited.Text);
        Assert.Equal(BaseTime, edited.CreatedAt);
        Assert.Equal(editTime, edited.UpdatedAt);
        Assert.Equal(saved.Prompt, edited.Prompt);
        Assert.Equal(saved.Draft, edited.Draft);

        var stored = await repository.GetByIdAsync(saved.Id);
        Assert.NotNull(stored);
        Assert.Equal(updatedText, stored.Text);
        Assert.Equal(editTime, stored.UpdatedAt);

        Assert.Equal(2, eventBus.Published.Count);
        var editEvent = eventBus.Published[1];
        Assert.Equal(EventType.UserReflection, editEvent.Type);
        Assert.Equal(editTime, editEvent.Timestamp);
        Assert.Equal(saved.Id.ToString(), editEvent.Payload.Get("reflectionId"));
        Assert.Equal(nameof(ReflectionKind.Weekly), editEvent.Payload.Get("kind"));
        Assert.Equal("2026-04-15", editEvent.Payload.Get("localDate"));
        Assert.Null(editEvent.Payload.Get("deleted"));
        Assert.Equal(3, editEvent.Payload.Data.Count);
        AssertPayloadContainsNoReflectionContent(editEvent, originalText, updatedText, saved.Prompt, saved.Draft);
    }

    [Fact]
    public async Task EditAsync_UnknownId_ThrowsKeyNotFoundAndPublishesNoEvent()
    {
        var repository = new InMemoryReflectionRepository();
        var eventBus = new RecordingEventBus();
        var service = new ReflectionService(repository, eventBus, new FakeTimeProvider(BaseTime));

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            service.EditAsync(Guid.NewGuid(), "Valid replacement text"));

        Assert.Empty(eventBus.Published);
    }

    [Fact]
    public async Task DeleteAsync_RemovesReflectionAndPublishesDeletedEventWithoutText()
    {
        var repository = new InMemoryReflectionRepository();
        var eventBus = new RecordingEventBus();
        var clock = new FakeTimeProvider(BaseTime);
        var service = new ReflectionService(repository, eventBus, clock);

        var secretText = "Sensitive entry to remove";
        var saved = await service.SaveAsync(
            new DateOnly(2026, 4, 15),
            ReflectionKind.Quarterly,
            secretText);

        clock.Advance(TimeSpan.FromHours(1));
        var deleteTime = clock.GetUtcNow();

        await service.DeleteAsync(saved.Id);

        Assert.Null(await repository.GetByIdAsync(saved.Id));

        Assert.Equal(2, eventBus.Published.Count);
        var deleteEvent = eventBus.Published[1];
        Assert.Equal(EventType.UserReflection, deleteEvent.Type);
        Assert.Equal(deleteTime, deleteEvent.Timestamp);
        Assert.Equal(saved.Id.ToString(), deleteEvent.Payload.Get("reflectionId"));
        Assert.Equal(nameof(ReflectionKind.Quarterly), deleteEvent.Payload.Get("kind"));
        Assert.Equal("2026-04-15", deleteEvent.Payload.Get("localDate"));
        Assert.Equal("true", deleteEvent.Payload.Get("deleted"));
        Assert.Equal(4, deleteEvent.Payload.Data.Count);
        AssertPayloadContainsNoReflectionContent(deleteEvent, secretText);

        // Deleting again should be a no-op with no extra event.
        await service.DeleteAsync(saved.Id);
        Assert.Equal(2, eventBus.Published.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("   \t\r\n  ")]
    public async Task SaveAndEdit_RejectEmptyOrWhitespaceText(string invalidText)
    {
        var repository = new InMemoryReflectionRepository();
        var eventBus = new RecordingEventBus();
        var service = new ReflectionService(repository, eventBus, new FakeTimeProvider(BaseTime));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.SaveAsync(new DateOnly(2026, 4, 15), ReflectionKind.OneLine, invalidText));

        Assert.Empty(repository.Items);
        Assert.Empty(eventBus.Published);

        var saved = await service.SaveAsync(new DateOnly(2026, 4, 15), ReflectionKind.OneLine, "Valid");
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.EditAsync(saved.Id, invalidText));

        Assert.Equal("Valid", (await repository.GetByIdAsync(saved.Id))!.Text);
        Assert.Single(eventBus.Published);
    }

    [Fact]
    public async Task SaveAndEdit_EnforceMaxLengthAfterTrimming()
    {
        var repository = new InMemoryReflectionRepository();
        var eventBus = new RecordingEventBus();
        var service = new ReflectionService(repository, eventBus, new FakeTimeProvider(BaseTime));

        var tooLong = new string('x', ReflectionService.MaxTextLength + 1);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.SaveAsync(new DateOnly(2026, 4, 15), ReflectionKind.Free, tooLong));

        Assert.Empty(repository.Items);
        Assert.Empty(eventBus.Published);

        // Exactly 8000 characters with leading/trailing whitespace is allowed.
        var maxAllowed = new string('a', ReflectionService.MaxTextLength);
        var saved = await service.SaveAsync(
            new DateOnly(2026, 4, 15),
            ReflectionKind.Monthly,
            $"  {maxAllowed}  ");

        Assert.Equal(ReflectionService.MaxTextLength, saved.Text.Length);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.EditAsync(saved.Id, tooLong));

        Assert.Equal(maxAllowed, (await repository.GetByIdAsync(saved.Id))!.Text);
        Assert.Single(eventBus.Published);
    }

    private static void AssertPayloadContainsNoReflectionContent(ActivityEvent evt, params string?[] sensitiveTexts)
    {
        foreach (var text in sensitiveTexts)
        {
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            Assert.DoesNotContain(
                evt.Payload.Data.Values,
                value => value.Contains(text, StringComparison.OrdinalIgnoreCase));
        }
    }

    private sealed class InMemoryReflectionRepository : IReflectionRepository
    {
        public Dictionary<Guid, Reflection> Items { get; } = [];

        public Task AddAsync(Reflection reflection, CancellationToken ct = default)
        {
            Items[reflection.Id] = reflection;
            return Task.CompletedTask;
        }

        public Task UpdateAsync(Reflection reflection, CancellationToken ct = default)
        {
            if (Items.ContainsKey(reflection.Id))
            {
                Items[reflection.Id] = reflection;
            }

            return Task.CompletedTask;
        }

        public Task DeleteAsync(Guid id, CancellationToken ct = default)
        {
            Items.Remove(id);
            return Task.CompletedTask;
        }

        public Task<Reflection?> GetByIdAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult(Items.GetValueOrDefault(id));

        public Task<IReadOnlyList<Reflection>> GetRangeAsync(
            DateOnly from,
            DateOnly to,
            ReflectionKind? kind = null,
            CancellationToken ct = default)
        {
            IReadOnlyList<Reflection> result = Items.Values
                .Where(r => r.LocalDate >= from && r.LocalDate <= to && (!kind.HasValue || r.Kind == kind.Value))
                .OrderBy(r => r.LocalDate)
                .ThenBy(r => r.CreatedAt)
                .ToList();
            return Task.FromResult(result);
        }

        public Task<IReadOnlyList<Reflection>> SearchAsync(string text, int limit = 50, CancellationToken ct = default)
        {
            IReadOnlyList<Reflection> result = Items.Values
                .Where(r =>
                    (r.Prompt?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    r.Text.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                    (r.Draft?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false))
                .OrderByDescending(r => r.CreatedAt)
                .Take(limit)
                .ToList();
            return Task.FromResult(result);
        }
    }

    private sealed class RecordingEventBus : IEventBus
    {
        public List<ActivityEvent> Published { get; } = [];

        public Task PublishAsync(ActivityEvent activityEvent, CancellationToken cancellationToken = default)
        {
            Published.Add(activityEvent);
            return Task.CompletedTask;
        }

        public IDisposable Subscribe<THandler>() where THandler : IEventHandler => NullDisposable.Instance;

        private sealed class NullDisposable : IDisposable
        {
            public static NullDisposable Instance { get; } = new();

            public void Dispose()
            {
            }
        }
    }
}

public class ReflectionPersistenceTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-reflections-persist-{Guid.NewGuid():N}.db");
    private ServiceProvider _serviceProvider = null!;

    public async Task InitializeAsync()
    {
        _serviceProvider = BuildProvider();
        await _serviceProvider.MigrateZoeDatabaseAsync();
    }

    public async Task DisposeAsync()
    {
        await _serviceProvider.DisposeAsync();
        TestDatabase.Delete(_databasePath);
    }

    [Fact]
    public async Task Reflections_SurviveAcrossNewServiceProviderWithEventsPersisted()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 15, 21, 0, 0, TimeSpan.Zero));
        await _serviceProvider.DisposeAsync();
        _serviceProvider = BuildProvider(clock);

        var commitmentId = Guid.NewGuid();
        var secretAnswer = "Deep work went well after muting chat.";
        var editedAnswer = "Deep work went very well after muting chat.";
        Guid keptId;
        Guid deletedId;

        using (var scope = _serviceProvider.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IReflectionRepository>();
            var service = scope.ServiceProvider.GetRequiredService<IReflectionService>();

            Assert.IsType<SqliteReflectionRepository>(repo);
            Assert.IsType<ReflectionService>(service);

            var kept = await service.SaveAsync(
                new DateOnly(2026, 4, 15),
                ReflectionKind.Evening,
                secretAnswer,
                prompt: "How did your commitment go?",
                draft: "You stayed in the IDE most of the afternoon.",
                commitmentId: commitmentId);
            keptId = kept.Id;

            clock.Advance(TimeSpan.FromMinutes(5));
            await service.EditAsync(keptId, editedAnswer);

            clock.Advance(TimeSpan.FromMinutes(5));
            var toDelete = await service.SaveAsync(
                new DateOnly(2026, 4, 15),
                ReflectionKind.OneLine,
                "Quick note to remove");
            deletedId = toDelete.Id;

            clock.Advance(TimeSpan.FromMinutes(2));
            await service.DeleteAsync(deletedId);
        }

        // Rebuild a completely fresh service provider over the same SQLite database.
        await _serviceProvider.DisposeAsync();
        _serviceProvider = BuildProvider();

        using var reloadScope = _serviceProvider.CreateScope();
        var reloadedRepo = reloadScope.ServiceProvider.GetRequiredService<IReflectionRepository>();
        var eventStore = reloadScope.ServiceProvider.GetRequiredService<IEventStore>();

        var reloaded = await reloadedRepo.GetByIdAsync(keptId);
        Assert.NotNull(reloaded);
        Assert.Equal(new DateOnly(2026, 4, 15), reloaded.LocalDate);
        Assert.Equal(ReflectionKind.Evening, reloaded.Kind);
        Assert.Equal("How did your commitment go?", reloaded.Prompt);
        Assert.Equal(editedAnswer, reloaded.Text);
        Assert.Equal("You stayed in the IDE most of the afternoon.", reloaded.Draft);
        Assert.Equal(commitmentId, reloaded.CommitmentId);

        Assert.Null(await reloadedRepo.GetByIdAsync(deletedId));

        var reflectionEvents = await eventStore.GetByTypeAsync(EventType.UserReflection);
        Assert.Equal(4, reflectionEvents.Count);
        Assert.All(reflectionEvents, evt =>
        {
            Assert.DoesNotContain(evt.Payload.Data.Values, v => v.Contains(secretAnswer, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(evt.Payload.Data.Values, v => v.Contains(editedAnswer, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(evt.Payload.Data.Values, v => v.Contains("Quick note", StringComparison.OrdinalIgnoreCase));
        });
        Assert.Contains(reflectionEvents, evt =>
            evt.Payload.Get("reflectionId") == deletedId.ToString() &&
            evt.Payload.Get("deleted") == "true");
    }

    private ServiceProvider BuildProvider(TimeProvider? timeProvider = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:ZoeDatabase"] = $"Data Source={_databasePath}"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        if (timeProvider is not null)
        {
            services.AddSingleton(timeProvider);
        }

        services.AddZoeInfrastructure(configuration);
        return services.BuildServiceProvider();
    }
}
