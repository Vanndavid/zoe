using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Zoe.AI.DependencyInjection;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;
using Zoe.Infrastructure.DependencyInjection;

namespace Zoe.Tests;

/// <summary>
/// Runs the real pipeline (context → rules → decision → offline coach → delivery) against SQLite,
/// with only the prompt presenter faked.
/// </summary>
public class CoachingPipelineTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-pipeline-{Guid.NewGuid():N}.db");
    private readonly TimeZoneInfo _zone = LocalDayTests.CreateDstZone();
    private readonly DateOnly _today = new(2026, 6, 15);
    private readonly FakeTimeProvider _clock = new();
    private readonly FakePromptService _prompts = new();
    private ServiceProvider _serviceProvider = null!;

    public async Task InitializeAsync()
    {
        _clock.SetLocalTimeZone(_zone);
        _clock.SetUtcNow(LocalDay.At(_today, new TimeOnly(11, 0), _zone));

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
        services.AddZoeAi();
        services.AddSingleton<IPromptService>(_prompts);

        _serviceProvider = services.BuildServiceProvider();
        await _serviceProvider.MigrateZoeDatabaseAsync();

        await _serviceProvider.GetRequiredService<ISettingsRepository>().SaveAsync(new UserSettings
        {
            WorkDayStart = new TimeOnly(9, 0),
            WorkDayEnd = new TimeOnly(17, 0),
            InterventionCooldownMinutes = 15
        });
    }

    public async Task DisposeAsync()
    {
        await _serviceProvider.DisposeAsync();
        TestDatabase.Delete(_databasePath);
    }

    [Fact]
    public async Task DistractionWithoutOpenCommitment_DoesNotNudge()
    {
        var eventBus = _serviceProvider.GetRequiredService<IEventBus>();
        await eventBus.PublishAsync(ActivityEvent.Create(
            EventType.WindowChanged,
            "WindowMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["application"] = "chrome",
                ["windowTitle"] = "Reddit - procrastination"
            }),
            timestamp: _clock.GetUtcNow().AddMinutes(-15)));

        var intervention = await EvaluateInFreshScopeAsync();

        Assert.Null(intervention);
        Assert.Empty(_prompts.Shown);
    }

    [Fact]
    public async Task DistractionIsDeliveredOnceThenCoolsDown()
    {
        var commitment = await SeedTodayCommitmentAsync("Ship the login refactor");
        var eventBus = _serviceProvider.GetRequiredService<IEventBus>();
        await eventBus.PublishAsync(ActivityEvent.Create(
            EventType.WindowChanged,
            "WindowMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["application"] = "chrome",
                ["windowTitle"] = "Reddit - procrastination"
            }),
            timestamp: _clock.GetUtcNow().AddMinutes(-12)));

        var first = await EvaluateInFreshScopeAsync();
        var second = await EvaluateInFreshScopeAsync();

        Assert.NotNull(first);
        Assert.True(first.WasDelivered);
        Assert.Equal(commitment.Id, first.CommitmentId);
        Assert.Equal(
            "You said: \u201CShip the login refactor\u201D. The last 15 minutes went to chrome — Reddit - procrastination. Back to it?",
            first.Message);
        Assert.Null(second);

        var shownPrompt = Assert.Single(_prompts.Shown);
        Assert.Equal(NudgePrompts.Kind, shownPrompt.Kind);
        Assert.Equal(first.Id.ToString(), shownPrompt.ReferenceId);
        Assert.Equal(4, shownPrompt.Buttons.Count);

        using var scope = _serviceProvider.CreateScope();
        var recorded = await scope.ServiceProvider.GetRequiredService<IEventStore>()
            .GetByTypeAsync(EventType.InterventionTriggered);
        var recordedEvent = Assert.Single(recorded);
        Assert.Equal("true", recordedEvent.Payload.Get("delivered"));
        Assert.Equal(first.Id.ToString(), recordedEvent.Payload.Get("interventionId"));
        Assert.Equal(commitment.Id.ToString(), recordedEvent.Payload.Get("commitmentId"));
    }

    [Fact]
    public async Task SettingsChangesApplyImmediatelyOnNextEvaluation()
    {
        await SeedTodayCommitmentAsync("Finish database cleanup");
        var eventBus = _serviceProvider.GetRequiredService<IEventBus>();
        await eventBus.PublishAsync(ActivityEvent.Create(
            EventType.WindowChanged,
            "WindowMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["application"] = "chrome",
                ["windowTitle"] = "Reddit - procrastination"
            }),
            timestamp: _clock.GetUtcNow().AddMinutes(-12)));

        var settingsRepo = _serviceProvider.GetRequiredService<ISettingsRepository>();
        var current = (await settingsRepo.GetAsync())!;

        // Enable quiet hours covering the entire day; the very next evaluation must suppress.
        await settingsRepo.SaveAsync(UserSettingsEditor.Apply(
            current,
            new SettingsEdits
            {
                QuietHoursStart = TimeOnly.MinValue,
                QuietHoursEnd = TimeOnly.MaxValue
            }));

        var suppressed = await EvaluateInFreshScopeAsync();
        Assert.Null(suppressed);
        Assert.Empty(_prompts.Shown);

        // Clear quiet hours; the very next evaluation must now deliver without any restart.
        var afterQuiet = (await settingsRepo.GetAsync())!;
        await settingsRepo.SaveAsync(UserSettingsEditor.Apply(
            afterQuiet,
            new SettingsEdits { ClearQuietHours = true }));

        var delivered = await EvaluateInFreshScopeAsync();
        Assert.NotNull(delivered);
        Assert.True(delivered.WasDelivered);
        Assert.Single(_prompts.Shown);
    }

    [Fact]
    public async Task WorkInAlignedCategoryForAnotherGoal_DoesNotNudge()
    {
        var goalA = new Goal { Name = "Write documentation", Priority = 1 };
        var goalB = new Goal { Name = "Refactor parser", Priority = 2 };
        var goalRepo = _serviceProvider.GetRequiredService<IGoalRepository>();
        await goalRepo.AddAsync(goalA);
        await goalRepo.AddAsync(goalB);

        var ruleService = _serviceProvider.GetRequiredService<IActivityRuleService>();
        await ruleService.AddAsync("Code", null, ActivityCategory.Work, goalB.Id);
        await ruleService.WhenRelabelledAsync();

        await SeedTodayCommitmentAsync("Draft user guide", goalA.Id);

        var eventBus = _serviceProvider.GetRequiredService<IEventBus>();
        await eventBus.PublishAsync(ActivityEvent.Create(
            EventType.WindowChanged,
            "WindowMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["application"] = "Code",
                ["windowTitle"] = "Parser.cs"
            }),
            timestamp: _clock.GetUtcNow().AddMinutes(-15)));

        var intervention = await EvaluateInFreshScopeAsync();

        Assert.Null(intervention);
        Assert.Empty(_prompts.Shown);
    }

    private async Task<Commitment> SeedTodayCommitmentAsync(string text, Guid? goalId = null)
    {
        using var scope = _serviceProvider.CreateScope();
        var commitments = scope.ServiceProvider.GetRequiredService<ICommitmentService>();
        return await commitments.CreateAsync(
            text,
            _today,
            LocalDay.At(_today, new TimeOnly(17, 0), _zone),
            CommitmentSource.MorningCheckIn,
            goalId);
    }

    private async Task<Intervention?> EvaluateInFreshScopeAsync()
    {
        using var scope = _serviceProvider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IInterventionDeliveryService>()
            .EvaluateAndDeliverAsync();
    }
}
