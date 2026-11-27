using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Infrastructure.Persistence;

namespace Zoe.Infrastructure.Services;

/// <summary>
/// Keeps the database small. Once a day it makes sure spans are stored for every day older than
/// <see cref="UserSettings.RawEventRetentionDays"/>, then deletes that day's raw window, idle and
/// power events (other events are kept). It records progress in <see cref="UserSettings.CompactedThrough"/>
/// and runs VACUUM about once a month.
/// </summary>
public sealed class DataCompactionService : BackgroundService
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromHours(24);
    public static readonly TimeSpan VacuumInterval = TimeSpan.FromDays(30);

    public static readonly IReadOnlyList<EventType> CompactedTypes =
    [
        EventType.WindowChanged,
        EventType.IdleStarted,
        EventType.IdleEnded,
        EventType.SystemSuspended,
        EventType.SystemResumed
    ];

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _clock;
    private readonly ILogger<DataCompactionService> _logger;
    private readonly TimeSpan _interval;

    public DataCompactionService(
        IServiceScopeFactory scopeFactory,
        TimeProvider clock,
        ILogger<DataCompactionService> logger)
        : this(scopeFactory, clock, logger, DefaultInterval)
    {
    }

    public DataCompactionService(
        IServiceScopeFactory scopeFactory,
        TimeProvider clock,
        ILogger<DataCompactionService> logger,
        TimeSpan interval)
    {
        _scopeFactory = scopeFactory;
        _clock = clock;
        _logger = logger;
        _interval = interval;
    }

    public async Task RunOnceAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var settingsRepository = services.GetRequiredService<ISettingsRepository>();
            var settings = await settingsRepository.GetAsync(cancellationToken) ?? new UserSettings();

            var compactedThrough = settings.RawEventRetentionDays > 0
                ? await CompactAsync(services, settings, cancellationToken)
                : settings.CompactedThrough;

            var now = _clock.GetUtcNow();
            DateTimeOffset? vacuumedAt = null;
            if (settings.LastVacuumAt is not { } lastVacuum || now - lastVacuum >= VacuumInterval)
            {
                var dbContextFactory = services.GetRequiredService<IDbContextFactory<ZoeDbContext>>();
                await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
                await dbContext.Database.ExecuteSqlRawAsync("VACUUM;", cancellationToken);
                vacuumedAt = now;
                _logger.LogInformation("Vacuumed the database");
            }

            if (compactedThrough != settings.CompactedThrough || vacuumedAt is not null)
            {
                // Re-read so a Settings save made meanwhile isn't overwritten.
                var current = await settingsRepository.GetAsync(cancellationToken) ?? settings;
                await settingsRepository.SaveAsync(
                    UserSettingsEditor.Apply(current, new SettingsEdits
                    {
                        CompactedThrough = compactedThrough,
                        LastVacuumAt = vacuumedAt
                    }),
                    cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Data compaction failed; retrying on the next run");
        }
    }

    // Run off the caller's synchronization context so a UI host's dispatcher never runs compaction.
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.Run(() => LoopAsync(stoppingToken), CancellationToken.None);

    private async Task LoopAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Data compaction loop started (every {Interval})", _interval);
        using var timer = new PeriodicTimer(_interval, _clock);

        try
        {
            await RunOnceAsync(stoppingToken);

            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RunOnceAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task<DateOnly?> CompactAsync(
        IServiceProvider services,
        UserSettings settings,
        CancellationToken cancellationToken)
    {
        var zone = _clock.LocalTimeZone;
        var today = LocalDay.Today(_clock);
        var lastDay = today.AddDays(-(settings.RawEventRetentionDays + 1));
        var compactedThrough = settings.CompactedThrough;

        var dbContextFactory = services.GetRequiredService<IDbContextFactory<ZoeDbContext>>();
        var spanService = services.GetRequiredService<ISpanService>();

        DateOnly firstDay;
        if (compactedThrough is { } done)
        {
            firstDay = done.AddDays(1);
        }
        else
        {
            await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var oldest = await dbContext.ActivityEvents
                .Where(record => CompactedTypes.Contains(record.Type))
                .OrderBy(record => record.Timestamp)
                .Select(record => (DateTimeOffset?)record.Timestamp)
                .FirstOrDefaultAsync(cancellationToken);
            if (oldest is null)
            {
                return compactedThrough;
            }

            firstDay = LocalDay.Of(oldest.Value, zone);
        }

        var deleted = 0;
        for (var day = firstDay; day <= lastDay; day = day.AddDays(1))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Store this day's spans, and the next day's too: building a day reads the raw events
            // just before it, so the next day must be stored before this day's events go.
            await spanService.GetSpansAsync(day, cancellationToken);
            if (day.AddDays(1) < today)
            {
                await spanService.GetSpansAsync(day.AddDays(1), cancellationToken);
            }

            var (start, end) = LocalDay.Range(day, zone);
            await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            deleted += await dbContext.ActivityEvents
                .Where(record => CompactedTypes.Contains(record.Type) &&
                                 record.Timestamp >= start &&
                                 record.Timestamp < end)
                .ExecuteDeleteAsync(cancellationToken);

            compactedThrough = day;
        }

        if (compactedThrough != settings.CompactedThrough)
        {
            _logger.LogInformation(
                "Compacted raw events through {CompactedThrough} ({Deleted} events removed)",
                compactedThrough,
                deleted);
        }

        return compactedThrough;
    }
}
