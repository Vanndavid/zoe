using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Serilog;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Application.Services.ActivityRules;
using Zoe.Application.Services.CheckIns;
using Zoe.Application.Services.Reflections;
using Zoe.Application.Services.Reviews;
using Zoe.Application.Services.Secrets;
using Zoe.Application.Services.Spans;
using Zoe.Infrastructure.Events;
using Zoe.Infrastructure.Persistence;
using Zoe.Infrastructure.Services;

namespace Zoe.Infrastructure.DependencyInjection;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddZoeInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.TryAddSingleton(TimeProvider.System);

        var configuredConnectionString = configuration.GetConnectionString("ZoeDatabase");
        var connectionString = string.IsNullOrWhiteSpace(configuredConnectionString)
            ? $"Data Source={ZoePaths.DatabasePath}"
            : configuredConnectionString;

        // Registers IDbContextFactory<ZoeDbContext> (singleton) and ZoeDbContext (scoped).
        services.AddDbContextFactory<ZoeDbContext>(options =>
            options.UseSqlite(connectionString));

        services.AddSingleton<IEventBus, InMemoryEventBus>();
        services.AddScoped<IEventStore, EventStoreRepository>();
        services.AddScoped<IEventHandler, EventStoreHandler>();

        // Factory-backed so WPF singleton view-models can safely resolve these.
        services.AddSingleton<IGoalRepository, SqliteGoalRepository>();
        services.AddSingleton<ISettingsRepository, SqliteSettingsRepository>();
        services.AddSingleton<IMemoryRepository, SqliteMemoryRepository>();
        services.AddSingleton<IReflectionRepository, SqliteReflectionRepository>();
        services.AddSingleton<ICommitmentRepository, SqliteCommitmentRepository>();
        services.AddSingleton<ICommitmentSuggestionRepository, SqliteCommitmentSuggestionRepository>();
        services.AddSingleton<ISpanRepository, SqliteSpanRepository>();
        services.AddSingleton<ISpanOverrideRepository, SqliteSpanOverrideRepository>();
        services.AddSingleton<IClassificationRuleRepository, SqliteClassificationRuleRepository>();
        services.AddSingleton<ActivityClassifier>();
        services.AddSingleton<IActivityClassifier>(provider => provider.GetRequiredService<ActivityClassifier>());
        services.AddSingleton<ISpanLabeler>(provider => provider.GetRequiredService<ActivityClassifier>());
        services.AddSingleton<IActivityRuleService, ActivityRuleService>();
        services.AddSingleton<IPrivacyRuleRepository, SqlitePrivacyRuleRepository>();
        services.AddSingleton<IOutboundLogRepository, SqliteOutboundLogRepository>();
        services.AddSingleton<IChatRepository, SqliteChatRepository>();
        services.AddSingleton<IPrivacyFilter, PrivacyFilter>();

        services.TryAddSingleton<ISecretStore, InMemorySecretStore>();
        services.TryAddSingleton<ICalendarFeedFetcher, HttpCalendarFeedFetcher>();
        services.AddSingleton<IcsCalendarService>();
        services.TryAddSingleton<ICalendarService>(provider => provider.GetRequiredService<IcsCalendarService>());
        services.TryAddSingleton<ICalendarFeedTester>(provider => provider.GetRequiredService<IcsCalendarService>());

        services.AddScoped<ISpanService, SpanService>();
        services.AddScoped<IClassificationCorrectionService, ClassificationCorrectionService>();
        services.AddScoped<IGoalProgressService, GoalProgressService>();
        services.AddScoped<IContextService, ContextService>();
        services.AddScoped<IGoalService, GoalService>();
        services.AddScoped<ITimelineService, TimelineService>();
        services.AddScoped<IStatisticsService, StatisticsService>();
        services.AddScoped<IRuleEngine, RuleEngine>();
        services.AddScoped<IDecisionEngine, DecisionEngine>();
        services.AddScoped<IMemoryService, MemoryService>();
        services.AddScoped<IReflectionService, ReflectionService>();
        services.AddScoped<ICommitmentService, CommitmentService>();
        services.AddScoped<IJournalService, JournalService>();
        services.AddScoped<ICommitmentEvidenceService, CommitmentEvidenceService>();
        services.AddScoped<IDataExportService, DataExportService>();
        services.TryAddSingleton<IBackupProtector>(_ => BackupProtectors.ForCurrentPlatform());
        services.AddSingleton<IDatabaseRestoreService, DatabaseRestoreService>();
        services.AddScoped<IInterventionDeliveryService, InterventionDeliveryService>();

        services.AddSingleton<IPromptDispatcher, PromptDispatcher>();
        services.AddScoped<IPromptResponseHandler, DebugPromptResponseHandler>();

        // Daily check-in (Stage 1b). The scheduler and reminder loops are added by AddZoeCheckIns.
        services.TryAddScoped<ICheckInDayService, CheckInDayService>();
        services.TryAddScoped<ICheckInStatsService, CheckInStatsService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IEventHandler, TrayStreakEventHandler>());
        services.AddScoped<ICheckInHandler, MorningCheckInHandler>();
        services.AddScoped<ICheckInHandler, EveningCheckInHandler>();
        services.AddScoped<IPromptResponseHandler, MorningCheckInResponseHandler>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPromptResponseHandler, SuggestResponseHandler>());
        services.AddScoped<IPromptResponseHandler, EveningCheckInResponseHandler>();
        services.AddScoped<IPromptResponseHandler, EveningNoneResponseHandler>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPromptResponseHandler, OneLineResponseHandler>());
        services.TryAddScoped<ReflectionSessionWorkflow>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IEventHandler, EveningReflectionTrigger>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPromptResponseHandler, ReflectionReadyResponseHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPromptResponseHandler, NudgeResponseHandler>());
        services.TryAddScoped<IWeeklyReviewService, WeeklyReviewService>();
        services.TryAddScoped<IGoalStrugglingDetector, GoalStrugglingDetector>();
        services.TryAddScoped<GoalStruggleActionService>();
        services.TryAddScoped<NudgeEffectivenessService>();
        services.TryAddScoped<INudgeEffectivenessService>(provider => provider.GetRequiredService<NudgeEffectivenessService>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IWeeklyReviewSection, GoalStrugglingWeeklyReviewSection>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IWeeklyReviewSection, NudgeEffectivenessWeeklyReviewSection>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ICheckInHandler, WeeklyReviewCheckInHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPromptResponseHandler, WeeklyReviewReadyResponseHandler>());
        services.TryAddScoped<IPeriodReviewService, PeriodReviewService>();
        services.TryAddScoped<ChatProposalApplier>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IMemorySource, ChatMemorySource>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ICheckInHandler, MonthlyReviewCheckInHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ICheckInHandler, QuarterlyReviewCheckInHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPromptResponseHandler, PeriodReviewReadyResponseHandler>());

        // Hosts with a richer notifier (e.g. the WPF app's toasts) register their own after this.
        services.AddSingleton<INotificationService, ConsoleNotificationService>();
        services.AddSingleton<IPromptService, ConsolePromptService>();

        // Hosts with a system tray (the WPF app) register their own after this.
        services.AddSingleton<ITrayStatus, NullTrayStatus>();
        services.AddSingleton<ITodayViewNavigator, NullTodayViewNavigator>();
        services.TryAddSingleton<IReflectionWindowService, NullReflectionWindowService>();

        return services;
    }

    /// <summary>
    /// Registers the background coaching check. Requires an <see cref="IMonitoringService"/>,
    /// which only the Windows host provides.
    /// </summary>
    public static IServiceCollection AddZoeCoachingLoop(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var intervalSeconds =
            int.TryParse(configuration["Coaching:EvaluationIntervalSeconds"], out var configured) && configured > 0
                ? configured
                : 60;

        services.AddHostedService(provider => new CoachingLoopService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IMonitoringService>(),
            provider.GetRequiredService<ILogger<CoachingLoopService>>(),
            TimeSpan.FromSeconds(intervalSeconds)));

        return services;
    }

    /// <summary>
    /// Registers the background database backup loop. Intended for the WPF app only.
    /// </summary>
    public static IServiceCollection AddZoeBackups(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IBackupProtector>(_ => BackupProtectors.ForCurrentPlatform());
        services.AddHostedService<DatabaseBackupService>();
        return services;
    }

    /// <summary>
    /// Registers the daily compaction of old raw events (and the monthly VACUUM). Intended for the WPF app only.
    /// </summary>
    public static IServiceCollection AddZoeDataCompaction(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddHostedService<DataCompactionService>();
        return services;
    }

    /// <summary>
    /// Registers the background check-in scheduler, reminder loop, and check-in day status service.
    /// Intended for the WPF app only.
    /// </summary>
    public static IServiceCollection AddZoeCheckIns(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ITrayStatus, NullTrayStatus>();
        services.TryAddScoped<ICheckInDayService, CheckInDayService>();
        services.TryAddScoped<ICheckInStatsService, CheckInStatsService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IEventHandler, TrayStreakEventHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPromptResponseHandler, OneLineResponseHandler>());
        services.AddHostedService<CheckInSchedulerService>();
        services.AddHostedService<CheckInReminderService>();
        services.AddHostedService<TrayStreakStartupService>();
        return services;
    }

    /// <summary>
    /// Registers the weekly memory distillation loop. Intended for the WPF app only.
    /// </summary>
    public static IServiceCollection AddZoeMemoryDistillation(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddHostedService<MemoryDistillationLoopService>();
        return services;
    }

    public static IServiceCollection AddZoeLogging(this IServiceCollection services)
    {
        var logFilePath = Path.Combine(ZoePaths.LogsDirectory, "zoe-.log");

        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.AddSerilog(new LoggerConfiguration()
                .MinimumLevel.Information()
                .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
                .WriteTo.File(
                    path: logFilePath,
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 14,
                    outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} {Level:u3}] {Message:lj}{NewLine}{Exception}")
                .CreateLogger(), dispose: true);
        });

        return services;
    }

    private const string BaselineMigrationId = "20261127062352_Baseline";
    private const string EfCoreProductVersion = "8.0.11";

    private const int OutboundLogRetentionDays = 90;

    public static async Task MigrateZoeDatabaseAsync(this IServiceProvider serviceProvider)
    {
        using var scope = serviceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ZoeDbContext>();

        await AdoptLegacyDatabaseIfNeededAsync(dbContext);
        await dbContext.Database.MigrateAsync();

        var timeProvider = scope.ServiceProvider.GetService<TimeProvider>() ?? TimeProvider.System;
        var cutoff = timeProvider.GetUtcNow().AddDays(-OutboundLogRetentionDays);
        await dbContext.OutboundLog
            .Where(entry => entry.At < cutoff)
            .ExecuteDeleteAsync();

        // Loads the activity rules (seeding the defaults on first run) before anything labels spans.
        var classifier = scope.ServiceProvider.GetService<IActivityClassifier>();
        if (classifier is not null)
        {
            await classifier.WarmUpAsync();
        }
    }

    private static async Task AdoptLegacyDatabaseIfNeededAsync(ZoeDbContext dbContext)
    {
        var hasActivityEvents = await TableExistsAsync(dbContext, "ActivityEvents");
        var hasMigrationsHistory = await TableExistsAsync(dbContext, "__EFMigrationsHistory");

        if (!hasActivityEvents || hasMigrationsHistory)
        {
            return;
        }

        await using var transaction = await dbContext.Database.BeginTransactionAsync();

        // Older pre-migration databases may predate the personal-state tables.
        await EnsurePersonalStateTablesAsync(dbContext);

        await dbContext.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" (
                "MigrationId" TEXT NOT NULL CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY,
                "ProductVersion" TEXT NOT NULL
            );
            """);

        await dbContext.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
            VALUES ({0}, {1});
            """,
            BaselineMigrationId,
            EfCoreProductVersion);

        await transaction.CommitAsync();
    }

    private static async Task<bool> TableExistsAsync(ZoeDbContext dbContext, string tableName)
    {
        var connection = dbContext.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await connection.OpenAsync();
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1;";
            var parameter = command.CreateParameter();
            parameter.ParameterName = "$name";
            parameter.Value = tableName;
            command.Parameters.Add(parameter);

            return await command.ExecuteScalarAsync() is not null;
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync();
            }
        }
    }

    private static async Task EnsurePersonalStateTablesAsync(ZoeDbContext dbContext)
    {
        await dbContext.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "Goals" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_Goals" PRIMARY KEY,
                "Name" TEXT NOT NULL,
                "Description" TEXT NOT NULL,
                "Priority" INTEGER NOT NULL,
                "IsActive" INTEGER NOT NULL,
                "CreatedAt" INTEGER NOT NULL,
                "CompletedAt" INTEGER NULL
            );
            """);

        await dbContext.Database.ExecuteSqlRawAsync(
            """
            CREATE INDEX IF NOT EXISTS "IX_Goals_IsActive" ON "Goals" ("IsActive");
            """);

        await dbContext.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "UserSettings" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_UserSettings" PRIMARY KEY,
                "MonitoringEnabled" INTEGER NOT NULL,
                "AutoStartWithWindows" INTEGER NOT NULL,
                "WorkDayStart" INTEGER NOT NULL,
                "WorkDayEnd" INTEGER NOT NULL,
                "LifeProfile" TEXT NOT NULL,
                "InterventionCooldownMinutes" INTEGER NOT NULL,
                "UpdatedAt" INTEGER NOT NULL
            );
            """);

        await dbContext.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "Memories" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_Memories" PRIMARY KEY,
                "Category" TEXT NOT NULL,
                "Summary" TEXT NOT NULL,
                "RelevanceScore" REAL NOT NULL,
                "CreatedAt" INTEGER NOT NULL,
                "LastReferencedAt" INTEGER NULL,
                "ReferenceCount" INTEGER NOT NULL
            );
            """);

        await dbContext.Database.ExecuteSqlRawAsync(
            """
            CREATE INDEX IF NOT EXISTS "IX_Memories_Category" ON "Memories" ("Category");
            """);

        await dbContext.Database.ExecuteSqlRawAsync(
            """
            CREATE INDEX IF NOT EXISTS "IX_Memories_RelevanceScore" ON "Memories" ("RelevanceScore");
            """);
    }
}
