using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Zoe.AI.Interfaces;
using Zoe.Application.Interfaces;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;

namespace Zoe.AI.Services;

public sealed class RedactingLlmClient : ILlmClient
{
    private const decimal DefaultMonthlyBudgetUsd = 15m;

    private readonly ILlmClient _inner;
    private readonly IOutboundRedactor _redactor;
    private readonly IOutboundLogRepository _logRepository;
    private readonly TimeProvider _timeProvider;
    private readonly IUsageLedger? _usageLedger;
    private readonly ISettingsRepository? _settingsRepository;
    private readonly RuleBasedLlmClient _offlineFallback;
    private readonly IEventBus? _eventBus;
    private readonly INotificationService? _notificationService;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly IEventStore? _eventStore;
    private readonly SemaphoreSlim _budgetNoticeLock = new(1, 1);
    private readonly HashSet<string> _notifiedMonths = new(StringComparer.Ordinal);

    public RedactingLlmClient(
        ILlmClient inner,
        IOutboundRedactor redactor,
        IOutboundLogRepository logRepository,
        TimeProvider timeProvider,
        IUsageLedger? usageLedger = null,
        ISettingsRepository? settingsRepository = null,
        RuleBasedLlmClient? offlineFallback = null,
        IEventBus? eventBus = null,
        INotificationService? notificationService = null,
        IServiceScopeFactory? scopeFactory = null,
        IEventStore? eventStore = null)
    {
        _inner = inner;
        _redactor = redactor;
        _logRepository = logRepository;
        _timeProvider = timeProvider;
        _usageLedger = usageLedger;
        _settingsRepository = settingsRepository;
        _offlineFallback = offlineFallback ?? new RuleBasedLlmClient();
        _eventBus = eventBus;
        _notificationService = notificationService;
        _scopeFactory = scopeFactory;
        _eventStore = eventStore;
    }

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
    {
        var redactedRequest = _redactor.Redact(request);

        if (await IsBudgetReachedAsync(ct))
        {
            await NotifyBudgetReachedOncePerMonthAsync(ct);

            var fallback = await _offlineFallback.CompleteAsync(redactedRequest, ct);
            var fallbackResponse = fallback with { IsFallback = true };

            await _logRepository.AddAsync(new OutboundLogEntry
            {
                Id = Guid.NewGuid(),
                At = _timeProvider.GetUtcNow(),
                Job = redactedRequest.Job.ToString(),
                StablePrefix = redactedRequest.StablePrefix,
                Prompt = redactedRequest.Prompt,
                ResponseText = fallbackResponse.Text,
                CostUsd = null,
                IsFallback = true
            }, ct);

            return fallbackResponse;
        }

        var entry = new OutboundLogEntry
        {
            Id = Guid.NewGuid(),
            At = _timeProvider.GetUtcNow(),
            Job = redactedRequest.Job.ToString(),
            StablePrefix = redactedRequest.StablePrefix,
            Prompt = redactedRequest.Prompt,
            IsFallback = false
        };

        await _logRepository.AddAsync(entry, ct);

        var response = await _inner.CompleteAsync(redactedRequest, ct);
        decimal? costUsd = response.Usage is not null && _usageLedger is not null
            ? _usageLedger.Cost(response.Usage)
            : entry.CostUsd;

        var completed = new OutboundLogEntry
        {
            Id = entry.Id,
            At = entry.At,
            Job = entry.Job,
            Model = response.Usage?.Model,
            StablePrefix = entry.StablePrefix,
            Prompt = entry.Prompt,
            ResponseText = response.Text,
            InputTokens = response.Usage?.InputTokens,
            OutputTokens = response.Usage?.OutputTokens,
            CacheReadTokens = response.Usage?.CacheReadTokens,
            CacheWriteTokens = response.Usage?.CacheWriteTokens,
            CostUsd = costUsd,
            IsFallback = response.IsFallback
        };

        await _logRepository.UpdateAsync(completed, ct);

        return response;
    }

    private async Task<bool> IsBudgetReachedAsync(CancellationToken ct)
    {
        if (_usageLedger is null)
        {
            return false;
        }

        var settings = _settingsRepository is not null
            ? await _settingsRepository.GetAsync(ct)
            : null;
        var budget = settings?.MonthlyBudgetUsd ?? DefaultMonthlyBudgetUsd;
        if (budget < 0m)
        {
            return false;
        }

        var monthToDate = await _usageLedger.GetMonthToDateAsync(ct);
        return monthToDate >= budget;
    }

    private async Task NotifyBudgetReachedOncePerMonthAsync(CancellationToken ct)
    {
        var today = LocalDay.Today(_timeProvider);
        var monthKey = today.ToString("yyyy-MM", CultureInfo.InvariantCulture);

        await _budgetNoticeLock.WaitAsync(ct);
        try
        {
            if (_notifiedMonths.Contains(monthKey))
            {
                return;
            }

            if (await HasBudgetReachedEventForMonthAsync(monthKey, ct))
            {
                _notifiedMonths.Add(monthKey);
                return;
            }

            _notifiedMonths.Add(monthKey);

            if (_eventBus is not null)
            {
                var budgetEvent = ActivityEvent.Create(
                    EventType.BudgetReached,
                    nameof(RedactingLlmClient),
                    EventPayload.FromDictionary(new Dictionary<string, string>
                    {
                        ["month"] = monthKey
                    }),
                    timestamp: _timeProvider.GetUtcNow());

                await _eventBus.PublishAsync(budgetEvent, ct);
            }

            if (_notificationService is not null)
            {
                var nextMonthFirst = new DateOnly(today.Year, today.Month, 1).AddMonths(1);
                var resetDate = nextMonthFirst.ToString("MMMM d", CultureInfo.InvariantCulture);
                await _notificationService.ShowInfoAsync(
                    "Claude budget reached",
                    $"Claude budget reached — Zoe will use offline messages until {resetDate}.",
                    ct);
            }
        }
        finally
        {
            _budgetNoticeLock.Release();
        }
    }

    private async Task<bool> HasBudgetReachedEventForMonthAsync(string monthKey, CancellationToken ct)
    {
        if (_eventStore is not null)
        {
            return await ContainsMonthAsync(_eventStore, monthKey, ct);
        }

        if (_scopeFactory is null)
        {
            return false;
        }

        using var scope = _scopeFactory.CreateScope();
        var eventStore = scope.ServiceProvider.GetService<IEventStore>();
        if (eventStore is null)
        {
            return false;
        }

        return await ContainsMonthAsync(eventStore, monthKey, ct);
    }

    private static async Task<bool> ContainsMonthAsync(
        IEventStore eventStore,
        string monthKey,
        CancellationToken ct)
    {
        var events = await eventStore.GetByTypeAsync(EventType.BudgetReached, cancellationToken: ct);
        return events.Any(e => string.Equals(e.Payload.Get("month"), monthKey, StringComparison.Ordinal));
    }
}
