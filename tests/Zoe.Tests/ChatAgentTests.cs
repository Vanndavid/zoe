using System.Text.Json;
using Anthropic.Models.Beta.Messages;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Zoe.AI.DependencyInjection;
using Zoe.AI.Interfaces;
using Zoe.AI.Services;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Infrastructure.DependencyInjection;

namespace Zoe.Tests;

public class ChatAgentTests : IAsyncLifetime
{
    private static readonly TimeZoneInfo DstZone = LocalDayTests.CreateDstZone();
    private static readonly DateOnly Monday = new(2026, 6, 15);
    private static readonly DateOnly Tuesday = new(2026, 6, 16);

    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-chat-{Guid.NewGuid():N}.db");

    public async Task InitializeAsync()
    {
        var clock = CreateClock(Tuesday, new TimeOnly(15, 0));
        await using var provider = BuildProvider(clock);
        await provider.MigrateZoeDatabaseAsync();
    }

    public Task DisposeAsync()
    {
        TestDatabase.Delete(_databasePath);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ReadOnlyTools_ReturnExpectedJsonWithPrivacyAndSpanCapApplied()
    {
        var clock = CreateClock(Tuesday, new TimeOnly(15, 0));
        await using var provider = BuildProvider(clock);

        var goalRepo = provider.GetRequiredService<IGoalRepository>();
        var workGoal = new Goal
        {
            Name = "Ship Zoe",
            Why = "Email alice@example.com for design review",
            LifeArea = LifeArea.Work,
            Horizon = GoalHorizon.Quarter,
            WeeklyHoursTarget = 10,
            IsActive = true
        };
        await goalRepo.AddAsync(workGoal);

        // Seed 205 spans on Monday including an excluded password manager span (1Password).
        var spanRepo = provider.GetRequiredService<ISpanRepository>();
        var mondaySpans = new List<ActivitySpan>
        {
            new()
            {
                LocalDate = Monday,
                Start = At(Monday, 9, 0),
                End = At(Monday, 11, 0),
                Kind = SpanKind.Active,
                Application = "devenv",
                WindowTitle = "Zoe.sln",
                Category = nameof(ActivityCategory.Work),
                GoalId = workGoal.Id
            },
            new()
            {
                LocalDate = Monday,
                Start = At(Monday, 11, 0),
                End = At(Monday, 11, 30),
                Kind = SpanKind.Active,
                Application = "1password",
                WindowTitle = "Bank Vault 4111-1111-1111-1111",
                Category = nameof(ActivityCategory.Work),
                GoalId = workGoal.Id
            }
        };

        for (var i = 0; i < 203; i++)
        {
            var start = At(Monday, 12, 0).AddMinutes(i);
            mondaySpans.Add(new ActivitySpan
            {
                LocalDate = Monday,
                Start = start,
                End = start.AddSeconds(45),
                Kind = SpanKind.Active,
                Application = "code",
                WindowTitle = $"file-{i}.cs",
                Category = nameof(ActivityCategory.Work)
            });
        }
        await spanRepo.ReplaceDayAsync(Monday, mondaySpans);

        var commitmentRepo = provider.GetRequiredService<ICommitmentRepository>();
        await commitmentRepo.AddAsync(new Commitment
        {
            Text = "Finish Tuesday spec",
            LocalDate = Tuesday,
            DueAt = At(Tuesday, 18, 0),
            Source = CommitmentSource.MorningCheckIn,
            Status = CommitmentStatus.Missed,
            GoalId = workGoal.Id,
            OutcomeReason = "Tuesday meetings ran long",
            CreatedAt = At(Tuesday, 9, 0)
        });

        var reflectionRepo = provider.GetRequiredService<IReflectionRepository>();
        await reflectionRepo.AddAsync(new Reflection
        {
            LocalDate = Tuesday,
            Kind = ReflectionKind.Evening,
            Prompt = "What got in the way?",
            Text = "Tuesdays fall apart because of back-to-back calls. Ping bob@secret.org.",
            CreatedAt = At(Tuesday, 20, 0),
            UpdatedAt = At(Tuesday, 20, 0)
        });

        var memoryRepo = provider.GetRequiredService<IMemoryRepository>();
        await memoryRepo.AddAsync(new Memory
        {
            Category = "pattern",
            Statement = "Tuesday afternoons tend to slip after meetings",
            Evidence = ["2026-06-16 reflection"],
            Confidence = 0.85,
            CreatedAt = At(Tuesday, 21, 0),
            LastConfirmedAt = At(Tuesday, 21, 0)
        });

        await using var scope = provider.CreateAsyncScope();
        var toolBox = scope.ServiceProvider.GetRequiredService<ChatToolBox>();
        var proposals = new List<ChatProposal>();

        // 1. get_goals (email scrubbed by outbound redactor)
        var goalsJson = await toolBox.ExecuteAsync(ChatToolBox.GetGoalsTool, EmptyInput(), proposals);
        Assert.Contains("Ship Zoe", goalsJson);
        Assert.DoesNotContain("alice@example.com", goalsJson);

        // 2. get_time_by_goal (excludes 1password span -> 2h, not 2.5h)
        var timeJson = await toolBox.ExecuteAsync(
            ChatToolBox.GetTimeByGoalTool,
            Input(new { from = "2026-06-15", to = "2026-06-16" }),
            proposals);
        using (var doc = JsonDocument.Parse(timeJson))
        {
            var goalNode = doc.RootElement.GetProperty("goals")[0];
            Assert.Equal("Ship Zoe", goalNode.GetProperty("goalName").GetString());
            Assert.Equal(2.0, goalNode.GetProperty("hours").GetDouble(), precision: 2);
        }

        // 3. get_spans (capped at 200, privacy-filtered so Bank Vault / 1password title never leaks)
        var spansJson = await toolBox.ExecuteAsync(
            ChatToolBox.GetSpansTool,
            Input(new { date = "2026-06-15" }),
            proposals);
        Assert.DoesNotContain("Bank Vault", spansJson);
        Assert.DoesNotContain("4111-1111-1111-1111", spansJson);
        using (var doc = JsonDocument.Parse(spansJson))
        {
            Assert.Equal(205, doc.RootElement.GetProperty("totalSpans").GetInt32());
            Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
            Assert.Equal(200, doc.RootElement.GetProperty("spans").GetArrayLength());
        }

        // 4. get_commitments
        var commitmentsJson = await toolBox.ExecuteAsync(
            ChatToolBox.GetCommitmentsTool,
            Input(new { from = "2026-06-15", to = "2026-06-16" }),
            proposals);
        Assert.Contains("Finish Tuesday spec", commitmentsJson);
        Assert.Contains("Tuesday meetings ran long", commitmentsJson);

        // 5. get_reflections (email scrubbed)
        var reflectionsJson = await toolBox.ExecuteAsync(
            ChatToolBox.GetReflectionsTool,
            Input(new { from = "2026-06-15", to = "2026-06-16" }),
            proposals);
        Assert.Contains("Tuesdays fall apart", reflectionsJson);
        Assert.DoesNotContain("bob@secret.org", reflectionsJson);

        // 6. search_journal
        var searchJson = await toolBox.ExecuteAsync(
            ChatToolBox.SearchJournalTool,
            Input(new { text = "Tuesday" }),
            proposals);
        Assert.Contains("2026-06-16", searchJson);
        Assert.Contains("Tuesdays fall apart", searchJson);
        Assert.DoesNotContain("bob@secret.org", searchJson);

        // 7. get_memories
        var memoriesJson = await toolBox.ExecuteAsync(ChatToolBox.GetMemoriesTool, EmptyInput(), proposals);
        Assert.Contains("Tuesday afternoons tend to slip", memoriesJson);

        Assert.Empty(proposals);
    }

    [Fact]
    public async Task ProposalTools_NeverChangeDataWithoutConfirmation_AndApplyUpdatesAfterConfirmation()
    {
        var clock = CreateClock(Tuesday, new TimeOnly(15, 0));
        await using var provider = BuildProvider(clock);

        var goalRepo = provider.GetRequiredService<IGoalRepository>();
        var goal = new Goal
        {
            Name = "Write book",
            Why = "Original why",
            WeeklyHoursTarget = 10,
            Horizon = GoalHorizon.Quarter,
            IsActive = true
        };
        await goalRepo.AddAsync(goal);

        var commitmentRepo = provider.GetRequiredService<ICommitmentRepository>();
        var existingCommitment = new Commitment
        {
            Text = "Draft chapter 1",
            LocalDate = Tuesday,
            DueAt = At(Tuesday, 18, 0),
            Source = CommitmentSource.MorningCheckIn,
            Status = CommitmentStatus.Open,
            CreatedAt = At(Tuesday, 9, 0)
        };
        await commitmentRepo.AddAsync(existingCommitment);

        await using var scope = provider.CreateAsyncScope();
        var toolBox = scope.ServiceProvider.GetRequiredService<ChatToolBox>();
        var applier = scope.ServiceProvider.GetRequiredService<ChatProposalApplier>();
        var proposals = new List<ChatProposal>();

        // 1. propose_goal_update
        var goalResult = await toolBox.ExecuteAsync(
            ChatToolBox.ProposeGoalUpdateTool,
            Input(new
            {
                goalId = goal.Id.ToString(),
                why = "Share hard-won lessons",
                weeklyHoursTarget = 5.0,
                horizon = "Year",
                archive = (bool?)null
            }),
            proposals);
        Assert.Equal(ChatToolBox.ProposalPendingMessage, goalResult);

        // 2. propose_commitment
        var commitResult = await toolBox.ExecuteAsync(
            ChatToolBox.ProposeCommitmentTool,
            Input(new
            {
                text = "Outline chapter 2",
                date = "2026-06-17",
                goalName = "Write book"
            }),
            proposals);
        Assert.Equal(ChatToolBox.ProposalPendingMessage, commitResult);

        // 3. propose_renegotiation
        var moveResult = await toolBox.ExecuteAsync(
            ChatToolBox.ProposeRenegotiationTool,
            Input(new
            {
                commitmentId = existingCommitment.Id.ToString(),
                newDate = "2026-06-18",
                reason = "Back-to-back Tuesday calls"
            }),
            proposals);
        Assert.Equal(ChatToolBox.ProposalPendingMessage, moveResult);

        // Before confirmation: NOTHING in the database has changed!
        Assert.Equal(3, proposals.Count);
        var unchangedGoal = await goalRepo.GetByIdAsync(goal.Id);
        Assert.Equal("Original why", unchangedGoal!.Why);
        Assert.Equal(10, unchangedGoal.WeeklyHoursTarget);
        Assert.Equal(GoalHorizon.Quarter, unchangedGoal.Horizon);
        Assert.Empty(await commitmentRepo.GetForDateAsync(new DateOnly(2026, 6, 17)));
        var unchangedCommitment = await commitmentRepo.GetByIdAsync(existingCommitment.Id);
        Assert.Equal(CommitmentStatus.Open, unchangedCommitment!.Status);

        // After confirmation via ChatProposalApplier: all three changes apply!
        var note1 = await applier.ApplyAsync(proposals[0]);
        var note2 = await applier.ApplyAsync(proposals[1]);
        var note3 = await applier.ApplyAsync(proposals[2]);

        Assert.StartsWith("[The user confirmed", note1);
        Assert.StartsWith("[The user confirmed", note2);
        Assert.StartsWith("[The user confirmed", note3);

        var updatedGoal = await goalRepo.GetByIdAsync(goal.Id);
        Assert.Equal("Share hard-won lessons", updatedGoal!.Why);
        Assert.Equal(5.0, updatedGoal.WeeklyHoursTarget);
        Assert.Equal(GoalHorizon.Year, updatedGoal.Horizon);

        var addedCommitment = Assert.Single(await commitmentRepo.GetForDateAsync(new DateOnly(2026, 6, 17)));
        Assert.Equal("Outline chapter 2", addedCommitment.Text);
        Assert.Equal(goal.Id, addedCommitment.GoalId);

        var renegotiatedOld = await commitmentRepo.GetByIdAsync(existingCommitment.Id);
        Assert.Equal(CommitmentStatus.Renegotiated, renegotiatedOld!.Status);
        var movedSuccessor = Assert.Single(await commitmentRepo.GetForDateAsync(new DateOnly(2026, 6, 18)));
        Assert.Equal("Draft chapter 1", movedSuccessor.Text);
    }

    [Fact]
    public async Task ChatAgent_RedactsMessagesAndToolResults_LogsEveryIteration_AndRespectsBudget()
    {
        var clock = CreateClock(Tuesday, new TimeOnly(15, 0));
        var transport = new RecordingChatTransport();
        await using var provider = BuildProvider(clock, transport);

        var reflectionRepo = provider.GetRequiredService<IReflectionRepository>();
        await reflectionRepo.AddAsync(new Reflection
        {
            LocalDate = Tuesday,
            Kind = ReflectionKind.Evening,
            Text = "Called secret.person@example.com on Tuesday.",
            CreatedAt = At(Tuesday, 14, 0),
            UpdatedAt = At(Tuesday, 14, 0)
        });

        var conversationId = Guid.NewGuid();
        var streamed = new List<string>();

        await using (var scope = provider.CreateAsyncScope())
        {
            var agent = scope.ServiceProvider.GetRequiredService<IChatAgent>();
            var turn = await agent.SendAsync(
                conversationId,
                "Why did Tuesday slip? Reach me at private.user@example.com.",
                delta => streamed.Add(delta));

            Assert.False(turn.BudgetReached);
            Assert.Contains("Based on 2026-06-16", turn.AssistantText);
            Assert.NotEmpty(streamed);
        }

        // User message sent to Claude was redacted.
        Assert.DoesNotContain("private.user@example.com", transport.LastUserMessage);
        // Tool result passed back to Claude was redacted.
        Assert.DoesNotContain("secret.person@example.com", transport.LastToolResult);

        // Both iterations were logged in OutboundLog with Job = Chat and usage/cost.
        var outboundRepo = provider.GetRequiredService<IOutboundLogRepository>();
        var logs = await outboundRepo.GetRecentAsync(limit: 20);
        Assert.Equal(2, logs.Count);
        Assert.All(logs, entry =>
        {
            Assert.Equal(LlmJob.Chat.ToString(), entry.Job);
            Assert.NotNull(entry.InputTokens);
            Assert.NotNull(entry.CostUsd);
            Assert.DoesNotContain("private.user@example.com", entry.Prompt);
        });

        // When monthly budget is reached, ChatAgent shows "Budget reached" and does NOT call Claude.
        var settingsRepo = provider.GetRequiredService<ISettingsRepository>();
        await settingsRepo.SaveAsync(new UserSettings { MonthlyBudgetUsd = 0m });
        transport.CallCount = 0;

        await using (var budgetScope = provider.CreateAsyncScope())
        {
            var agent = budgetScope.ServiceProvider.GetRequiredService<IChatAgent>();
            var turn = await agent.SendAsync(conversationId, "Another question");

            Assert.True(turn.BudgetReached);
            Assert.Equal(ChatAgent.BudgetReachedMessage, turn.AssistantText);
            Assert.Equal(0, transport.CallCount);
        }
    }

    [Fact]
    public async Task ChatAgent_BuildsStrictToolsWithAutoToolChoiceAndMediumEffort_AndFeedsChatMemorySource()
    {
        var clock = CreateClock(Tuesday, new TimeOnly(15, 0));
        await using var provider = BuildProvider(clock);

        // Verify CreateParams contract: opus 5.5, Effort.Medium, tool_choice = auto.
        var createParams = ChatAgent.BuildCreateParams(
            ClaudeRequestFactory.DefaultModel,
            "System prompt",
            [new ChatTransportMessage(ChatMessage.UserRole, "Hello")]);
        Assert.Equal("claude-opus-5-5", createParams.Model.Raw());
        Assert.Equal(Effort.Medium, createParams.OutputConfig!.Effort!.Value());
        Assert.True(createParams.ToolChoice!.TryPickAuto(out _));

        // Verify all 10 tools have strict: true and exact contract names.
        var runnableTools = ChatAgent.BuildRunnableTools((_, _, _) => Task.FromResult("{}"));
        Assert.Equal(10, runnableTools.Count);
        var names = runnableTools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("get_goals", names);
        Assert.Contains("get_time_by_goal", names);
        Assert.Contains("get_spans", names);
        Assert.Contains("get_commitments", names);
        Assert.Contains("get_reflections", names);
        Assert.Contains("search_journal", names);
        Assert.Contains("get_memories", names);
        Assert.Contains("propose_goal_update", names);
        Assert.Contains("propose_commitment", names);
        Assert.Contains("propose_renegotiation", names);

        foreach (var tool in runnableTools)
        {
            var betaTool = Assert.IsType<BetaTool>(tool.Definition.Value);
            Assert.True(betaTool.Strict);
        }

        // Verify IMemorySource named "chat" feeds the week's chat messages.
        await using (var emptyScope = provider.CreateAsyncScope())
        {
            var chatSource = emptyScope.ServiceProvider
                .GetServices<IMemorySource>()
                .Single(s => s.Name == "chat");
            Assert.Null(await chatSource.DescribeWeekAsync(Monday));
        }

        var chatRepo = provider.GetRequiredService<IChatRepository>();
        var convo = await chatRepo.CreateConversationAsync(new ChatConversation
        {
            Title = "Tuesday chat",
            CreatedAt = At(Tuesday, 15, 0),
            UpdatedAt = At(Tuesday, 15, 1)
        });
        await chatRepo.AddMessageAsync(new ChatMessage
        {
            ConversationId = convo.Id,
            Role = ChatMessage.UserRole,
            Text = "Why do my Tuesdays fall apart?",
            CreatedAt = At(Tuesday, 15, 0)
        });
        await chatRepo.AddMessageAsync(new ChatMessage
        {
            ConversationId = convo.Id,
            Role = ChatMessage.AssistantRole,
            Text = "You missed two Tuesday commitments when afternoon meetings piled up.",
            CreatedAt = At(Tuesday, 15, 1)
        });

        await using var scope = provider.CreateAsyncScope();
        var source = scope.ServiceProvider
            .GetServices<IMemorySource>()
            .Single(s => s.Name == "chat");
        var summary = await source.DescribeWeekAsync(Monday);

        Assert.NotNull(summary);
        Assert.Contains("Why do my Tuesdays fall apart?", summary);
        Assert.Contains("afternoon meetings piled up", summary);
    }

    private static DateTimeOffset At(DateOnly date, int hour, int minute) =>
        LocalDay.At(date, new TimeOnly(hour, minute), DstZone);

    private static FakeTimeProvider CreateClock(DateOnly date, TimeOnly time)
    {
        var clock = new FakeTimeProvider(LocalDay.At(date, time, DstZone));
        clock.SetLocalTimeZone(DstZone);
        return clock;
    }

    private static IReadOnlyDictionary<string, JsonElement> EmptyInput() =>
        new Dictionary<string, JsonElement>();

    private static IReadOnlyDictionary<string, JsonElement> Input(object anonymous)
    {
        var json = JsonSerializer.Serialize(anonymous);
        return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
    }

    private ServiceProvider BuildProvider(TimeProvider clock, IChatTransport? transport = null)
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
        services.AddZoeAi();

        if (transport is not null)
        {
            services.AddScoped<IChatAgent>(provider => new ChatAgent(
                provider.GetRequiredService<IChatRepository>(),
                provider.GetRequiredService<ChatToolBox>(),
                provider.GetRequiredService<IGoalRepository>(),
                provider.GetRequiredService<ISettingsRepository>(),
                provider.GetRequiredService<IOutboundRedactor>(),
                provider.GetRequiredService<IOutboundLogRepository>(),
                provider.GetRequiredService<IUsageLedger>(),
                provider.GetRequiredService<ISecretStore>(),
                provider.GetRequiredService<TimeProvider>(),
                NullLogger<ChatAgent>.Instance,
                transportOverride: transport));
        }

        return services.BuildServiceProvider();
    }

    private sealed class RecordingChatTransport : IChatTransport
    {
        public int CallCount { get; set; }

        public string LastUserMessage { get; private set; } = string.Empty;

        public string LastToolResult { get; private set; } = string.Empty;

        public async Task<ChatTransportResponse> RunAsync(
            string model,
            string systemPrompt,
            IReadOnlyList<ChatTransportMessage> redactedHistory,
            Func<string, IReadOnlyDictionary<string, JsonElement>, CancellationToken, Task<string>> executeToolAsync,
            Action<string>? onTextDelta,
            CancellationToken ct)
        {
            CallCount++;
            LastUserMessage = redactedHistory.Last().Text;

            LastToolResult = await executeToolAsync(
                ChatToolBox.SearchJournalTool,
                Input(new { text = "Tuesday" }),
                ct);

            var reply = "Based on 2026-06-16, Tuesday slipped due to calls.";
            onTextDelta?.Invoke("Based on 2026-06-16, ");
            onTextDelta?.Invoke("Tuesday slipped due to calls.");

            return new ChatTransportResponse(
                AssistantText: reply,
                Iterations:
                [
                    new ChatTransportIteration(
                        LastUserMessage,
                        "[tool_use: search_journal]",
                        new LlmUsage(model, 500, 80, 0, 0)),
                    new ChatTransportIteration(
                        $"[tool continuation #2] {LastUserMessage}",
                        reply,
                        new LlmUsage(model, 700, 120, 400, 0))
                ],
                IsOffline: false);
        }
    }
}
