using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Infrastructure.DependencyInjection;

namespace Zoe.Tests;

public class GoalServiceTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 5, 10, 9, 0, 0, TimeSpan.Zero);

    private readonly InMemoryGoalRepository _repository = new();
    private readonly CapturingEventBus _eventBus = new();
    private readonly FakeTimeProvider _clock = new(FixedNow);
    private readonly GoalService _service;

    public GoalServiceTests()
    {
        _service = new GoalService(_repository, _eventBus, _clock);
    }

    [Fact]
    public async Task CreateAsync_ValidGoal_NormalizesSavesAndPublishesGoalUpdatedWithIdOnly()
    {
        var secretWhy = "Because finishing this project lets me mentor others.";
        var created = await _service.CreateAsync(new Goal
        {
            Name = "  Finish distributed systems course  ",
            Description = "  Core track  ",
            Why = $"  {secretWhy}  ",
            LifeArea = LifeArea.Learning,
            Horizon = GoalHorizon.Quarter,
            WeeklyHoursTarget = 6.5,
            Priority = 2
        });

        Assert.NotEqual(Guid.Empty, created.Id);
        Assert.Equal("Finish distributed systems course", created.Name);
        Assert.Equal("Core track", created.Description);
        Assert.Equal(secretWhy, created.Why);
        Assert.Equal(LifeArea.Learning, created.LifeArea);
        Assert.Equal(GoalHorizon.Quarter, created.Horizon);
        Assert.Equal(6.5, created.WeeklyHoursTarget);
        Assert.Equal(2, created.Priority);
        Assert.True(created.IsActive);
        Assert.Equal(FixedNow, created.CreatedAt);
        Assert.Null(created.CompletedAt);

        var stored = await _repository.GetByIdAsync(created.Id);
        Assert.NotNull(stored);
        Assert.Equal(created.Name, stored.Name);
        Assert.Equal(created.Why, stored.Why);

        var published = Assert.Single(_eventBus.Published);
        Assert.Equal(EventType.GoalUpdated, published.Type);
        Assert.Equal(FixedNow, published.Timestamp);
        Assert.Single(published.Payload.Data);
        Assert.Equal(created.Id.ToString(), published.Payload.Get("goalId"));
        Assert.DoesNotContain(published.Payload.Data.Values, v => v.Contains(created.Name, StringComparison.Ordinal));
        Assert.DoesNotContain(published.Payload.Data.Values, v => v.Contains(secretWhy, StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreateAsync_AcceptsBoundaryValues()
    {
        var maxName = new string('a', GoalService.MaxNameLength);
        var maxWhy = new string('b', GoalService.MaxWhyLength);

        var zeroHours = await _service.CreateAsync(new Goal
        {
            Name = $" {maxName} ",
            Why = $" {maxWhy} ",
            LifeArea = LifeArea.Work,
            Horizon = GoalHorizon.Week,
            WeeklyHoursTarget = 0,
            Priority = 1
        });

        var maxHours = await _service.CreateAsync(new Goal
        {
            Name = "A",
            Why = string.Empty,
            LifeArea = LifeArea.Other,
            Horizon = GoalHorizon.Someday,
            WeeklyHoursTarget = 80,
            Priority = 5
        });

        var nullHours = await _service.CreateAsync(new Goal
        {
            Name = "No target",
            WeeklyHoursTarget = null,
            Priority = 3
        });

        Assert.Equal(GoalService.MaxNameLength, zeroHours.Name.Length);
        Assert.Equal(GoalService.MaxWhyLength, zeroHours.Why.Length);
        Assert.Equal(0, zeroHours.WeeklyHoursTarget);
        Assert.Equal(80, maxHours.WeeklyHoursTarget);
        Assert.Null(nullHours.WeeklyHoursTarget);
        Assert.Equal(3, _eventBus.Published.Count);
    }

    [Fact]
    public async Task CreateAsync_NullGoal_ThrowsArgumentNullException()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => _service.CreateAsync(null!));
        Assert.Empty(await _repository.GetAllAsync());
        Assert.Empty(_eventBus.Published);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n")]
    public async Task CreateAsync_BlankName_ThrowsArgumentException(string invalidName)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _service.CreateAsync(new Goal { Name = invalidName }));
        Assert.Empty(await _repository.GetAllAsync());
        Assert.Empty(_eventBus.Published);
    }

    [Fact]
    public async Task CreateAsync_NameTooLong_ThrowsArgumentException()
    {
        var tooLong = new string('x', GoalService.MaxNameLength + 1);
        await Assert.ThrowsAsync<ArgumentException>(() => _service.CreateAsync(new Goal { Name = tooLong }));
        Assert.Empty(await _repository.GetAllAsync());
        Assert.Empty(_eventBus.Published);
    }

    [Fact]
    public async Task CreateAsync_WhyTooLong_ThrowsArgumentException()
    {
        var tooLongWhy = new string('y', GoalService.MaxWhyLength + 1);
        await Assert.ThrowsAsync<ArgumentException>(() => _service.CreateAsync(new Goal
        {
            Name = "Valid name",
            Why = tooLongWhy
        }));

        Assert.Empty(await _repository.GetAllAsync());
        Assert.Empty(_eventBus.Published);
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(-10)]
    [InlineData(80.1)]
    [InlineData(168)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public async Task CreateAsync_InvalidWeeklyHoursTarget_ThrowsArgumentOutOfRangeException(double invalidTarget)
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _service.CreateAsync(new Goal
        {
            Name = "Valid name",
            WeeklyHoursTarget = invalidTarget
        }));

        Assert.Empty(await _repository.GetAllAsync());
        Assert.Empty(_eventBus.Published);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(6)]
    [InlineData(99)]
    public async Task CreateAsync_InvalidPriority_ThrowsArgumentOutOfRangeException(int invalidPriority)
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _service.CreateAsync(new Goal
        {
            Name = "Valid name",
            Priority = invalidPriority
        }));

        Assert.Empty(await _repository.GetAllAsync());
        Assert.Empty(_eventBus.Published);
    }

    [Fact]
    public async Task CreateAsync_InvalidEnums_ThrowArgumentOutOfRangeException()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _service.CreateAsync(new Goal
        {
            Name = "Valid name",
            LifeArea = (LifeArea)999
        }));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _service.CreateAsync(new Goal
        {
            Name = "Valid name",
            Horizon = (GoalHorizon)999
        }));

        Assert.Empty(_eventBus.Published);
    }

    [Fact]
    public async Task UpdateAsync_ValidChanges_PersistsPreservesCreatedAtAndPublishesGoalUpdated()
    {
        var created = await _service.CreateAsync(new Goal
        {
            Name = "Run a half marathon",
            Why = "Build endurance",
            LifeArea = LifeArea.Health,
            Horizon = GoalHorizon.Year,
            WeeklyHoursTarget = 4,
            Priority = 2
        });

        _eventBus.Published.Clear();
        _clock.Advance(TimeSpan.FromDays(3));

        var updated = await _service.UpdateAsync(new Goal
        {
            Id = created.Id,
            Name = "  Run a marathon  ",
            Why = "  Prove I can stick with hard training  ",
            LifeArea = LifeArea.Personal,
            Horizon = GoalHorizon.Quarter,
            WeeklyHoursTarget = 8.5,
            Priority = 1,
            IsActive = true
        });

        Assert.Equal(created.Id, updated.Id);
        Assert.Equal("Run a marathon", updated.Name);
        Assert.Equal("Prove I can stick with hard training", updated.Why);
        Assert.Equal(LifeArea.Personal, updated.LifeArea);
        Assert.Equal(GoalHorizon.Quarter, updated.Horizon);
        Assert.Equal(8.5, updated.WeeklyHoursTarget);
        Assert.Equal(1, updated.Priority);
        Assert.Equal(FixedNow, updated.CreatedAt);

        var published = Assert.Single(_eventBus.Published);
        Assert.Equal(EventType.GoalUpdated, published.Type);
        Assert.Equal(FixedNow.AddDays(3), published.Timestamp);
        Assert.Single(published.Payload.Data);
        Assert.Equal(created.Id.ToString(), published.Payload.Get("goalId"));
    }

    [Fact]
    public async Task UpdateAsync_InvalidInputOrUnknownId_ThrowsAndDoesNotPublish()
    {
        var created = await _service.CreateAsync(new Goal { Name = "Existing" });
        _eventBus.Published.Clear();

        await Assert.ThrowsAsync<ArgumentException>(() => _service.UpdateAsync(new Goal
        {
            Id = created.Id,
            Name = "   "
        }));

        await Assert.ThrowsAsync<KeyNotFoundException>(() => _service.UpdateAsync(new Goal
        {
            Id = Guid.NewGuid(),
            Name = "Missing"
        }));

        Assert.Empty(_eventBus.Published);
    }

    [Fact]
    public async Task ArchiveAsync_DropsGoalFromActiveListAndPublishesGoalUpdated()
    {
        var goal = await _service.CreateAsync(new Goal { Name = "Pause side project", Why = "Too many irons" });
        _eventBus.Published.Clear();
        _clock.Advance(TimeSpan.FromHours(2));

        await _service.ArchiveAsync(goal.Id);

        var all = await _repository.GetAllAsync();
        var stored = Assert.Single(all);
        Assert.False(stored.IsActive);
        Assert.Null(stored.CompletedAt);
        Assert.Empty(all.Where(g => g.IsActive));

        var published = Assert.Single(_eventBus.Published);
        Assert.Equal(EventType.GoalUpdated, published.Type);
        Assert.Equal(FixedNow.AddHours(2), published.Timestamp);
        Assert.Single(published.Payload.Data);
        Assert.Equal(goal.Id.ToString(), published.Payload.Get("goalId"));
    }

    [Fact]
    public async Task CompleteAsync_SetsCompletedAtDropsFromActiveListAndPublishesGoalCompleted()
    {
        var goal = await _service.CreateAsync(new Goal { Name = "Ship v1", Why = "Real users give real feedback" });
        _eventBus.Published.Clear();
        _clock.Advance(TimeSpan.FromDays(5));

        await _service.CompleteAsync(goal.Id);

        var all = await _repository.GetAllAsync();
        var stored = Assert.Single(all);
        Assert.False(stored.IsActive);
        Assert.Equal(FixedNow.AddDays(5), stored.CompletedAt);
        Assert.Empty(all.Where(g => g.IsActive));

        var published = Assert.Single(_eventBus.Published);
        Assert.Equal(EventType.GoalCompleted, published.Type);
        Assert.Equal(FixedNow.AddDays(5), published.Timestamp);
        Assert.Single(published.Payload.Data);
        Assert.Equal(goal.Id.ToString(), published.Payload.Get("goalId"));
    }

    [Fact]
    public async Task ArchiveAndComplete_UnknownId_ThrowKeyNotFoundAndDoNotPublish()
    {
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _service.ArchiveAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _service.CompleteAsync(Guid.NewGuid()));
        Assert.Empty(_eventBus.Published);
    }

    [Fact]
    public async Task DeleteAsync_RemovesGoalWithoutPublishingEvent()
    {
        var goal = await _service.CreateAsync(new Goal { Name = "Temporary goal" });
        _eventBus.Published.Clear();

        await _service.DeleteAsync(goal.Id);

        Assert.Empty(await _repository.GetAllAsync());
        Assert.Empty(_eventBus.Published);
    }

    private sealed class InMemoryGoalRepository : IGoalRepository
    {
        private readonly Dictionary<Guid, Goal> _goals = [];

        public Task<IReadOnlyList<Goal>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Goal>>(_goals.Values.OrderBy(g => g.Priority).ThenBy(g => g.CreatedAt).ToList());

        public Task<Goal?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(_goals.TryGetValue(id, out var goal) ? goal : null);

        public Task AddAsync(Goal goal, CancellationToken cancellationToken = default)
        {
            _goals[goal.Id] = goal;
            return Task.CompletedTask;
        }

        public Task UpdateAsync(Goal goal, CancellationToken cancellationToken = default)
        {
            if (_goals.ContainsKey(goal.Id))
            {
                _goals[goal.Id] = goal;
            }

            return Task.CompletedTask;
        }

        public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
        {
            _goals.Remove(id);
            return Task.CompletedTask;
        }
    }
}

public class GoalPersistenceTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-goals-{Guid.NewGuid():N}.db");
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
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
    public async Task GoalLifecycle_SurvivesAcrossNewServiceProviderAndStoresEventsWithoutText()
    {
        Goal activeGoal;
        Goal archivedGoal;
        Goal completedGoal;
        Goal deletedGoal;

        using (var scope = _serviceProvider.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<IGoalService>();

            // Include zero-valued enum members (Work, Week) to verify they are persisted faithfully.
            activeGoal = await service.CreateAsync(new Goal
            {
                Name = "Write technical book",
                Why = "Organize years of experience into something clear",
                LifeArea = LifeArea.Work,
                Horizon = GoalHorizon.Week,
                WeeklyHoursTarget = 10.5,
                Priority = 1
            });

            activeGoal = await service.UpdateAsync(new Goal
            {
                Id = activeGoal.Id,
                Name = "Write systems book",
                Why = "Teach practical reliability habits",
                LifeArea = LifeArea.Work,
                Horizon = GoalHorizon.Week,
                WeeklyHoursTarget = 12,
                Priority = 2,
                IsActive = true
            });

            archivedGoal = await service.CreateAsync(new Goal
            {
                Name = "Learn pottery",
                Why = "Creative outlet",
                LifeArea = LifeArea.Personal,
                Horizon = GoalHorizon.Someday,
                WeeklyHoursTarget = null,
                Priority = 4
            });
            await service.ArchiveAsync(archivedGoal.Id);

            _clock.Advance(TimeSpan.FromHours(6));
            completedGoal = await service.CreateAsync(new Goal
            {
                Name = "Set up budget",
                Why = "Stop worrying about monthly expenses",
                LifeArea = LifeArea.Finance,
                Horizon = GoalHorizon.Quarter,
                WeeklyHoursTarget = 2,
                Priority = 3
            });
            await service.CompleteAsync(completedGoal.Id);

            deletedGoal = await service.CreateAsync(new Goal
            {
                Name = "Scratchpad goal",
                Why = "To be deleted",
                LifeArea = LifeArea.Other,
                Horizon = GoalHorizon.Year,
                Priority = 5
            });
            await service.DeleteAsync(deletedGoal.Id);
        }

        // Simulate app restart with a brand new DI container over the same SQLite file.
        await _serviceProvider.DisposeAsync();
        _serviceProvider = BuildProvider();

        using var reloadScope = _serviceProvider.CreateScope();
        var repository = reloadScope.ServiceProvider.GetRequiredService<IGoalRepository>();
        var eventStore = reloadScope.ServiceProvider.GetRequiredService<IEventStore>();

        var allGoals = await repository.GetAllAsync();
        Assert.Equal(3, allGoals.Count);
        Assert.DoesNotContain(allGoals, g => g.Id == deletedGoal.Id);

        var activeGoals = allGoals.Where(g => g.IsActive).ToList();
        var reloadedActive = Assert.Single(activeGoals);
        Assert.Equal(activeGoal.Id, reloadedActive.Id);
        Assert.Equal("Write systems book", reloadedActive.Name);
        Assert.Equal("Teach practical reliability habits", reloadedActive.Why);
        Assert.Equal(LifeArea.Work, reloadedActive.LifeArea);
        Assert.Equal(GoalHorizon.Week, reloadedActive.Horizon);
        Assert.Equal(12, reloadedActive.WeeklyHoursTarget);
        Assert.Equal(2, reloadedActive.Priority);
        Assert.Null(reloadedActive.CompletedAt);

        var reloadedArchived = Assert.Single(allGoals, g => g.Id == archivedGoal.Id);
        Assert.False(reloadedArchived.IsActive);
        Assert.Null(reloadedArchived.CompletedAt);
        Assert.Equal(LifeArea.Personal, reloadedArchived.LifeArea);
        Assert.Equal(GoalHorizon.Someday, reloadedArchived.Horizon);
        Assert.Null(reloadedArchived.WeeklyHoursTarget);

        var reloadedCompleted = Assert.Single(allGoals, g => g.Id == completedGoal.Id);
        Assert.False(reloadedCompleted.IsActive);
        Assert.Equal(_clock.GetUtcNow(), reloadedCompleted.CompletedAt);
        Assert.Equal(LifeArea.Finance, reloadedCompleted.LifeArea);
        Assert.Equal(GoalHorizon.Quarter, reloadedCompleted.Horizon);
        Assert.Equal(2, reloadedCompleted.WeeklyHoursTarget);

        var updatedEvents = await eventStore.GetByTypeAsync(EventType.GoalUpdated);
        var completedEvents = await eventStore.GetByTypeAsync(EventType.GoalCompleted);

        // 4 creates + 1 update + 1 archive = 6 GoalUpdated events.
        Assert.Equal(6, updatedEvents.Count);
        Assert.All(updatedEvents, e =>
        {
            Assert.Single(e.Payload.Data);
            Assert.NotNull(e.Payload.Get("goalId"));
            Assert.DoesNotContain(e.Payload.Data.Values, v => v.Contains("Teach practical", StringComparison.Ordinal));
        });

        var completedEvent = Assert.Single(completedEvents);
        Assert.Single(completedEvent.Payload.Data);
        Assert.Equal(completedGoal.Id.ToString(), completedEvent.Payload.Get("goalId"));
    }

    private ServiceProvider BuildProvider()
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
        return services.BuildServiceProvider();
    }
}
