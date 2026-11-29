using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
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
using Zoe.Infrastructure.Persistence;

namespace Zoe.Replay;

/// <summary>
/// Replays an exported event history through Zoe's classifier, span builder, context service,
/// rule engine, decision engine, and prompt builders using a <see cref="FakeTimeProvider"/>
/// backed by an isolated temporary SQLite database.
/// </summary>
public sealed class ReplayEngine
{
    public async Task<ReplayResult> RunAsync(ReplayOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.EventsPath);

        if (!File.Exists(options.EventsPath))
        {
            throw new FileNotFoundException($"Export file not found: '{options.EventsPath}'.", options.EventsPath);
        }

        if (options.To < options.From)
        {
            throw new ArgumentException($"--to ({options.To:yyyy-MM-dd}) cannot be earlier than --from ({options.From:yyyy-MM-dd}).");
        }

        var timeZone = options.TimeZone
            ?? await ReplayExportLoader.TryReadTimeZoneAsync(options.EventsPath, options.Password, ct)
            ?? TimeZoneInfo.Local;

        var clock = new FakeTimeProvider(LocalDay.At(options.From, TimeOnly.MinValue, timeZone));
        clock.SetLocalTimeZone(timeZone);

        var dbPath = Path.Combine(Path.GetTempPath(), $"zoe-replay-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={dbPath}";

        ServiceProvider? provider = null;
        try
        {
            provider = BuildServiceProvider(connectionString, clock, options);
            await provider.MigrateZoeDatabaseAsync();
            await ReplayExportLoader.ImportAsync(provider, options.EventsPath, options.Password, ct);
            await PrepareDatabaseForReplayAsync(provider, options, ct);

            var days = new List<ReplayDayResult>();
            for (var day = options.From; day <= options.To; day = day.AddDays(1))
            {
                ct.ThrowIfCancellationRequested();
                days.Add(await ReplayDayAsync(provider, clock, timeZone, day, options.CallClaude, ct));
            }

            return new ReplayResult(
                From: options.From,
                To: options.To,
                TimeZone: timeZone.Id,
                CalledClaude: options.CallClaude,
                Days: days);
        }
        finally
        {
            if (provider is not null)
            {
                await provider.DisposeAsync();
            }

            DeleteTempDatabase(dbPath, connectionString);
        }
    }

    private static ServiceProvider BuildServiceProvider(
        string connectionString,
        FakeTimeProvider clock,
        ReplayOptions options)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:ZoeDatabase"] = connectionString
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton<TimeProvider>(clock);
        services.AddZoeInfrastructure(configuration);
        services.AddZoeAi();

        // Keep replay silent: never emit console toasts or prompts.
        services.Replace(ServiceDescriptor.Singleton<INotificationService, SilentNotificationService>());
        services.Replace(ServiceDescriptor.Singleton<IPromptService, SilentPromptService>());

        if (options.LlmClientOverride is not null)
        {
            services.Replace(ServiceDescriptor.Singleton<ILlmClient>(options.LlmClientOverride));
        }

        return services.BuildServiceProvider();
    }

    private static async Task PrepareDatabaseForReplayAsync(
        ServiceProvider provider,
        ReplayOptions options,
        CancellationToken ct)
    {
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ZoeDbContext>();

            // Drop pre-computed spans, prior outbound logs, and historical nudges so the replay
            // exercises the current classifier, rules, and cooldowns from raw events.
            await db.ActivitySpans.ExecuteDeleteAsync(ct);
            await db.OutboundLog.ExecuteDeleteAsync(ct);
            await db.ActivityEvents
                .Where(e => e.Type == EventType.InterventionTriggered)
                .ExecuteDeleteAsync(ct);

            if (options.ClassificationRulesOverride is not null)
            {
                await db.ClassificationRules.ExecuteDeleteAsync(ct);
                var ruleRepo = scope.ServiceProvider.GetRequiredService<IClassificationRuleRepository>();
                foreach (var rule in options.ClassificationRulesOverride)
                {
                    await ruleRepo.AddAsync(rule, ct);
                }
            }
        }

        if (options.ConfigureDatabaseAsync is not null)
        {
            await options.ConfigureDatabaseAsync(provider, ct);
        }

        var classifier = provider.GetRequiredService<IActivityClassifier>();
        classifier.Invalidate();
        await classifier.WarmUpAsync(ct);
    }

    private static async Task<ReplayDayResult> ReplayDayAsync(
        ServiceProvider provider,
        FakeTimeProvider clock,
        TimeZoneInfo timeZone,
        DateOnly day,
        bool callClaude,
        CancellationToken ct)
    {
        var settingsRepository = provider.GetRequiredService<ISettingsRepository>();
        var goalRepository = provider.GetRequiredService<IGoalRepository>();
        var privacyFilter = provider.GetRequiredService<IPrivacyFilter>();
        var llmClient = provider.GetRequiredService<ILlmClient>();

        var settings = await settingsRepository.GetAsync(ct) ?? new UserSettings();
        var goals = await goalRepository.GetAllAsync(ct);

        var nudges = new List<ReplayNudge>();
        foreach (var checkInstant in EnumerateWorkMinutes(day, settings, timeZone))
        {
            ct.ThrowIfCancellationRequested();
            clock.SetUtcNow(checkInstant);

            await using var scope = provider.CreateAsyncScope();
            var contextService = scope.ServiceProvider.GetRequiredService<IContextService>();
            var ruleEngine = scope.ServiceProvider.GetRequiredService<IRuleEngine>();
            var decisionEngine = scope.ServiceProvider.GetRequiredService<IDecisionEngine>();

            var context = await contextService.GetCurrentContextAsync(ct);
            var ruleResult = ruleEngine.Evaluate(context, settings);
            var decision = await decisionEngine.DecideAsync(context, ruleResult, settings, ct);
            if (decision is null)
            {
                continue;
            }

            var coachingContextBuilder = scope.ServiceProvider.GetRequiredService<ICoachingContextBuilder>();
            var spanService = scope.ServiceProvider.GetRequiredService<ISpanService>();
            var memoryService = scope.ServiceProvider.GetRequiredService<IMemoryService>();
            var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();

            var todayContext = await coachingContextBuilder.ForDayAsync(day, ct);
            var liveSpans = await spanService.GetSpansAsync(day, ct);
            var latestSpan = liveSpans.LastOrDefault();
            var currentSpan = latestSpan is not null && latestSpan.End >= checkInstant ? latestSpan : null;
            var memories = await memoryService.GetRelevantMemoriesAsync(cancellationToken: ct);

            var nudgeRequest = PromptBuilder.BuildNudgeRequest(
                settings,
                goals,
                decision,
                context,
                currentSpan,
                todayContext,
                memories,
                privacyFilter);

            string? responseText = null;
            bool? usedFallback = null;
            if (callClaude)
            {
                var response = await llmClient.CompleteAsync(nudgeRequest, ct);
                responseText = response.Text;
                usedFallback = response.IsFallback;
            }

            // Record the simulated nudge at the FakeTimeProvider instant so DecisionEngine's
            // cooldown and hourly cap see the simulated history.
            await eventStore.AppendAsync(
                ActivityEvent.Create(
                    EventType.InterventionTriggered,
                    "ReplayEngine",
                    EventPayload.FromDictionary(new Dictionary<string, string>
                    {
                        ["action"] = decision.Action.ToString(),
                        ["message"] = responseText ?? decision.Message,
                        ["delivered"] = "true",
                        ["interventionId"] = decision.Id.ToString(),
                        ["commitmentId"] = decision.CommitmentId?.ToString() ?? string.Empty
                    }),
                    timestamp: checkInstant),
                ct);

            var localTimestamp = TimeZoneInfo.ConvertTime(checkInstant, timeZone);
            nudges.Add(new ReplayNudge(
                Timestamp: localTimestamp,
                Action: decision.Action.ToString(),
                Confidence: Math.Round(decision.Confidence, 4, MidpointRounding.AwayFromZero),
                DistractionScore: Math.Round(ruleResult.DistractionScore, 2, MidpointRounding.AwayFromZero),
                TriggeredRules: ruleResult.TriggeredRules.ToList(),
                Evidence: decision.Evidence.ToList(),
                ActiveApplication: context.ActiveApplication,
                ActiveCategory: context.ActiveCategory?.ToString(),
                Prompt: new ReplayPrompt(
                    Job: nudgeRequest.Job.ToString(),
                    Effort: nudgeRequest.Effort.ToString(),
                    StablePrefix: nudgeRequest.StablePrefix,
                    Prompt: nudgeRequest.Prompt,
                    ResponseText: responseText,
                    UsedFallback: usedFallback)));
        }

        // Advance to midnight at the end of the day so SpanService finalizes and stores the full
        // day's spans without peeking into future days.
        clock.SetUtcNow(LocalDay.At(day.AddDays(1), TimeOnly.MinValue, timeZone));

        await using var endScope = provider.CreateAsyncScope();
        var endSpanService = endScope.ServiceProvider.GetRequiredService<ISpanService>();
        var goalProgressService = endScope.ServiceProvider.GetRequiredService<IGoalProgressService>();
        var endCoachingContextBuilder = endScope.ServiceProvider.GetRequiredService<ICoachingContextBuilder>();

        var daySpans = await endSpanService.GetSpansAsync(day, ct);
        var dayProgress = await goalProgressService.GetDayAsync(day, ct);
        var coachingContext = await endCoachingContextBuilder.ForDayAsync(day, ct);

        var reflectionRequest = PromptBuilder.BuildDailyReflectionRequest(settings, goals, coachingContext);
        string? reflectionResponse = null;
        bool? reflectionFallback = null;
        if (callClaude)
        {
            var response = await llmClient.CompleteAsync(reflectionRequest, ct);
            reflectionResponse = response.Text;
            reflectionFallback = response.IsFallback;
        }

        var orderedSpans = daySpans
            .OrderBy(span => span.Start)
            .ThenBy(span => span.End)
            .ThenBy(span => span.Application, StringComparer.Ordinal)
            .Select(span => new ReplaySpan(
                Start: TimeZoneInfo.ConvertTime(span.Start, timeZone),
                End: TimeZoneInfo.ConvertTime(span.End, timeZone),
                DurationMinutes: RoundMinutes(span.Duration),
                Kind: span.Kind.ToString(),
                Application: span.Application,
                WindowTitle: span.WindowTitle,
                Category: span.Kind == SpanKind.Active ? ActivityCategories.Of(span).ToString() : null,
                GoalId: span.GoalId))
            .ToList();

        var categories = dayProgress.Categories
            .Select(category => new ReplayCategoryTotal(
                Category: category.Category.ToString(),
                Minutes: RoundMinutes(category.Time)))
            .ToList();

        return new ReplayDayResult(
            Date: day,
            TimeZone: timeZone.Id,
            ActiveMinutes: RoundMinutes(dayProgress.Active),
            IdleMinutes: RoundMinutes(dayProgress.Idle),
            Categories: categories,
            Spans: orderedSpans,
            Nudges: nudges,
            DailyReflectionPrompt: new ReplayPrompt(
                Job: reflectionRequest.Job.ToString(),
                Effort: reflectionRequest.Effort.ToString(),
                StablePrefix: reflectionRequest.StablePrefix,
                Prompt: reflectionRequest.Prompt,
                ResponseText: reflectionResponse,
                UsedFallback: reflectionFallback));
    }

    private static IEnumerable<DateTimeOffset> EnumerateWorkMinutes(
        DateOnly day,
        UserSettings settings,
        TimeZoneInfo timeZone)
    {
        if (settings.WorkDayStart == settings.WorkDayEnd)
        {
            yield break;
        }

        if (settings.WorkDayStart < settings.WorkDayEnd)
        {
            var start = LocalDay.At(day, settings.WorkDayStart, timeZone);
            var end = LocalDay.At(day, settings.WorkDayEnd, timeZone);
            for (var instant = start; instant < end; instant = instant.AddMinutes(1))
            {
                yield return instant;
            }

            yield break;
        }

        // Overnight work window (e.g., 22:00-06:00).
        var (dayStart, dayEnd) = LocalDay.Range(day, timeZone);
        for (var instant = dayStart; instant < dayEnd; instant = instant.AddMinutes(1))
        {
            var localTime = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, timeZone).DateTime);
            if (localTime >= settings.WorkDayStart || localTime < settings.WorkDayEnd)
            {
                yield return instant;
            }
        }
    }

    private static double RoundMinutes(TimeSpan duration) =>
        Math.Round(duration.TotalMinutes, 2, MidpointRounding.AwayFromZero);

    private static void DeleteTempDatabase(string dbPath, string connectionString)
    {
        try
        {
            using var connection = new SqliteConnection(connectionString);
            SqliteConnection.ClearPool(connection);
        }
        catch
        {
            // Best-effort pool cleanup for temporary file deletion.
        }

        TryDeleteFile(dbPath);
        TryDeleteFile(dbPath + "-wal");
        TryDeleteFile(dbPath + "-shm");
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of temp files.
        }
    }

    private sealed class SilentNotificationService : INotificationService
    {
        public Task ShowInterventionAsync(Intervention intervention, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task ShowInfoAsync(string title, string message, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class SilentPromptService : IPromptService
    {
        public Task ShowAsync(PromptRequest prompt, CancellationToken ct = default) =>
            Task.CompletedTask;
    }
}
