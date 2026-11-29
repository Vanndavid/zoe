using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;

namespace Zoe.Infrastructure.Services;

/// <summary>
/// Runs weekly memory distillation on Sunday at 21:00 local time, with a 2-day catch-up window,
/// and records a <see cref="EventType.MemoryDistilled"/> event so each week runs once.
/// </summary>
public sealed class MemoryDistillationLoopService : BackgroundService
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(15);
    public static readonly TimeOnly DistillationTime = new(21, 0);
    public const int CatchUpDays = 2;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<MemoryDistillationLoopService> _logger;
    private readonly TimeSpan _interval;

    public MemoryDistillationLoopService(
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        ILogger<MemoryDistillationLoopService> logger)
        : this(scopeFactory, timeProvider, logger, DefaultInterval)
    {
    }

    public MemoryDistillationLoopService(
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        ILogger<MemoryDistillationLoopService> logger,
        TimeSpan interval)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _interval = interval;
    }

    public static DateOnly? GetDueWeekStart(DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);

        var today = LocalDay.Of(now, zone);
        var currentWeekStart = LocalDay.WeekStart(today);

        // Current week is due from Sunday 21:00; previous week catches up through Tuesday 21:00.
        foreach (var candidate in new[] { currentWeekStart, currentWeekStart.AddDays(-7) })
        {
            var sunday = candidate.AddDays(6);
            var scheduledAt = LocalDay.At(sunday, DistillationTime, zone);
            var deadline = LocalDay.At(sunday.AddDays(CatchUpDays), DistillationTime, zone);

            if (now >= scheduledAt && now <= deadline)
            {
                return candidate;
            }
        }

        return null;
    }

    public async Task RunOnceAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var now = _timeProvider.GetUtcNow();
            var dueWeekStart = GetDueWeekStart(now, _timeProvider.LocalTimeZone);
            if (dueWeekStart is not { } weekStart)
            {
                return;
            }

            var weekStartText = weekStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            await using var scope = _scopeFactory.CreateAsyncScope();
            var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
            var previousRuns = await eventStore.GetByTypeAsync(
                EventType.MemoryDistilled,
                cancellationToken: cancellationToken);

            if (HasDistilledWeek(previousRuns, weekStartText))
            {
                return;
            }

            var distillationService = scope.ServiceProvider.GetService<IMemoryDistillationService>();
            if (distillationService is null)
            {
                _logger.LogWarning("IMemoryDistillationService is not registered; skipping weekly memory distillation");
                return;
            }

            var applied = await distillationService.DistillWeekAsync(weekStart, cancellationToken);
            if (applied is null)
            {
                _logger.LogInformation(
                    "Memory distillation for week {WeekStart} did not complete (offline or unusable output); will retry within catch-up window",
                    weekStartText);
                return;
            }

            var eventBus = scope.ServiceProvider.GetRequiredService<IEventBus>();
            await eventBus.PublishAsync(
                ActivityEvent.Create(
                    EventType.MemoryDistilled,
                    nameof(MemoryDistillationLoopService),
                    EventPayload.FromDictionary(new Dictionary<string, string>
                    {
                        ["weekStart"] = weekStartText
                    }),
                    timestamp: now),
                cancellationToken);

            _logger.LogInformation(
                "MemoryDistilled for week {WeekStart} (inserted: {Inserted}, updated: {Updated}, retired: {Retired}, skippedTombstoned: {Skipped})",
                weekStartText,
                applied.Inserted,
                applied.Updated,
                applied.Retired,
                applied.SkippedTombstoned);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Memory distillation tick failed; retrying on the next tick");
        }
    }

    // Run off the caller's synchronization context so a UI host's dispatcher never runs checks.
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.Run(() => LoopAsync(stoppingToken), CancellationToken.None);

    private async Task LoopAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Memory distillation loop started (every {Interval})", _interval);
        using var timer = new PeriodicTimer(_interval, _timeProvider);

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

    private static bool HasDistilledWeek(
        IReadOnlyList<ActivityEvent> events,
        string weekStartText)
    {
        foreach (var activityEvent in events)
        {
            if (string.Equals(activityEvent.Payload.Get("weekStart"), weekStartText, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
