using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;

namespace Zoe.Application.Services.Reviews;

/// <summary>
/// Applies user decisions on a flagged struggling goal from the weekly review:
/// Keep (3-week cooldown), Shrink target, Change horizon, or Archive.
/// </summary>
public sealed class GoalStruggleActionService
{
    private const string EventSource = "GoalStruggleActionService";

    private readonly IGoalRepository _goalRepository;
    private readonly IGoalService _goalService;
    private readonly IEventBus _eventBus;
    private readonly TimeProvider _clock;

    public GoalStruggleActionService(
        IGoalRepository goalRepository,
        IGoalService goalService,
        IEventBus eventBus,
        TimeProvider clock)
    {
        _goalRepository = goalRepository ?? throw new ArgumentNullException(nameof(goalRepository));
        _goalService = goalService ?? throw new ArgumentNullException(nameof(goalService));
        _eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public Task DismissAsync(Guid goalId, CancellationToken ct = default) =>
        _eventBus.PublishAsync(
            ActivityEvent.Create(
                EventType.GoalStruggleDismissed,
                EventSource,
                EventPayload.Empty.With("goalId", goalId.ToString()),
                timestamp: _clock.GetUtcNow()),
            ct);

    public async Task<Goal> ShrinkTargetAsync(Guid goalId, double newWeeklyHoursTarget, CancellationToken ct = default)
    {
        var existing = await _goalRepository.GetByIdAsync(goalId, ct)
            ?? throw new KeyNotFoundException($"Goal '{goalId}' was not found.");

        var updated = new Goal
        {
            Id = existing.Id,
            Name = existing.Name,
            Description = existing.Description,
            Why = existing.Why,
            LifeArea = existing.LifeArea,
            Horizon = existing.Horizon,
            WeeklyHoursTarget = newWeeklyHoursTarget,
            Priority = existing.Priority,
            IsActive = existing.IsActive,
            CreatedAt = existing.CreatedAt,
            CompletedAt = existing.CompletedAt
        };

        return await _goalService.UpdateAsync(updated, ct);
    }

    public async Task<Goal> ChangeHorizonAsync(Guid goalId, GoalHorizon newHorizon, CancellationToken ct = default)
    {
        var existing = await _goalRepository.GetByIdAsync(goalId, ct)
            ?? throw new KeyNotFoundException($"Goal '{goalId}' was not found.");

        var updated = new Goal
        {
            Id = existing.Id,
            Name = existing.Name,
            Description = existing.Description,
            Why = existing.Why,
            LifeArea = existing.LifeArea,
            Horizon = newHorizon,
            WeeklyHoursTarget = existing.WeeklyHoursTarget,
            Priority = existing.Priority,
            IsActive = existing.IsActive,
            CreatedAt = existing.CreatedAt,
            CompletedAt = existing.CompletedAt
        };

        return await _goalService.UpdateAsync(updated, ct);
    }

    public Task ArchiveAsync(Guid goalId, CancellationToken ct = default) =>
        _goalService.ArchiveAsync(goalId, ct);
}
