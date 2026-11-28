using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Zoe.AI.DependencyInjection;
using Zoe.AI.Interfaces;
using Zoe.AI.Prompts;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;
using Zoe.Infrastructure.DependencyInjection;

namespace Zoe.Tests;

public class PromptBuilderV2Tests
{
    private static readonly Regex IsoDatePattern = new(@"\b\d{4}-\d{2}-\d{2}\b", RegexOptions.Compiled);
    private static readonly Regex ClockTimePattern = new(@"\b\d{1,2}:\d{2}\b", RegexOptions.Compiled);

    [Fact]
    public void BuildStablePrefix_IsByteIdenticalAcrossCallsAndInputOrderings_AndContainsNoDatesOrTimes()
    {
        var settings = new UserSettings
        {
            LifeProfile = "Building a desktop app in focused morning blocks.",
            CoachTone = CoachTone.Straight,
            WorkDayStart = new TimeOnly(8, 30),
            WorkDayEnd = new TimeOnly(17, 15),
            MorningCheckInTime = new TimeOnly(9, 0),
            EveningCheckInTime = new TimeOnly(18, 30),
            UpdatedAt = new DateTimeOffset(2026, 11, 28, 14, 45, 0, TimeSpan.Zero)
        };

        var goalA = new Goal
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Name = "Ship Zoe v1",
            Why = "So I have an honest mirror for how I spend my days",
            Horizon = GoalHorizon.Quarter,
            WeeklyHoursTarget = 12,
            Priority = 1,
            IsActive = true,
            CreatedAt = new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero)
        };

        var goalB = new Goal
        {
            Id = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            Name = "Study systems design",
            Why = "Sharpen architectural judgement",
            Horizon = GoalHorizon.Year,
            WeeklyHoursTarget = 5,
            Priority = 1,
            IsActive = true,
            CreatedAt = new DateTimeOffset(2026, 10, 5, 11, 30, 0, TimeSpan.Zero)
        };

        var goalC = new Goal
        {
            Id = Guid.Parse("33333333-3333-3333-3333-333333333333"),
            Name = "Read fiction",
            Why = "Unwind without screens",
            Horizon = GoalHorizon.Week,
            WeeklyHoursTarget = 3,
            Priority = 2,
            IsActive = true,
            CreatedAt = new DateTimeOffset(2026, 9, 15, 8, 0, 0, TimeSpan.Zero)
        };

        var inactiveGoal = new Goal
        {
            Id = Guid.Parse("44444444-4444-4444-4444-444444444444"),
            Name = "Archived goal",
            Why = "Should not appear",
            Priority = 1,
            IsActive = false,
            CreatedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
        };

        var first = PromptBuilder.BuildStablePrefix(settings, [goalA, goalB, goalC, inactiveGoal]);
        var second = PromptBuilder.BuildStablePrefix(settings, [goalC, inactiveGoal, goalB, goalA]);

        Assert.Equal(Encoding.UTF8.GetBytes(first), Encoding.UTF8.GetBytes(second));
        Assert.DoesNotContain("\r", first);
        Assert.DoesNotMatch(IsoDatePattern, first);
        Assert.DoesNotMatch(ClockTimePattern, first);

        // Priority then creation date ordering.
        var idxA = first.IndexOf("Ship Zoe v1", StringComparison.Ordinal);
        var idxB = first.IndexOf("Study systems design", StringComparison.Ordinal);
        var idxC = first.IndexOf("Read fiction", StringComparison.Ordinal);
        Assert.True(idxA >= 0 && idxB > idxA && idxC > idxB);
        Assert.DoesNotContain("Archived goal", first);

        // Voice rules are present.
        Assert.Contains("never shame", first, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("never miss twice", first, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("why", first, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Never invent data", first, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildStablePrefix_ChangingTone_ProducesDistinctInstructionsBlocks()
    {
        var goals = new[]
        {
            new Goal { Name = "Ship Zoe", Why = "Build a useful mentor", Priority = 1, IsActive = true }
        };

        var gentle = PromptBuilder.BuildStablePrefix(new UserSettings { CoachTone = CoachTone.Gentle }, goals);
        var straight = PromptBuilder.BuildStablePrefix(new UserSettings { CoachTone = CoachTone.Straight }, goals);
        var blunt = PromptBuilder.BuildStablePrefix(new UserSettings { CoachTone = CoachTone.Blunt }, goals);

        Assert.NotEqual(gentle, straight);
        Assert.NotEqual(straight, blunt);
        Assert.NotEqual(gentle, blunt);

        Assert.Contains("Tone (Gentle):", gentle);
        Assert.Contains("Tone (Straight):", straight);
        Assert.Contains("Tone (Blunt):", blunt);
    }

    [Fact]
    public void BuildDailyReflectionRequest_ContainsGoalWhyCommitmentOutcomeReasonAndHoursAgainstTarget()
    {
        var settings = new UserSettings { CoachTone = CoachTone.Straight, LifeProfile = "Focused builder" };
        var goal = new Goal
        {
            Name = "Write thesis",
            Why = "Finish my degree before autumn",
            Horizon = GoalHorizon.Quarter,
            WeeklyHoursTarget = 10,
            Priority = 1,
            IsActive = true
        };

        var commitment = new Commitment
        {
            Text = "Draft chapter two outline",
            LocalDate = new DateOnly(2026, 11, 24),
            DueAt = new DateTimeOffset(2026, 11, 24, 18, 0, 0, TimeSpan.Zero),
            Source = CommitmentSource.MorningCheckIn,
            Status = CommitmentStatus.Missed,
            OutcomeReason = "Got pulled into afternoon meetings"
        };

        var context = new CoachingContext(
            From: new DateOnly(2026, 11, 24),
            To: new DateOnly(2026, 11, 24),
            Goals:
            [
                new GoalSummary(
                    Name: goal.Name,
                    Why: goal.Why,
                    Horizon: goal.Horizon,
                    WeeklyHoursTarget: 10,
                    HoursThisWeek: 4.5)
            ],
            Categories:
            [
                new CategoryTotal(ActivityCategory.Work, TimeSpan.FromHours(2.5)),
                new CategoryTotal(ActivityCategory.Distraction, TimeSpan.FromMinutes(35))
            ],
            TopActivities:
            [
                ("Code — thesis.tex", TimeSpan.FromMinutes(150)),
                (PrivacyFilter.PrivatePlaceholder, TimeSpan.FromMinutes(15))
            ],
            Commitments: [commitment],
            LifeProfile: settings.LifeProfile);

        var request = PromptBuilder.BuildDailyReflectionRequest(settings, [goal], context);

        Assert.Equal(LlmJob.DailyReflection, request.Job);
        Assert.Equal(LlmEffort.Medium, request.Effort);
        Assert.Equal(PromptBuilder.BuildStablePrefix(settings, [goal]), request.StablePrefix);

        Assert.Contains("Finish my degree before autumn", request.Prompt);
        Assert.Contains("4.5h / 10h target", request.Prompt);
        Assert.Contains("Draft chapter two outline", request.Prompt);
        Assert.Contains("Missed", request.Prompt);
        Assert.Contains("MorningCheckIn", request.Prompt);
        Assert.Contains("Got pulled into afternoon meetings", request.Prompt);
        Assert.Contains("Code — thesis.tex: 150m", request.Prompt);
        Assert.Contains("[private]: 15m", request.Prompt);
    }

    [Fact]
    public void RequestBuilders_AssignExpectedJobsAndEfforts()
    {
        var settings = new UserSettings { CoachTone = CoachTone.Blunt };
        var goals = new[]
        {
            new Goal { Name = "Ship", Why = "Deliver value", Priority = 1, IsActive = true }
        };
        var coachingContext = new CoachingContext(
            From: new DateOnly(2026, 11, 23),
            To: new DateOnly(2026, 11, 29),
            Goals: [new GoalSummary("Ship", "Deliver value", GoalHorizon.Week, 15, 9.0)],
            Categories: [new CategoryTotal(ActivityCategory.Work, TimeSpan.FromHours(9))],
            TopActivities: [("Code — Program.cs", TimeSpan.FromMinutes(540))],
            Commitments: [],
            LifeProfile: string.Empty);

        var daily = PromptBuilder.BuildDailyReflectionRequest(settings, goals, coachingContext);
        var weekly = PromptBuilder.BuildWeeklyReviewRequest(settings, goals, coachingContext);
        var nudge = PromptBuilder.BuildNudgeRequest(
            settings,
            goals,
            new Intervention { Action = InterventionAction.Warn },
            new Context { FocusLevel = "Low", GoalAlignmentPercent = 30, RiskLevel = "High", EstimatedState = "Active" },
            new ActivitySpan
            {
                LocalDate = new DateOnly(2026, 11, 24),
                Start = new DateTimeOffset(2026, 11, 24, 14, 0, 0, TimeSpan.Zero),
                End = new DateTimeOffset(2026, 11, 24, 14, 25, 0, TimeSpan.Zero),
                Kind = SpanKind.Active,
                Application = "chrome",
                WindowTitle = "Reddit - front page",
                Category = nameof(ActivityCategory.Distraction)
            },
            coachingContext);

        Assert.Equal(LlmJob.DailyReflection, daily.Job);
        Assert.Equal(LlmEffort.Medium, daily.Effort);

        Assert.Equal(LlmJob.WeeklyReview, weekly.Job);
        Assert.Equal(LlmEffort.High, weekly.Effort);
        Assert.Contains("2026-11-23 to 2026-11-29", weekly.Prompt);

        Assert.Equal(LlmJob.Nudge, nudge.Job);
        Assert.Equal(LlmEffort.Low, nudge.Effort);
        Assert.Contains("chrome — Reddit - front page (25m, category: Distraction)", nudge.Prompt);
    }

    [Fact]
    public async Task CoachingContextBuilder_EndToEnd_AggregatesGoalsCommitmentsCategoriesAndMasksPrivateActivities()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"zoe-prompt-v2-{Guid.NewGuid():N}.db");
        try
        {
            var zone = LocalDayTests.CreateDstZone();
            var tuesday = new DateOnly(2026, 6, 16);
            var monday = LocalDay.WeekStart(tuesday);
            var clock = new FakeTimeProvider(LocalDay.At(tuesday, new TimeOnly(17, 0), zone));
            clock.SetLocalTimeZone(zone);

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:ZoeDatabase"] = $"Data Source={dbPath}"
                })
                .Build();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<TimeProvider>(clock);
            services.AddZoeInfrastructure(configuration);
            services.AddZoeAi();

            await using var provider = services.BuildServiceProvider();
            await provider.MigrateZoeDatabaseAsync();

            var goal = new Goal
            {
                Name = "Build Zoe",
                Why = "Stay accountable every day",
                Horizon = GoalHorizon.Quarter,
                WeeklyHoursTarget = 10,
                Priority = 1,
                IsActive = true,
                CreatedAt = clock.GetUtcNow().AddDays(-10)
            };

            await provider.GetRequiredService<IGoalRepository>().AddAsync(goal);
            await provider.GetRequiredService<ISettingsRepository>().SaveAsync(new UserSettings
            {
                LifeProfile = "Solo developer building tools",
                CoachTone = CoachTone.Blunt
            });

            var ruleService = provider.GetRequiredService<IActivityRuleService>();
            await ruleService.AddAsync("Code", null, ActivityCategory.Work, goal.Id);
            await ruleService.WhenRelabelledAsync();

            var session = Guid.NewGuid();
            using (var seedScope = provider.CreateScope())
            {
                var eventStore = seedScope.ServiceProvider.GetRequiredService<IEventStore>();

                // Monday: 2h in Code (counts toward HoursThisWeek, not Tuesday's Categories/TopActivities).
                await eventStore.AppendAsync(WindowEvent("Code", "App.cs", LocalDay.At(monday, new TimeOnly(9, 0), zone), session));
                await eventStore.AppendAsync(StopEvent(LocalDay.At(monday, new TimeOnly(11, 0), zone), session));

                // Tuesday: 1h in Code + 20m in 1Password (excluded) + 10m in Chrome Incognito (excluded).
                await eventStore.AppendAsync(WindowEvent("Code", "PromptBuilder.cs", LocalDay.At(tuesday, new TimeOnly(9, 0), zone), session));
                await eventStore.AppendAsync(WindowEvent("1Password", "Family Vault", LocalDay.At(tuesday, new TimeOnly(10, 0), zone), session));
                await eventStore.AppendAsync(WindowEvent("chrome", "Bank Login - Incognito", LocalDay.At(tuesday, new TimeOnly(10, 20), zone), session));
                await eventStore.AppendAsync(StopEvent(LocalDay.At(tuesday, new TimeOnly(10, 30), zone), session));

                var commitments = seedScope.ServiceProvider.GetRequiredService<ICommitmentService>();
                var created = await commitments.CreateAsync(
                    "Finish prompt builder",
                    tuesday,
                    LocalDay.At(tuesday, new TimeOnly(18, 0), zone),
                    CommitmentSource.MorningCheckIn,
                    goal.Id);
                await commitments.RecordOutcomeAsync(created.Id, CommitmentStatus.Kept, "Shipped before lunch");
            }

            using var scope = provider.CreateScope();
            var builder = scope.ServiceProvider.GetRequiredService<ICoachingContextBuilder>();

            var dayContext = await builder.ForDayAsync(tuesday);
            Assert.Equal(tuesday, dayContext.From);
            Assert.Equal(tuesday, dayContext.To);
            Assert.Equal("Solo developer building tools", dayContext.LifeProfile);

            var goalSummary = Assert.Single(dayContext.Goals);
            Assert.Equal("Build Zoe", goalSummary.Name);
            Assert.Equal("Stay accountable every day", goalSummary.Why);
            Assert.Equal(10, goalSummary.WeeklyHoursTarget);
            Assert.Equal(3.0, goalSummary.HoursThisWeek, precision: 2);

            // Excluded activities (1Password 20m + Incognito 10m) are aggregated under [private] (30m).
            Assert.Contains(dayContext.TopActivities, item => item.Activity == "Code — PromptBuilder.cs" && item.Time == TimeSpan.FromMinutes(60));
            Assert.Contains(dayContext.TopActivities, item => item.Activity == PrivacyFilter.PrivatePlaceholder && item.Time == TimeSpan.FromMinutes(30));
            Assert.DoesNotContain(dayContext.TopActivities, item => item.Activity.Contains("1Password", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(dayContext.TopActivities, item => item.Activity.Contains("Incognito", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(dayContext.TopActivities, item => item.Activity.Contains("Family Vault", StringComparison.OrdinalIgnoreCase));

            var storedCommitment = Assert.Single(dayContext.Commitments);
            Assert.Equal("Finish prompt builder", storedCommitment.Text);
            Assert.Equal(CommitmentStatus.Kept, storedCommitment.Status);
            Assert.Equal("Shipped before lunch", storedCommitment.OutcomeReason);

            // Render the daily prompt and verify no leaks and all facts present.
            var settings = (await provider.GetRequiredService<ISettingsRepository>().GetAsync())!;
            var goals = await provider.GetRequiredService<IGoalRepository>().GetAllAsync();
            var dailyRequest = PromptBuilder.BuildDailyReflectionRequest(settings, goals, dayContext);

            Assert.Contains("Stay accountable every day", dailyRequest.Prompt);
            Assert.Contains("3.0h / 10h target", dailyRequest.Prompt);
            Assert.Contains("Finish prompt builder", dailyRequest.Prompt);
            Assert.Contains("Shipped before lunch", dailyRequest.Prompt);
            Assert.Contains("[private]: 30m", dailyRequest.Prompt);
            Assert.DoesNotContain("1Password", dailyRequest.Prompt, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Family Vault", dailyRequest.Prompt, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Incognito", dailyRequest.Prompt, StringComparison.OrdinalIgnoreCase);

            // Weekly context covers Monday..Sunday and includes Monday's Code span as well.
            var weekContext = await builder.ForWeekAsync(monday);
            Assert.Equal(monday, weekContext.From);
            Assert.Equal(monday.AddDays(6), weekContext.To);
            Assert.Contains(weekContext.TopActivities, item => item.Activity == "Code — App.cs" && item.Time == TimeSpan.FromMinutes(120));
            Assert.Contains(weekContext.TopActivities, item => item.Activity == PrivacyFilter.PrivatePlaceholder && item.Time == TimeSpan.FromMinutes(30));
            Assert.Single(weekContext.Commitments);
        }
        finally
        {
            TestDatabase.Delete(dbPath);
        }
    }

    private static ActivityEvent WindowEvent(string app, string title, DateTimeOffset at, Guid session) =>
        ActivityEvent.Create(
            EventType.WindowChanged,
            "WindowMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["application"] = app,
                ["windowTitle"] = title
            }),
            sessionId: session,
            timestamp: at);

    private static ActivityEvent StopEvent(DateTimeOffset at, Guid session) =>
        ActivityEvent.Create(
            EventType.MonitoringStopped,
            "MonitoringService",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["sessionId"] = session.ToString()
            }),
            sessionId: session,
            timestamp: at);
}
