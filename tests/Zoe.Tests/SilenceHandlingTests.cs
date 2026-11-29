using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Application.Services.CheckIns;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;
using Zoe.Infrastructure.DependencyInjection;
using Zoe.Infrastructure.Services;
using ActivityEvent = Zoe.Domain.Entities.ActivityEvent;

namespace Zoe.Tests;

public class SilenceHandlingTests : IAsyncLifetime
{
    private static readonly TimeZoneInfo DstZone = LocalDayTests.CreateDstZone();

    // 2026-06-15 is a Monday in DST (UTC-4).
    private static readonly DateOnly Monday = new(2026, 6, 15);
    private static readonly DateOnly Tuesday = new(2026, 6, 16);
    private static readonly DateOnly Wednesday = new(2026, 6, 17);
    private static readonly DateOnly Thursday = new(2026, 6, 18);
    private static readonly DateOnly Friday = new(2026, 6, 19);
    private static readonly DateOnly Saturday = new(2026, 6, 20);
    private static readonly DateOnly Sunday = new(2026, 6, 21);
    private static readonly DateOnly NextMonday = new(2026, 6, 22);

    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-silence-{Guid.NewGuid():N}.db");

    public async Task InitializeAsync()
    {
        var clock = CreateClock(Monday, new TimeOnly(8, 0));
        await using var provider = BuildProvider(clock);
        await provider.MigrateZoeDatabaseAsync();
        await provider.GetRequiredService<ISettingsRepository>().SaveAsync(new UserSettings
        {
            WeeklyReviewEnabled = false
        });
    }

    public Task DisposeAsync()
    {
        TestDatabase.Delete(_databasePath);
        return Task.CompletedTask;
    }

    // ---- AC 6: ICheckInDayService -------------------------------------------------------------

    [Fact]
    public async Task CheckInDayService_ReturnsExpectedStatusForEveryCaseAndRange()
    {
        var clock = CreateClock(Monday, new TimeOnly(9, 0));
        await using var provider = BuildProvider(clock);

        await using (var scope = provider.CreateAsyncScope())
        {
            var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();

            // Monday: morning prompt shown and deliberately skipped -> Answered.
            await eventStore.AppendAsync(PromptShownEvent("checkin.morning", "2026-06-15", At(Monday, 9, 0)));
            await eventStore.AppendAsync(PromptAnsweredEvent("checkin.morning", "2026-06-15", "skip", At(Monday, 9, 5)));

            // Tuesday: morning prompt shown, no answer -> Silent.
            await eventStore.AppendAsync(PromptShownEvent("checkin.morning", "2026-06-16", At(Tuesday, 9, 0)));

            // Wednesday: only a non-check-in prompt shown & answered -> NotShown.
            await eventStore.AppendAsync(PromptShownEvent("debug.test", "1", At(Wednesday, 10, 0)));
            await eventStore.AppendAsync(PromptAnsweredEvent("debug.test", "1", "yes", At(Wednesday, 10, 1)));

            // Thursday: evening prompt shown on Thursday, answered on Friday before end of D+1 -> Answered.
            var commitmentId = Guid.NewGuid().ToString();
            await eventStore.AppendAsync(PromptShownEvent("checkin.evening", commitmentId, At(Thursday, 18, 0)));
            await eventStore.AppendAsync(PromptAnsweredEvent("checkin.evening", commitmentId, "kept", At(Friday, 23, 59)));

            // Friday: evening.none shown on Friday, answered too late (Sunday 00:00 == start of D+2) -> Silent.
            await eventStore.AppendAsync(PromptShownEvent("checkin.evening.none", "2026-06-19", At(Friday, 18, 0)));
            await eventStore.AppendAsync(PromptAnsweredEvent("checkin.evening.none", "2026-06-19", "notnow", At(Sunday, 0, 0)));

            // Saturday: even with a prompt shown, it's not a check-in day under default Weekdays -> NotScheduled.
            await eventStore.AppendAsync(PromptShownEvent("checkin.morning", "2026-06-20", At(Saturday, 9, 0)));
        }

        await using var readScope = provider.CreateAsyncScope();
        var dayService = readScope.ServiceProvider.GetRequiredService<ICheckInDayService>();

        var range = await dayService.GetRangeAsync(Monday, Sunday);
        Assert.Equal(
            [
                (Monday, CheckInDayStatus.Answered),
                (Tuesday, CheckInDayStatus.Silent),
                (Wednesday, CheckInDayStatus.NotShown),
                (Thursday, CheckInDayStatus.Answered),
                (Friday, CheckInDayStatus.Silent),
                (Saturday, CheckInDayStatus.NotScheduled),
                (Sunday, CheckInDayStatus.NotScheduled)
            ],
            range);

        Assert.Equal(CheckInDayStatus.Answered, await dayService.GetStatusAsync(Monday));
        Assert.Equal(CheckInDayStatus.Silent, await dayService.GetStatusAsync(Tuesday));
        Assert.Equal(CheckInDayStatus.NotShown, await dayService.GetStatusAsync(Wednesday));
        Assert.Equal(CheckInDayStatus.NotScheduled, await dayService.GetStatusAsync(Saturday));
        Assert.Empty(await dayService.GetRangeAsync(Tuesday, Monday));
    }

    [Fact]
    public async Task CheckInDayService_CountsCommitmentCreatedAndResolvedAsAnsweredButNotNoAnswer()
    {
        var clock = CreateClock(Monday, new TimeOnly(10, 0));
        await using var provider = BuildProvider(clock);

        await using (var scope = provider.CreateAsyncScope())
        {
            var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();

            // Monday: manual CommitmentCreated with no prompt shown -> Answered.
            await eventStore.AppendAsync(ActivityEvent.Create(
                EventType.CommitmentCreated,
                "CommitmentService",
                EventPayload.FromDictionary(new Dictionary<string, string>
                {
                    ["commitmentId"] = Guid.NewGuid().ToString(),
                    ["localDate"] = "2026-06-15",
                    ["source"] = nameof(CommitmentSource.Manual)
                }),
                timestamp: At(Monday, 10, 0)));

            // Tuesday: CommitmentResolved (Kept) with no prompt shown -> Answered.
            await eventStore.AppendAsync(ActivityEvent.Create(
                EventType.CommitmentResolved,
                "CommitmentService",
                EventPayload.FromDictionary(new Dictionary<string, string>
                {
                    ["commitmentId"] = Guid.NewGuid().ToString(),
                    ["status"] = nameof(CommitmentStatus.Kept)
                }),
                timestamp: At(Tuesday, 15, 0)));

            // Wednesday: prompt shown and automatic NoAnswer resolution -> remains Silent.
            await eventStore.AppendAsync(PromptShownEvent("checkin.morning", "2026-06-17", At(Wednesday, 9, 0)));
            await eventStore.AppendAsync(ActivityEvent.Create(
                EventType.CommitmentResolved,
                "CommitmentService",
                EventPayload.FromDictionary(new Dictionary<string, string>
                {
                    ["commitmentId"] = Guid.NewGuid().ToString(),
                    ["status"] = nameof(CommitmentStatus.NoAnswer)
                }),
                timestamp: At(Wednesday, 9, 5)));
        }

        await using var readScope = provider.CreateAsyncScope();
        var dayService = readScope.ServiceProvider.GetRequiredService<ICheckInDayService>();

        Assert.Equal(CheckInDayStatus.Answered, await dayService.GetStatusAsync(Monday));
        Assert.Equal(CheckInDayStatus.Answered, await dayService.GetStatusAsync(Tuesday));
        Assert.Equal(CheckInDayStatus.Silent, await dayService.GetStatusAsync(Wednesday));
    }

    [Fact]
    public async Task CheckInDayService_RespectsDstDayBoundaries()
    {
        // Fall-back day: 2026-11-01 (25-hour day, ends 2026-11-02 00:00-05:00).
        // 2026-11-02 is a Monday; configure Everyday so Sunday 2026-11-01 is a check-in day too.
        var fallBackSunday = new DateOnly(2026, 11, 1);
        var fallBackMonday = new DateOnly(2026, 11, 2);
        var clock = CreateClock(fallBackSunday, new TimeOnly(9, 0));

        await using var provider = BuildProvider(clock);
        await provider.GetRequiredService<ISettingsRepository>().SaveAsync(new UserSettings
        {
            CheckInDays = CheckInDays.Everyday
        });

        await using (var scope = provider.CreateAsyncScope())
        {
            var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
            await eventStore.AppendAsync(PromptShownEvent(
                "checkin.morning",
                "2026-11-01",
                new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.FromHours(-5))));

            // Answered at 23:30-05:00 on D+1 (fallBackMonday) -> still before end of D+1.
            await eventStore.AppendAsync(PromptAnsweredEvent(
                "checkin.morning",
                "2026-11-01",
                "commit",
                new DateTimeOffset(2026, 11, 2, 23, 30, 0, TimeSpan.FromHours(-5))));
        }

        await using var readScope = provider.CreateAsyncScope();
        var dayService = readScope.ServiceProvider.GetRequiredService<ICheckInDayService>();
        Assert.Equal(CheckInDayStatus.Answered, await dayService.GetStatusAsync(fallBackSunday));
        Assert.Equal(CheckInDayStatus.NotShown, await dayService.GetStatusAsync(fallBackMonday));
    }

    // ---- AC 1: Asking again once after 2 hours within deadline --------------------------------

    [Fact]
    public async Task Reminder_AsksAgainOnceAfterTwoHoursAndNeverAThirdTime()
    {
        var clock = CreateClock(Monday, new TimeOnly(9, 0));
        var prompts = new EventPublishingPromptService(clock);
        await using var provider = BuildProvider(clock, prompts);
        var scheduler = CreateScheduler(provider, clock);
        var reminder = CreateReminder(provider, clock);

        // 09:00: initial morning check-in fires.
        await scheduler.RunOnceAsync();
        Assert.Single(prompts.Shown);

        // 10:59 (1h 59m later): too early -> no reminder.
        clock.Advance(TimeSpan.FromMinutes(119));
        await reminder.RunOnceAsync();
        Assert.Single(prompts.Shown);

        // 11:00 (2h 0m later, before 12:00 deadline): asked again once.
        clock.Advance(TimeSpan.FromMinutes(1));
        await reminder.RunOnceAsync();
        Assert.Equal(2, prompts.Shown.Count);
        Assert.All(prompts.Shown, prompt => Assert.Equal("checkin.morning", prompt.Kind));

        // 11:30 & 12:00: still before deadline, but already asked twice -> never a third time.
        clock.Advance(TimeSpan.FromMinutes(30));
        await reminder.RunOnceAsync();
        clock.Advance(TimeSpan.FromMinutes(30));
        await reminder.RunOnceAsync();
        Assert.Equal(2, prompts.Shown.Count);
    }

    [Fact]
    public async Task Reminder_DoesNotAskAgainAfterAnAnswer()
    {
        var clock = CreateClock(Monday, new TimeOnly(9, 0));
        var prompts = new EventPublishingPromptService(clock);
        await using var provider = BuildProvider(clock, prompts);
        var scheduler = CreateScheduler(provider, clock);
        var reminder = CreateReminder(provider, clock);
        var dispatcher = provider.GetRequiredService<IPromptDispatcher>();

        await scheduler.RunOnceAsync();
        Assert.Single(prompts.Shown);

        // User skips at 09:30 -> answered.
        clock.Advance(TimeSpan.FromMinutes(30));
        await dispatcher.DispatchAsync(new PromptResponse("checkin.morning", "2026-06-15", "skip", null, clock.GetUtcNow()));

        // At 11:05 (over 2 hours after PromptShown, before deadline): must not ask again.
        clock.SetUtcNow(At(Monday, 11, 5));
        await reminder.RunOnceAsync();
        Assert.Single(prompts.Shown);
    }

    [Fact]
    public async Task Reminder_DoesNotAskAgainAfterDeadline()
    {
        // Morning fires late at 10:30 (2 hours later is 12:30, which is past the 12:00 deadline).
        var clock = CreateClock(Monday, new TimeOnly(10, 30));
        var prompts = new EventPublishingPromptService(clock);
        await using var provider = BuildProvider(clock, prompts);
        var scheduler = CreateScheduler(provider, clock);
        var reminder = CreateReminder(provider, clock);

        await scheduler.RunOnceAsync();
        Assert.Single(prompts.Shown);

        // 12:30 is >= 2 hours later, but past 12:00 deadline -> must not ask again.
        clock.Advance(TimeSpan.FromHours(2));
        await reminder.RunOnceAsync();
        Assert.Single(prompts.Shown);
    }

    [Fact]
    public async Task Reminder_EveningCheckInIgnoresEarlierMorningFollowUpAndSkipsAnsweredCommitments()
    {
        var clock = CreateClock(Monday, new TimeOnly(9, 0));
        var prompts = new EventPublishingPromptService(clock);
        await using var provider = BuildProvider(clock, prompts);
        var scheduler = CreateScheduler(provider, clock);
        var reminder = CreateReminder(provider, clock);
        var dispatcher = provider.GetRequiredService<IPromptDispatcher>();

        // Create Monday's commitment and leave it open overnight.
        Commitment mondayCommitment;
        await using (var scope = provider.CreateAsyncScope())
        {
            var commitments = scope.ServiceProvider.GetRequiredService<ICommitmentService>();
            mondayCommitment = await commitments.CreateAsync(
                "Draft design",
                Monday,
                At(Monday, 18, 0),
                CommitmentSource.MorningCheckIn);
        }

        // Tuesday 09:00: morning fires (shows follow-up checkin.evening for Monday + checkin.morning).
        clock.SetUtcNow(At(Tuesday, 9, 0));
        await scheduler.RunOnceAsync();
        Assert.Equal(2, prompts.Shown.Count);

        // User answers Monday's follow-up at 09:05 and commits to two items for Tuesday.
        clock.Advance(TimeSpan.FromMinutes(5));
        await dispatcher.DispatchAsync(new PromptResponse(
            "checkin.evening",
            mondayCommitment.Id.ToString(),
            "kept",
            null,
            clock.GetUtcNow()));
        await dispatcher.DispatchAsync(new PromptResponse(
            "checkin.morning",
            "2026-06-16",
            "commit",
            "Write tests",
            clock.GetUtcNow()));

        Commitment secondTuesdayCommitment;
        await using (var scope = provider.CreateAsyncScope())
        {
            var commitments = scope.ServiceProvider.GetRequiredService<ICommitmentService>();
            secondTuesdayCommitment = await commitments.CreateAsync(
                "Review PR",
                Tuesday,
                At(Tuesday, 18, 0),
                CommitmentSource.Manual);
        }

        // Tuesday 18:00: evening check-in fires for both open Tuesday commitments.
        clock.SetUtcNow(At(Tuesday, 18, 0));
        await scheduler.RunOnceAsync();
        var eveningPrompts = prompts.Shown.Skip(2).ToList();
        Assert.Equal(2, eveningPrompts.Count);

        // Tuesday 18:05: morning follow-up from 09:00 must NOT cause an immediate evening reminder.
        clock.Advance(TimeSpan.FromMinutes(5));
        await reminder.RunOnceAsync();
        Assert.Equal(4, prompts.Shown.Count);

        // Answer only the first Tuesday commitment at 18:30.
        clock.SetUtcNow(At(Tuesday, 18, 30));
        await dispatcher.DispatchAsync(new PromptResponse(
            "checkin.evening",
            eveningPrompts[0].ReferenceId,
            "kept",
            null,
            clock.GetUtcNow()));

        // Tuesday 20:00 (2h after evening fired): reminds ONLY for the second unanswered commitment.
        clock.SetUtcNow(At(Tuesday, 20, 0));
        await reminder.RunOnceAsync();
        Assert.Equal(5, prompts.Shown.Count);
        Assert.Equal(secondTuesdayCommitment.Id.ToString(), prompts.Shown[4].ReferenceId);

        // Tuesday 22:00: second commitment was already asked twice -> no third ask.
        clock.SetUtcNow(At(Tuesday, 22, 0));
        await reminder.RunOnceAsync();
        Assert.Equal(5, prompts.Shown.Count);
    }

    [Fact]
    public async Task Reminder_StartAsync_DrivesPeriodicTimerWithFakeTimeProvider()
    {
        var clock = CreateClock(Monday, new TimeOnly(9, 0));
        var prompts = new EventPublishingPromptService(clock);
        await using var provider = BuildProvider(clock, prompts);
        var scheduler = CreateScheduler(provider, clock);
        var reminder = CreateReminder(provider, clock);

        await scheduler.RunOnceAsync();
        Assert.Single(prompts.Shown);

        // Move to 10:55, start the 5-minute periodic loop, then advance 5 minutes to 11:00.
        clock.SetUtcNow(At(Monday, 10, 55));
        await reminder.StartAsync(CancellationToken.None);
        try
        {
            await Task.Delay(50);
            Assert.Single(prompts.Shown);

            clock.Advance(TimeSpan.FromMinutes(5));

            var stopwatch = Stopwatch.StartNew();
            while (prompts.Shown.Count < 2 && stopwatch.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(20);
            }

            Assert.Equal(2, prompts.Shown.Count);
        }
        finally
        {
            await reminder.StopAsync(CancellationToken.None);
        }
    }

    // ---- AC 2: Next-morning follow-up ---------------------------------------------------------

    [Fact]
    public async Task Morning_FollowsUpOnYesterdaysOpenCommitmentBeforeUsualPrompt()
    {
        var clock = CreateClock(Monday, new TimeOnly(9, 0));
        var prompts = new EventPublishingPromptService(clock);
        await using var provider = BuildProvider(clock, prompts);

        Commitment yesterdaysCommitment;
        await using (var scope = provider.CreateAsyncScope())
        {
            var commitments = scope.ServiceProvider.GetRequiredService<ICommitmentService>();
            yesterdaysCommitment = await commitments.CreateAsync(
                "Finish the report",
                Monday,
                At(Monday, 18, 0),
                CommitmentSource.MorningCheckIn);
        }

        // Tuesday morning: follow-up comes before the usual morning prompt.
        clock.SetUtcNow(At(Tuesday, 9, 0));
        await using (var scope = provider.CreateAsyncScope())
        {
            var morning = scope.ServiceProvider.GetServices<ICheckInHandler>()
                .Single(h => h.Kind == CheckInKind.Morning);
            await morning.RunAsync(Tuesday);
        }

        Assert.Equal(2, prompts.Shown.Count);

        var followUp = prompts.Shown[0];
        Assert.Equal("checkin.evening", followUp.Kind);
        Assert.Equal(yesterdaysCommitment.Id.ToString(), followUp.ReferenceId);
        Assert.Equal(["Finish the report", "Yesterday's one thing — did it happen?"], followUp.BodyLines);
        Assert.Equal(
            [
                new PromptButton("kept", "Yes"),
                new PromptButton("partial", "Partly"),
                new PromptButton("missed", "No"),
                new PromptButton("moved", "Move it")
            ],
            followUp.Buttons);

        var morningPrompt = prompts.Shown[1];
        Assert.Equal("checkin.morning", morningPrompt.Kind);
        Assert.Equal("2026-06-16", morningPrompt.ReferenceId);

        // Answering the follow-up through the #14 response handler resolves Monday's commitment.
        var dispatcher = provider.GetRequiredService<IPromptDispatcher>();
        await dispatcher.DispatchAsync(new PromptResponse(
            followUp.Kind,
            followUp.ReferenceId,
            "kept",
            "Finished late last night",
            clock.GetUtcNow()));

        var resolved = await provider.GetRequiredService<ICommitmentRepository>().GetByIdAsync(yesterdaysCommitment.Id);
        Assert.Equal(CommitmentStatus.Kept, resolved!.Status);
        Assert.Equal("Finished late last night", resolved.OutcomeReason);
    }

    [Fact]
    public async Task Morning_FollowsUpOverWeekendUpToThreeDaysButNotOlderThanThreeDays()
    {
        var clock = CreateClock(Friday, new TimeOnly(9, 0));
        var prompts = new EventPublishingPromptService(clock);
        await using var provider = BuildProvider(clock, prompts);

        // Case 1: Weekdays schedule, Friday -> Monday is 3 calendar days -> DOES follow up.
        await using (var scope = provider.CreateAsyncScope())
        {
            var commitments = scope.ServiceProvider.GetRequiredService<ICommitmentService>();
            await commitments.CreateAsync(
                "Ship Friday build",
                Friday,
                At(Friday, 18, 0),
                CommitmentSource.MorningCheckIn);
        }

        clock.SetUtcNow(At(NextMonday, 9, 0));
        await using (var scope = provider.CreateAsyncScope())
        {
            var morning = scope.ServiceProvider.GetServices<ICheckInHandler>()
                .Single(h => h.Kind == CheckInKind.Morning);
            await morning.RunAsync(NextMonday);
        }

        Assert.Equal(2, prompts.Shown.Count);
        Assert.Equal("checkin.evening", prompts.Shown[0].Kind);
        Assert.Equal("checkin.morning", prompts.Shown[1].Kind);

        // Case 2: Monday + Friday schedule, Monday -> Friday is 4 calendar days (> 3) -> NO follow-up.
        prompts.Shown.Clear();
        await provider.GetRequiredService<ISettingsRepository>().SaveAsync(new UserSettings
        {
            CheckInDays = CheckInDays.Monday | CheckInDays.Friday
        });

        await using (var scope = provider.CreateAsyncScope())
        {
            var commitments = scope.ServiceProvider.GetRequiredService<ICommitmentService>();
            await commitments.CreateAsync(
                "Old Monday task",
                Monday,
                At(Monday, 18, 0),
                CommitmentSource.MorningCheckIn);
        }

        var nextFriday = new DateOnly(2026, 6, 26);
        clock.SetUtcNow(At(nextFriday, 9, 0));
        await using (var scope = provider.CreateAsyncScope())
        {
            var commitments = scope.ServiceProvider.GetRequiredService<ICommitmentService>();
            await commitments.CreateAsync(
                "Task from four days ago",
                NextMonday,
                At(NextMonday, 18, 0),
                CommitmentSource.MorningCheckIn);

            var morning = scope.ServiceProvider.GetServices<ICheckInHandler>()
                .Single(h => h.Kind == CheckInKind.Morning);
            await morning.RunAsync(nextFriday);
        }

        var onlyPrompt = Assert.Single(prompts.Shown);
        Assert.Equal("checkin.morning", onlyPrompt.Kind);
    }

    // ---- AC 3: Lowered ask after two silent days (not one) ------------------------------------

    [Fact]
    public async Task Morning_TwoSilentDaysTriggersOneLineOnlyWithNoFollowUp()
    {
        var clock = CreateClock(Monday, new TimeOnly(9, 0));
        var prompts = new EventPublishingPromptService(clock);
        await using var provider = BuildProvider(clock, prompts);

        // Monday & Tuesday are both Silent (prompts shown, no answers).
        // Also seed an Open commitment on Tuesday via repository directly (without CommitmentCreated on Tuesday)
        // to prove lowered ask suppresses follow-ups too.
        await using (var scope = provider.CreateAsyncScope())
        {
            var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
            await eventStore.AppendAsync(PromptShownEvent("checkin.morning", "2026-06-15", At(Monday, 9, 0)));
            await eventStore.AppendAsync(PromptShownEvent("checkin.morning", "2026-06-16", At(Tuesday, 9, 0)));

            var repo = scope.ServiceProvider.GetRequiredService<ICommitmentRepository>();
            await repo.AddAsync(new Commitment
            {
                Text = "Unanswered Tuesday item",
                LocalDate = Tuesday,
                DueAt = At(Tuesday, 18, 0),
                Source = CommitmentSource.EveningCheckIn,
                Status = CommitmentStatus.Open,
                CreatedAt = At(Monday, 18, 0)
            });
        }

        clock.SetUtcNow(At(Wednesday, 9, 0));
        await using (var scope = provider.CreateAsyncScope())
        {
            var morning = scope.ServiceProvider.GetServices<ICheckInHandler>()
                .Single(h => h.Kind == CheckInKind.Morning);
            await morning.RunAsync(Wednesday);
        }

        var prompt = Assert.Single(prompts.Shown);
        Assert.Equal("checkin.oneline", prompt.Kind);
        Assert.Equal("2026-06-17", prompt.ReferenceId);
        Assert.Equal("Just one line?", prompt.Title);
        Assert.Equal(["Just one line about yesterday?"], prompt.BodyLines);
        Assert.Equal([new PromptButton("send", "Send")], prompt.Buttons);
        Assert.NotNull(prompt.TextBoxPlaceholder);
    }

    [Fact]
    public async Task Morning_TwoSilentDaysAcrossWeekendTriggersOneLineOnMonday()
    {
        var clock = CreateClock(NextMonday, new TimeOnly(9, 0));
        var prompts = new EventPublishingPromptService(clock);
        await using var provider = BuildProvider(clock, prompts);

        // Thursday and Friday are the previous two check-in days before NextMonday.
        await using (var scope = provider.CreateAsyncScope())
        {
            var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
            await eventStore.AppendAsync(PromptShownEvent("checkin.morning", "2026-06-18", At(Thursday, 9, 0)));
            await eventStore.AppendAsync(PromptShownEvent("checkin.morning", "2026-06-19", At(Friday, 9, 0)));
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var morning = scope.ServiceProvider.GetServices<ICheckInHandler>()
                .Single(h => h.Kind == CheckInKind.Morning);
            await morning.RunAsync(NextMonday);
        }

        var prompt = Assert.Single(prompts.Shown);
        Assert.Equal("checkin.oneline", prompt.Kind);
        Assert.Equal("2026-06-22", prompt.ReferenceId);
    }

    [Fact]
    public async Task Morning_OneSilentDayDoesNotTriggerOneLineAsk()
    {
        var clock = CreateClock(Wednesday, new TimeOnly(9, 0));
        var prompts = new EventPublishingPromptService(clock);
        await using var provider = BuildProvider(clock, prompts);

        // Monday Answered (skipped), Tuesday Silent -> only 1 silent day.
        await using (var scope = provider.CreateAsyncScope())
        {
            var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
            await eventStore.AppendAsync(PromptShownEvent("checkin.morning", "2026-06-15", At(Monday, 9, 0)));
            await eventStore.AppendAsync(PromptAnsweredEvent("checkin.morning", "2026-06-15", "skip", At(Monday, 9, 10)));
            await eventStore.AppendAsync(PromptShownEvent("checkin.morning", "2026-06-16", At(Tuesday, 9, 0)));
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var morning = scope.ServiceProvider.GetServices<ICheckInHandler>()
                .Single(h => h.Kind == CheckInKind.Morning);
            await morning.RunAsync(Wednesday);
        }

        var prompt = Assert.Single(prompts.Shown);
        Assert.Equal("checkin.morning", prompt.Kind);
    }

    // ---- AC 4: OneLineResponseHandler ---------------------------------------------------------

    [Fact]
    public async Task OneLineAnswer_SavesOneLineReflectionForPreviousCheckInDayAndIgnoresDuplicates()
    {
        var clock = CreateClock(NextMonday, new TimeOnly(9, 5));
        await using var provider = BuildProvider(clock);
        var dispatcher = provider.GetRequiredService<IPromptDispatcher>();

        // Monday's one-line answer saves for Friday (the previous check-in day).
        await dispatcher.DispatchAsync(new PromptResponse(
            "checkin.oneline",
            "2026-06-22",
            "send",
            "  Quiet day, mostly caught up on email.  ",
            clock.GetUtcNow()));

        // Duplicate delivery and empty/wrong button deliveries change nothing.
        await dispatcher.DispatchAsync(new PromptResponse(
            "checkin.oneline",
            "2026-06-22",
            "send",
            "Quiet day, mostly caught up on email.",
            clock.GetUtcNow()));
        await dispatcher.DispatchAsync(new PromptResponse(
            "checkin.oneline",
            "2026-06-22",
            "send",
            "   ",
            clock.GetUtcNow()));
        await dispatcher.DispatchAsync(new PromptResponse(
            "checkin.oneline",
            "2026-06-22",
            null,
            "Body click",
            clock.GetUtcNow()));
        await dispatcher.DispatchAsync(new PromptResponse(
            "checkin.oneline",
            "not-a-date",
            "send",
            "Invalid date",
            clock.GetUtcNow()));

        var reflections = await provider.GetRequiredService<IReflectionRepository>()
            .GetRangeAsync(Monday, NextMonday);
        var saved = Assert.Single(reflections);
        Assert.Equal(Friday, saved.LocalDate);
        Assert.Equal(ReflectionKind.OneLine, saved.Kind);
        Assert.Equal("Quiet day, mostly caught up on email.", saved.Text);
        Assert.Equal("Just one line about yesterday?", saved.Prompt);
    }

    // ---- AC 5: Closing old commitments as NoAnswer after 3 days -------------------------------

    [Fact]
    public async Task Reminder_ClosesOpenCommitmentsAtLeastThreeDaysOldAsNoAnswerNeverMissed()
    {
        var clock = CreateClock(Thursday, new TimeOnly(8, 0));
        await using var provider = BuildProvider(clock);

        Commitment mondayOpen;
        Commitment tuesdayOpen;
        Commitment mondayKept;
        await using (var scope = provider.CreateAsyncScope())
        {
            var commitments = scope.ServiceProvider.GetRequiredService<ICommitmentService>();
            mondayOpen = await commitments.CreateAsync("Old open task", Monday, At(Monday, 18, 0), CommitmentSource.MorningCheckIn);
            tuesdayOpen = await commitments.CreateAsync("Two day old task", Tuesday, At(Tuesday, 18, 0), CommitmentSource.MorningCheckIn);
            mondayKept = await commitments.CreateAsync("Already kept", Monday, At(Monday, 18, 0), CommitmentSource.Manual);
            await commitments.RecordOutcomeAsync(mondayKept.Id, CommitmentStatus.Kept);
        }

        var reminder = CreateReminder(provider, clock);
        await reminder.RunOnceAsync();

        var repo = provider.GetRequiredService<ICommitmentRepository>();
        var mondayAfter = await repo.GetByIdAsync(mondayOpen.Id);
        var tuesdayAfter = await repo.GetByIdAsync(tuesdayOpen.Id);
        var keptAfter = await repo.GetByIdAsync(mondayKept.Id);

        Assert.Equal(CommitmentStatus.NoAnswer, mondayAfter!.Status);
        Assert.NotEqual(CommitmentStatus.Missed, mondayAfter.Status);
        Assert.Equal(CommitmentStatus.Open, tuesdayAfter!.Status);
        Assert.Equal(CommitmentStatus.Kept, keptAfter!.Status);

        // Advance to Friday (3 days after Tuesday): Tuesday's open commitment is now closed as NoAnswer.
        clock.SetUtcNow(At(Friday, 8, 0));
        await reminder.RunOnceAsync();

        tuesdayAfter = await repo.GetByIdAsync(tuesdayOpen.Id);
        Assert.Equal(CommitmentStatus.NoAnswer, tuesdayAfter!.Status);
    }

    [Fact]
    public async Task Reminder_ClosesOldCommitmentsEvenOnNonCheckInDays()
    {
        var clock = CreateClock(Saturday, new TimeOnly(10, 0));
        await using var provider = BuildProvider(clock);

        Commitment wednesdayOpen;
        await using (var scope = provider.CreateAsyncScope())
        {
            var commitments = scope.ServiceProvider.GetRequiredService<ICommitmentService>();
            wednesdayOpen = await commitments.CreateAsync(
                "Midweek task",
                Wednesday,
                At(Wednesday, 18, 0),
                CommitmentSource.MorningCheckIn);
        }

        var reminder = CreateReminder(provider, clock);
        await reminder.RunOnceAsync();

        var stored = await provider.GetRequiredService<ICommitmentRepository>().GetByIdAsync(wednesdayOpen.Id);
        Assert.Equal(CommitmentStatus.NoAnswer, stored!.Status);
    }

    // ---- DI wiring ----------------------------------------------------------------------------

    [Fact]
    public void AddZoeInfrastructureAndAddZoeCheckIns_RegisterServicesWithoutDuplicateOneLineHandler()
    {
        var clock = CreateClock(Monday, new TimeOnly(9, 0));
        using var provider = BuildProvider(clock);

        var hostedServices = provider.GetServices<IHostedService>().ToList();
        Assert.Contains(hostedServices, service => service is CheckInSchedulerService);
        Assert.Contains(hostedServices, service => service is CheckInReminderService);

        using var scope = provider.CreateScope();
        Assert.IsType<CheckInDayService>(scope.ServiceProvider.GetRequiredService<ICheckInDayService>());

        var oneLineHandlers = scope.ServiceProvider
            .GetServices<IPromptResponseHandler>()
            .Where(handler => handler.Kind == "checkin.oneline")
            .ToList();
        Assert.Single(oneLineHandlers);
    }

    // ---- Helpers ------------------------------------------------------------------------------

    private static DateTimeOffset At(DateOnly date, int hour, int minute) =>
        LocalDay.At(date, new TimeOnly(hour, minute), DstZone);

    private static FakeTimeProvider CreateClock(DateOnly date, TimeOnly time)
    {
        var clock = new FakeTimeProvider(LocalDay.At(date, time, DstZone));
        clock.SetLocalTimeZone(DstZone);
        return clock;
    }

    private ServiceProvider BuildProvider(TimeProvider clock, EventPublishingPromptService? promptService = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:ZoeDatabase"] = $"Data Source={_databasePath}"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(clock);
        services.AddZoeInfrastructure(config);
        services.AddZoeCheckIns();

        if (promptService is not null)
        {
            services.AddSingleton<IPromptService>(provider =>
            {
                promptService.Attach(provider.GetRequiredService<IEventBus>());
                return promptService;
            });
        }

        return services.BuildServiceProvider();
    }

    private static CheckInSchedulerService CreateScheduler(ServiceProvider provider, TimeProvider clock) =>
        new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            clock,
            NullLogger<CheckInSchedulerService>.Instance);

    private static CheckInReminderService CreateReminder(ServiceProvider provider, TimeProvider clock) =>
        new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            clock,
            NullLogger<CheckInReminderService>.Instance);

    private static ActivityEvent PromptShownEvent(string kind, string referenceId, DateTimeOffset timestamp) =>
        ActivityEvent.Create(
            EventType.PromptShown,
            "Test",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["kind"] = kind,
                ["referenceId"] = referenceId
            }),
            timestamp: timestamp);

    private static ActivityEvent PromptAnsweredEvent(
        string kind,
        string referenceId,
        string buttonId,
        DateTimeOffset timestamp) =>
        ActivityEvent.Create(
            EventType.PromptAnswered,
            "Test",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["kind"] = kind,
                ["referenceId"] = referenceId,
                ["buttonId"] = buttonId,
                ["hasText"] = "false"
            }),
            timestamp: timestamp);

    private sealed class EventPublishingPromptService : IPromptService
    {
        private readonly TimeProvider _clock;
        private IEventBus? _eventBus;

        public EventPublishingPromptService(TimeProvider clock) => _clock = clock;

        public List<PromptRequest> Shown { get; } = [];

        public void Attach(IEventBus eventBus) => _eventBus = eventBus;

        public async Task ShowAsync(PromptRequest request, CancellationToken ct = default)
        {
            Shown.Add(request);

            if (_eventBus is not null)
            {
                await _eventBus.PublishAsync(
                    ActivityEvent.Create(
                        EventType.PromptShown,
                        nameof(EventPublishingPromptService),
                        EventPayload.FromDictionary(new Dictionary<string, string>
                        {
                            ["kind"] = request.Kind,
                            ["referenceId"] = request.ReferenceId
                        }),
                        timestamp: _clock.GetUtcNow()),
                    ct);
            }
        }
    }
}
