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

public class CommitmentTests : IAsyncLifetime
{
    private static readonly DateOnly DefaultDate = new(2026, 3, 10);
    private static readonly DateTimeOffset BaseInstant = new(2026, 3, 10, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset DefaultDueAt = new(2026, 3, 10, 17, 0, 0, TimeSpan.Zero);

    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-commitments-{Guid.NewGuid():N}.db");
    private readonly FakeTimeProvider _clock = new(BaseInstant);
    private readonly CapturingEventBus _eventBus = new();
    private ServiceProvider _provider = null!;
    private ICommitmentRepository _repository = null!;
    private ICommitmentService _service = null!;

    public async Task InitializeAsync()
    {
        _provider = BuildProvider(_databasePath, _clock, _eventBus);
        await _provider.MigrateZoeDatabaseAsync();
        _repository = _provider.GetRequiredService<ICommitmentRepository>();
        _service = new CommitmentService(_repository, _eventBus, _clock);
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        TestDatabase.Delete(_databasePath);
    }

    [Fact]
    public async Task CreateAsync_TrimsFields_SetsVerificationBasedOnGoal_AndUsesInjectedClock()
    {
        var goalId = Guid.NewGuid();

        var withoutGoal = await _service.CreateAsync(
            "  Draft weekly summary  ",
            DefaultDate,
            DefaultDueAt,
            CommitmentSource.MorningCheckIn,
            ifThenPlan: "  If distracted, take a two-minute breath  ");

        Assert.Equal("Draft weekly summary", withoutGoal.Text);
        Assert.Equal(DefaultDate, withoutGoal.LocalDate);
        Assert.Equal(DefaultDueAt, withoutGoal.DueAt);
        Assert.Equal(CommitmentSource.MorningCheckIn, withoutGoal.Source);
        Assert.Null(withoutGoal.GoalId);
        Assert.Null(withoutGoal.TargetMinutes);
        Assert.Equal(VerificationMode.SelfReport, withoutGoal.Verification);
        Assert.Equal("If distracted, take a two-minute breath", withoutGoal.IfThenPlan);
        Assert.Equal(CommitmentStatus.Open, withoutGoal.Status);
        Assert.Equal(BaseInstant, withoutGoal.CreatedAt);
        Assert.Null(withoutGoal.OutcomeAt);
        Assert.Null(withoutGoal.OutcomeReason);
        Assert.Null(withoutGoal.RenegotiatedFromId);
        Assert.Null(withoutGoal.RenegotiatedToId);

        _clock.Advance(TimeSpan.FromMinutes(5));

        var withGoal = await _service.CreateAsync(
            "Complete API refactor",
            DefaultDate,
            DefaultDueAt,
            CommitmentSource.Manual,
            goalId: goalId,
            targetMinutes: 90);

        Assert.Equal(goalId, withGoal.GoalId);
        Assert.Equal(90, withGoal.TargetMinutes);
        Assert.Equal(VerificationMode.Both, withGoal.Verification);
        Assert.Equal(BaseInstant.AddMinutes(5), withGoal.CreatedAt);
    }

    [Fact]
    public async Task CreateAsync_ValidatesTextAndOptionalParameters()
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            _service.CreateAsync("", DefaultDate, DefaultDueAt, CommitmentSource.Manual));
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            _service.CreateAsync("   \t\r\n  ", DefaultDate, DefaultDueAt, CommitmentSource.Manual));
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            _service.CreateAsync(new string('a', 501), DefaultDate, DefaultDueAt, CommitmentSource.Manual));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            _service.CreateAsync("Valid text", DefaultDate, DefaultDueAt, CommitmentSource.Manual, targetMinutes: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            _service.CreateAsync("Valid text", DefaultDate, DefaultDueAt, CommitmentSource.Manual, targetMinutes: -15));
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            _service.CreateAsync("Valid text", DefaultDate, DefaultDueAt, CommitmentSource.Manual, ifThenPlan: new string('p', 1001)));

        var exactMax = await _service.CreateAsync(
            $"  {new string('a', 500)}  ",
            DefaultDate,
            DefaultDueAt,
            CommitmentSource.Manual,
            ifThenPlan: "   ");

        Assert.Equal(500, exactMax.Text.Length);
        Assert.Null(exactMax.IfThenPlan);
    }

    public static IEnumerable<object[]> TerminalOutcomes =>
        new[]
        {
            new object[] { CommitmentStatus.Kept },
            new object[] { CommitmentStatus.Partial },
            new object[] { CommitmentStatus.Missed },
            new object[] { CommitmentStatus.NoAnswer }
        };

    [Theory]
    [MemberData(nameof(TerminalOutcomes))]
    public async Task RecordOutcomeAsync_FromOpen_AllowsAllTerminalOutcomes(CommitmentStatus outcome)
    {
        var created = await _service.CreateAsync("Finish design notes", DefaultDate, DefaultDueAt, CommitmentSource.MorningCheckIn);
        _clock.Advance(TimeSpan.FromHours(8));

        var resolved = await _service.RecordOutcomeAsync(created.Id, outcome, "  Wrapped up right before dinner  ");

        Assert.Equal(outcome, resolved.Status);
        Assert.Equal(BaseInstant.AddHours(8), resolved.OutcomeAt);
        Assert.Equal("Wrapped up right before dinner", resolved.OutcomeReason);

        var stored = await _repository.GetByIdAsync(created.Id);
        Assert.NotNull(stored);
        Assert.Equal(outcome, stored.Status);
        Assert.Equal(BaseInstant.AddHours(8), stored.OutcomeAt);
        Assert.Equal("Wrapped up right before dinner", stored.OutcomeReason);
    }

    [Theory]
    [InlineData(CommitmentStatus.Open)]
    [InlineData(CommitmentStatus.Renegotiated)]
    public async Task RecordOutcomeAsync_FromOpen_ToDisallowedTarget_Throws(CommitmentStatus disallowedOutcome)
    {
        var created = await _service.CreateAsync("Finish design notes", DefaultDate, DefaultDueAt, CommitmentSource.MorningCheckIn);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.RecordOutcomeAsync(created.Id, disallowedOutcome));
    }

    public static IEnumerable<object[]> NonOpenToAnyOutcomeCases()
    {
        CommitmentStatus[] nonOpen =
        [
            CommitmentStatus.Kept,
            CommitmentStatus.Partial,
            CommitmentStatus.Missed,
            CommitmentStatus.Renegotiated,
            CommitmentStatus.NoAnswer
        ];

        foreach (var start in nonOpen)
        {
            foreach (var target in Enum.GetValues<CommitmentStatus>())
            {
                yield return [start, target];
            }
        }
    }

    [Theory]
    [MemberData(nameof(NonOpenToAnyOutcomeCases))]
    public async Task RecordOutcomeAsync_FromNonOpen_ToAnyTarget_Throws(CommitmentStatus startStatus, CommitmentStatus targetStatus)
    {
        var commitment = await CreateInStatusAsync(startStatus);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.RecordOutcomeAsync(commitment.Id, targetStatus));
    }

    public static IEnumerable<object[]> AllowedCorrectionPairs()
    {
        CommitmentStatus[] terminal =
        [
            CommitmentStatus.Kept,
            CommitmentStatus.Partial,
            CommitmentStatus.Missed,
            CommitmentStatus.NoAnswer
        ];

        foreach (var from in terminal)
        {
            foreach (var to in terminal)
            {
                yield return [from, to];
            }
        }
    }

    [Theory]
    [MemberData(nameof(AllowedCorrectionPairs))]
    public async Task CorrectOutcomeAsync_BetweenAnyTerminalOutcomes_Succeeds(CommitmentStatus fromStatus, CommitmentStatus toStatus)
    {
        var commitment = await CreateInStatusAsync(fromStatus);
        _clock.Advance(TimeSpan.FromMinutes(10));

        var corrected = await _service.CorrectOutcomeAsync(commitment.Id, toStatus, "  Mis-clicked button  ");

        Assert.Equal(toStatus, corrected.Status);
        Assert.Equal(_clock.GetUtcNow(), corrected.OutcomeAt);
        Assert.Equal("Mis-clicked button", corrected.OutcomeReason);
    }

    public static IEnumerable<object[]> DisallowedCorrectionPairs()
    {
        CommitmentStatus[] nonCorrectable = [CommitmentStatus.Open, CommitmentStatus.Renegotiated];
        CommitmentStatus[] terminal = [CommitmentStatus.Kept, CommitmentStatus.Partial, CommitmentStatus.Missed, CommitmentStatus.NoAnswer];

        foreach (var from in nonCorrectable)
        {
            foreach (var to in Enum.GetValues<CommitmentStatus>())
            {
                yield return [from, to];
            }
        }

        foreach (var from in terminal)
        {
            foreach (var to in nonCorrectable)
            {
                yield return [from, to];
            }
        }
    }

    [Theory]
    [MemberData(nameof(DisallowedCorrectionPairs))]
    public async Task CorrectOutcomeAsync_DisallowedPairs_Throws(CommitmentStatus fromStatus, CommitmentStatus toStatus)
    {
        var commitment = await CreateInStatusAsync(fromStatus);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.CorrectOutcomeAsync(commitment.Id, toStatus));
    }

    [Theory]
    [InlineData(CommitmentStatus.Kept)]
    [InlineData(CommitmentStatus.Partial)]
    [InlineData(CommitmentStatus.Missed)]
    [InlineData(CommitmentStatus.Renegotiated)]
    [InlineData(CommitmentStatus.NoAnswer)]
    public async Task RenegotiateAsync_FromNonOpen_Throws(CommitmentStatus startStatus)
    {
        var commitment = await CreateInStatusAsync(startStatus);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.RenegotiateAsync(commitment.Id, DefaultDate.AddDays(1), DefaultDueAt.AddDays(1)));
    }

    [Theory]
    [InlineData(CommitmentStatus.Kept)]
    [InlineData(CommitmentStatus.Partial)]
    [InlineData(CommitmentStatus.Missed)]
    [InlineData(CommitmentStatus.Renegotiated)]
    [InlineData(CommitmentStatus.NoAnswer)]
    public async Task UpdateDetailsAsync_FromNonOpen_Throws(CommitmentStatus startStatus)
    {
        var commitment = await CreateInStatusAsync(startStatus);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.UpdateDetailsAsync(commitment.Id, text: "Updated wording"));
    }

    [Fact]
    public async Task UpdateDetailsAsync_WhileOpen_UpdatesSpecifiedFieldsAndRecomputesVerification()
    {
        var goalA = Guid.NewGuid();
        var goalB = Guid.NewGuid();

        var created = await _service.CreateAsync(
            "Initial wording",
            DefaultDate,
            DefaultDueAt,
            CommitmentSource.Manual,
            goalId: null,
            targetMinutes: 30,
            ifThenPlan: "Initial plan");

        Assert.Equal(VerificationMode.SelfReport, created.Verification);

        var linked = await _service.UpdateDetailsAsync(
            created.Id,
            text: "  Refined wording  ",
            goalId: goalA,
            targetMinutes: 60);

        Assert.Equal("Refined wording", linked.Text);
        Assert.Equal(goalA, linked.GoalId);
        Assert.Equal(60, linked.TargetMinutes);
        Assert.Equal("Initial plan", linked.IfThenPlan);
        Assert.Equal(VerificationMode.Both, linked.Verification);

        var switchedGoal = await _service.UpdateDetailsAsync(
            created.Id,
            goalId: goalB,
            ifThenPlan: "  Updated plan  ");

        Assert.Equal("Refined wording", switchedGoal.Text);
        Assert.Equal(goalB, switchedGoal.GoalId);
        Assert.Equal(60, switchedGoal.TargetMinutes);
        Assert.Equal("Updated plan", switchedGoal.IfThenPlan);
        Assert.Equal(VerificationMode.Both, switchedGoal.Verification);

        var clearedGoal = await _service.UpdateDetailsAsync(created.Id, clearGoal: true);

        Assert.Null(clearedGoal.GoalId);
        Assert.Equal(VerificationMode.SelfReport, clearedGoal.Verification);
        Assert.Equal("Refined wording", clearedGoal.Text);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _service.UpdateDetailsAsync(created.Id, goalId: goalA, clearGoal: true));
    }

    [Fact]
    public async Task Operations_OnUnknownCommitment_ThrowInvalidOperationException()
    {
        var missingId = Guid.NewGuid();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.RecordOutcomeAsync(missingId, CommitmentStatus.Kept));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.RenegotiateAsync(missingId, DefaultDate.AddDays(1), DefaultDueAt.AddDays(1)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.CorrectOutcomeAsync(missingId, CommitmentStatus.Kept));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.UpdateDetailsAsync(missingId, text: "New text"));
    }

    [Fact]
    public async Task ReasonValidation_RejectsOver1000Characters()
    {
        var tooLong = new string('r', 1001);

        var c1 = await _service.CreateAsync("Task one", DefaultDate, DefaultDueAt, CommitmentSource.Manual);
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            _service.RecordOutcomeAsync(c1.Id, CommitmentStatus.Missed, tooLong));

        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            _service.RenegotiateAsync(c1.Id, DefaultDate.AddDays(1), DefaultDueAt.AddDays(1), reason: tooLong));

        await _service.RecordOutcomeAsync(c1.Id, CommitmentStatus.Missed, new string('r', 1000));
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            _service.CorrectOutcomeAsync(c1.Id, CommitmentStatus.Partial, tooLong));
    }

    [Fact]
    public async Task RenegotiationChainOfThree_LinksBothWays_CopiesMetadata_AndIsAtomic()
    {
        var goalId = Guid.NewGuid();
        var c0 = await _service.CreateAsync(
            "Write integration tests",
            DefaultDate,
            DefaultDueAt,
            CommitmentSource.MorningCheckIn,
            goalId: goalId,
            targetMinutes: 45,
            ifThenPlan: "If blocked, pair for 10 minutes");

        _clock.Advance(TimeSpan.FromHours(6));
        var c1 = await _service.RenegotiateAsync(
            c0.Id,
            DefaultDate.AddDays(1),
            DefaultDueAt.AddDays(1),
            newText: null,
            reason: "  Incident came up  ");

        _clock.Advance(TimeSpan.FromHours(24));
        var c2 = await _service.RenegotiateAsync(
            c1.Id,
            DefaultDate.AddDays(2),
            DefaultDueAt.AddDays(2),
            newText: "  Write core integration tests  ",
            reason: "Scoped down");

        _clock.Advance(TimeSpan.FromHours(24));
        var c3 = await _service.RenegotiateAsync(
            c2.Id,
            DefaultDate.AddDays(3),
            DefaultDueAt.AddDays(3),
            reason: "Moved to Thursday");

        var stored0 = await _repository.GetByIdAsync(c0.Id);
        var stored1 = await _repository.GetByIdAsync(c1.Id);
        var stored2 = await _repository.GetByIdAsync(c2.Id);
        var stored3 = await _repository.GetByIdAsync(c3.Id);

        Assert.NotNull(stored0);
        Assert.NotNull(stored1);
        Assert.NotNull(stored2);
        Assert.NotNull(stored3);

        // Forward and backward chain links
        Assert.Null(stored0.RenegotiatedFromId);
        Assert.Equal(stored1.Id, stored0.RenegotiatedToId);

        Assert.Equal(stored0.Id, stored1.RenegotiatedFromId);
        Assert.Equal(stored2.Id, stored1.RenegotiatedToId);

        Assert.Equal(stored1.Id, stored2.RenegotiatedFromId);
        Assert.Equal(stored3.Id, stored2.RenegotiatedToId);

        Assert.Equal(stored2.Id, stored3.RenegotiatedFromId);
        Assert.Null(stored3.RenegotiatedToId);

        // Statuses and reasons
        Assert.Equal(CommitmentStatus.Renegotiated, stored0.Status);
        Assert.Equal("Incident came up", stored0.OutcomeReason);
        Assert.Equal(BaseInstant.AddHours(6), stored0.OutcomeAt);

        Assert.Equal(CommitmentStatus.Renegotiated, stored1.Status);
        Assert.Equal("Scoped down", stored1.OutcomeReason);

        Assert.Equal(CommitmentStatus.Renegotiated, stored2.Status);
        Assert.Equal("Moved to Thursday", stored2.OutcomeReason);

        Assert.Equal(CommitmentStatus.Open, stored3.Status);
        Assert.Null(stored3.OutcomeAt);
        Assert.Null(stored3.OutcomeReason);

        // Copied fields across the chain
        Assert.Equal("Write integration tests", stored1.Text);
        Assert.Equal("Write core integration tests", stored2.Text);
        Assert.Equal("Write core integration tests", stored3.Text);

        foreach (var item in new[] { stored1, stored2, stored3 })
        {
            Assert.Equal(goalId, item.GoalId);
            Assert.Equal(45, item.TargetMinutes);
            Assert.Equal("If blocked, pair for 10 minutes", item.IfThenPlan);
            Assert.Equal(CommitmentSource.MorningCheckIn, item.Source);
            Assert.Equal(VerificationMode.Both, item.Verification);
        }

        // Verify transaction atomicity: if successor insert fails (duplicate PK), old row rolls back
        var conflictingUpdatedOld = new Commitment
        {
            Id = stored3.Id,
            Text = stored3.Text,
            LocalDate = stored3.LocalDate,
            DueAt = stored3.DueAt,
            Source = stored3.Source,
            GoalId = stored3.GoalId,
            TargetMinutes = stored3.TargetMinutes,
            Verification = stored3.Verification,
            IfThenPlan = stored3.IfThenPlan,
            Status = CommitmentStatus.Renegotiated,
            CreatedAt = stored3.CreatedAt,
            OutcomeAt = _clock.GetUtcNow(),
            OutcomeReason = "Should roll back",
            RenegotiatedFromId = stored3.RenegotiatedFromId,
            RenegotiatedToId = stored0.Id
        };
        var duplicateIdSuccessor = new Commitment
        {
            Id = stored0.Id, // already exists in DB -> PK violation
            Text = "Duplicate id",
            LocalDate = DefaultDate.AddDays(4),
            DueAt = DefaultDueAt.AddDays(4),
            Source = CommitmentSource.MorningCheckIn,
            CreatedAt = _clock.GetUtcNow(),
            RenegotiatedFromId = stored3.Id
        };

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            _repository.ReplaceAsync(conflictingUpdatedOld, duplicateIdSuccessor));

        var afterFailedReplace = await _repository.GetByIdAsync(stored3.Id);
        Assert.NotNull(afterFailedReplace);
        Assert.Equal(CommitmentStatus.Open, afterFailedReplace.Status);
        Assert.Null(afterFailedReplace.RenegotiatedToId);
        Assert.Null(afterFailedReplace.OutcomeReason);
    }

    [Fact]
    public async Task LifecycleOperations_PublishExpectedEvents_WithoutTextOrReasonInPayloads()
    {
        const string secretText = "Confidential commitment text 12345";
        const string secretPlan = "Confidential if-then plan 67890";
        const string secretMoveReason = "Private renegotiation reason XYZ";
        const string secretOutcomeReason = "Private outcome reason ABC";
        const string secretCorrectionReason = "Private correction reason DEF";

        var created = await _service.CreateAsync(
            secretText,
            DefaultDate,
            DefaultDueAt,
            CommitmentSource.EveningCheckIn,
            ifThenPlan: secretPlan);

        Assert.Single(_eventBus.Events);
        var createEvent = _eventBus.Events[0];
        Assert.Equal(EventType.CommitmentCreated, createEvent.Type);
        Assert.Equal(BaseInstant, createEvent.Timestamp);
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["commitmentId"] = created.Id.ToString(),
                ["localDate"] = "2026-03-10",
                ["source"] = nameof(CommitmentSource.EveningCheckIn)
            },
            createEvent.Payload.Data.ToDictionary(kv => kv.Key, kv => kv.Value));

        // UpdateDetails publishes no event
        await _service.UpdateDetailsAsync(created.Id, text: "Updated confidential text 99999");
        Assert.Single(_eventBus.Events);

        // Renegotiate publishes CommitmentResolved(Renegotiated) then CommitmentCreated
        _clock.Advance(TimeSpan.FromHours(1));
        var successor = await _service.RenegotiateAsync(
            created.Id,
            DefaultDate.AddDays(1),
            DefaultDueAt.AddDays(1),
            reason: secretMoveReason);

        Assert.Equal(3, _eventBus.Events.Count);
        var oldResolved = _eventBus.Events[1];
        Assert.Equal(EventType.CommitmentResolved, oldResolved.Type);
        Assert.Equal(BaseInstant.AddHours(1), oldResolved.Timestamp);
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["commitmentId"] = created.Id.ToString(),
                ["status"] = nameof(CommitmentStatus.Renegotiated)
            },
            oldResolved.Payload.Data.ToDictionary(kv => kv.Key, kv => kv.Value));

        var successorCreated = _eventBus.Events[2];
        Assert.Equal(EventType.CommitmentCreated, successorCreated.Type);
        Assert.Equal(BaseInstant.AddHours(1), successorCreated.Timestamp);
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["commitmentId"] = successor.Id.ToString(),
                ["localDate"] = "2026-03-11",
                ["source"] = nameof(CommitmentSource.EveningCheckIn)
            },
            successorCreated.Payload.Data.ToDictionary(kv => kv.Key, kv => kv.Value));

        // RecordOutcome publishes CommitmentResolved
        _clock.Advance(TimeSpan.FromHours(2));
        await _service.RecordOutcomeAsync(successor.Id, CommitmentStatus.Partial, secretOutcomeReason);

        Assert.Equal(4, _eventBus.Events.Count);
        var outcomeEvent = _eventBus.Events[3];
        Assert.Equal(EventType.CommitmentResolved, outcomeEvent.Type);
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["commitmentId"] = successor.Id.ToString(),
                ["status"] = nameof(CommitmentStatus.Partial)
            },
            outcomeEvent.Payload.Data.ToDictionary(kv => kv.Key, kv => kv.Value));

        // CorrectOutcome publishes CommitmentResolved
        _clock.Advance(TimeSpan.FromMinutes(15));
        await _service.CorrectOutcomeAsync(successor.Id, CommitmentStatus.Kept, secretCorrectionReason);

        Assert.Equal(5, _eventBus.Events.Count);
        var correctionEvent = _eventBus.Events[4];
        Assert.Equal(EventType.CommitmentResolved, correctionEvent.Type);
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["commitmentId"] = successor.Id.ToString(),
                ["status"] = nameof(CommitmentStatus.Kept)
            },
            correctionEvent.Payload.Data.ToDictionary(kv => kv.Key, kv => kv.Value));

        // Privacy check: none of the sensitive user text/reasons appear anywhere in any event payload
        string[] forbidden =
        [
            secretText,
            "Updated confidential text 99999",
            secretPlan,
            secretMoveReason,
            secretOutcomeReason,
            secretCorrectionReason
        ];

        foreach (var published in _eventBus.Events)
        {
            foreach (var pair in published.Payload.Data)
            {
                foreach (var secret in forbidden)
                {
                    Assert.DoesNotContain(secret, pair.Key, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain(secret, pair.Value, StringComparison.OrdinalIgnoreCase);
                }
            }
        }
    }

    [Fact]
    public async Task RepositoryQueries_GetOpenAsync_GetRangeAsync_AndGetForDateAsync_ReturnExpectedRows()
    {
        var day1 = new DateOnly(2026, 3, 10);
        var day2 = new DateOnly(2026, 3, 11);
        var day3 = new DateOnly(2026, 3, 12);
        var day4 = new DateOnly(2026, 3, 13);

        var openDay1 = await _service.CreateAsync("Day 1 open", day1, DefaultDueAt, CommitmentSource.MorningCheckIn);
        var keptDay1 = await _service.CreateAsync("Day 1 kept", day1, DefaultDueAt.AddHours(1), CommitmentSource.MorningCheckIn);
        await _service.RecordOutcomeAsync(keptDay1.Id, CommitmentStatus.Kept);

        var openDay2 = await _service.CreateAsync("Day 2 open", day2, DefaultDueAt.AddDays(1), CommitmentSource.Manual);
        var missedDay2 = await _service.CreateAsync("Day 2 missed", day2, DefaultDueAt.AddDays(1).AddHours(1), CommitmentSource.Manual);
        await _service.RecordOutcomeAsync(missedDay2.Id, CommitmentStatus.Missed);

        var openDay3 = await _service.CreateAsync("Day 3 open", day3, DefaultDueAt.AddDays(2), CommitmentSource.Chat);
        var movedDay3 = await _service.CreateAsync("Day 3 moved", day3, DefaultDueAt.AddDays(2).AddHours(1), CommitmentSource.Chat);
        var openDay4FromMove = await _service.RenegotiateAsync(movedDay3.Id, day4, DefaultDueAt.AddDays(3));

        // GetOpenAsync(null): all open rows
        var allOpen = await _repository.GetOpenAsync();
        Assert.Equal([openDay1.Id, openDay2.Id, openDay3.Id, openDay4FromMove.Id], allOpen.Select(c => c.Id));

        // GetOpenAsync(onOrBefore: day2): inclusive of day2, excludes day3 & day4 and excludes resolved rows
        var openThroughDay2 = await _repository.GetOpenAsync(onOrBefore: day2);
        Assert.Equal([openDay1.Id, openDay2.Id], openThroughDay2.Select(c => c.Id));

        // GetOpenAsync(onOrBefore: before day1): empty
        var openBeforeDay1 = await _repository.GetOpenAsync(onOrBefore: day1.AddDays(-1));
        Assert.Empty(openBeforeDay1);

        // GetRangeAsync(day2, day3): inclusive of both endpoints, includes all statuses
        var rangeDay2ToDay3 = await _repository.GetRangeAsync(day2, day3);
        Assert.Equal([openDay2.Id, missedDay2.Id, openDay3.Id, movedDay3.Id], rangeDay2ToDay3.Select(c => c.Id));

        // GetForDateAsync(day1): returns all commitments on day1
        var forDay1 = await _repository.GetForDateAsync(day1);
        Assert.Equal([openDay1.Id, keptDay1.Id], forDay1.Select(c => c.Id));
    }

    [Fact]
    public async Task Commitments_SurviveAcrossNewServiceProvider_ViaAddZoeInfrastructure()
    {
        var persistenceDbPath = Path.Combine(Path.GetTempPath(), $"zoe-commit-persist-{Guid.NewGuid():N}.db");
        var goalId = Guid.NewGuid();
        var clock = new FakeTimeProvider(BaseInstant);

        try
        {
            Guid originalId;
            Guid successorId;

            await using (var provider1 = BuildInfrastructureProvider(persistenceDbPath, clock))
            {
                await provider1.MigrateZoeDatabaseAsync();

                // Verify singleton repository and scoped service registrations
                var repo1 = provider1.GetRequiredService<ICommitmentRepository>();
                var repo2 = provider1.GetRequiredService<ICommitmentRepository>();
                Assert.Same(repo1, repo2);

                using var scope = provider1.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<ICommitmentService>();

                var created = await service.CreateAsync(
                    "Ship commitment feature",
                    DefaultDate,
                    DefaultDueAt,
                    CommitmentSource.MorningCheckIn,
                    goalId: goalId,
                    targetMinutes: 120,
                    ifThenPlan: "If interrupted, note the blocker and resume");
                originalId = created.Id;

                clock.Advance(TimeSpan.FromHours(3));
                var moved = await service.RenegotiateAsync(
                    originalId,
                    DefaultDate.AddDays(1),
                    DefaultDueAt.AddDays(1),
                    newText: "Ship commitment feature with full tests",
                    reason: "Extra edge cases found");
                successorId = moved.Id;

                clock.Advance(TimeSpan.FromHours(20));
                await service.RecordOutcomeAsync(successorId, CommitmentStatus.Kept, "All tests passing");
            }

            await using var provider2 = BuildInfrastructureProvider(persistenceDbPath, clock);
            var reloadedRepo = provider2.GetRequiredService<ICommitmentRepository>();

            var reloadedOld = await reloadedRepo.GetByIdAsync(originalId);
            var reloadedSuccessor = await reloadedRepo.GetByIdAsync(successorId);

            Assert.NotNull(reloadedOld);
            Assert.Equal("Ship commitment feature", reloadedOld.Text);
            Assert.Equal(DefaultDate, reloadedOld.LocalDate);
            Assert.Equal(DefaultDueAt, reloadedOld.DueAt);
            Assert.Equal(CommitmentSource.MorningCheckIn, reloadedOld.Source);
            Assert.Equal(goalId, reloadedOld.GoalId);
            Assert.Equal(120, reloadedOld.TargetMinutes);
            Assert.Equal(VerificationMode.Both, reloadedOld.Verification);
            Assert.Equal("If interrupted, note the blocker and resume", reloadedOld.IfThenPlan);
            Assert.Equal(CommitmentStatus.Renegotiated, reloadedOld.Status);
            Assert.Equal(BaseInstant, reloadedOld.CreatedAt);
            Assert.Equal(BaseInstant.AddHours(3), reloadedOld.OutcomeAt);
            Assert.Equal("Extra edge cases found", reloadedOld.OutcomeReason);
            Assert.Null(reloadedOld.RenegotiatedFromId);
            Assert.Equal(successorId, reloadedOld.RenegotiatedToId);

            Assert.NotNull(reloadedSuccessor);
            Assert.Equal("Ship commitment feature with full tests", reloadedSuccessor.Text);
            Assert.Equal(DefaultDate.AddDays(1), reloadedSuccessor.LocalDate);
            Assert.Equal(DefaultDueAt.AddDays(1), reloadedSuccessor.DueAt);
            Assert.Equal(CommitmentSource.MorningCheckIn, reloadedSuccessor.Source);
            Assert.Equal(goalId, reloadedSuccessor.GoalId);
            Assert.Equal(120, reloadedSuccessor.TargetMinutes);
            Assert.Equal(VerificationMode.Both, reloadedSuccessor.Verification);
            Assert.Equal("If interrupted, note the blocker and resume", reloadedSuccessor.IfThenPlan);
            Assert.Equal(CommitmentStatus.Kept, reloadedSuccessor.Status);
            Assert.Equal(BaseInstant.AddHours(3), reloadedSuccessor.CreatedAt);
            Assert.Equal(BaseInstant.AddHours(23), reloadedSuccessor.OutcomeAt);
            Assert.Equal("All tests passing", reloadedSuccessor.OutcomeReason);
            Assert.Equal(originalId, reloadedSuccessor.RenegotiatedFromId);
            Assert.Null(reloadedSuccessor.RenegotiatedToId);
        }
        finally
        {
            TestDatabase.Delete(persistenceDbPath);
        }
    }

    private async Task<Commitment> CreateInStatusAsync(CommitmentStatus status)
    {
        var created = await _service.CreateAsync(
            $"Commitment in {status}",
            DefaultDate,
            DefaultDueAt,
            CommitmentSource.Manual);

        return status switch
        {
            CommitmentStatus.Open => created,
            CommitmentStatus.Renegotiated => await RenegotiateAndReturnOldAsync(created.Id),
            _ => await _service.RecordOutcomeAsync(created.Id, status, $"Initial {status}")
        };
    }

    private async Task<Commitment> RenegotiateAndReturnOldAsync(Guid id)
    {
        await _service.RenegotiateAsync(id, DefaultDate.AddDays(1), DefaultDueAt.AddDays(1), reason: "Moved");
        return (await _repository.GetByIdAsync(id))!;
    }

    private static ServiceProvider BuildProvider(string databasePath, TimeProvider clock, IEventBus eventBus)
    {
        var services = new ServiceCollection();
        services.AddSingleton(clock);
        services.AddSingleton(eventBus);
        services.AddDbContextFactory<ZoeDbContext>(options => options.UseSqlite($"Data Source={databasePath}"));
        services.AddSingleton<ICommitmentRepository, SqliteCommitmentRepository>();
        return services.BuildServiceProvider();
    }

    private static ServiceProvider BuildInfrastructureProvider(string databasePath, TimeProvider clock)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:ZoeDatabase"] = $"Data Source={databasePath}"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(clock);
        services.AddZoeInfrastructure(configuration);
        return services.BuildServiceProvider();
    }

    private sealed class CapturingEventBus : IEventBus
    {
        public List<ActivityEvent> Events { get; } = [];

        public Task PublishAsync(ActivityEvent activityEvent, CancellationToken cancellationToken = default)
        {
            Events.Add(activityEvent);
            return Task.CompletedTask;
        }

        public IDisposable Subscribe<THandler>() where THandler : IEventHandler =>
            NoOpDisposable.Instance;

        private sealed class NoOpDisposable : IDisposable
        {
            public static readonly NoOpDisposable Instance = new();
            public void Dispose() { }
        }
    }
}
