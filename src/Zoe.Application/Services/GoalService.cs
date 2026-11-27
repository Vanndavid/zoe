using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;

namespace Zoe.Application.Services;

public sealed class GoalService : IGoalService
{
    public const int MaxNameLength = 256;
    public const int MaxWhyLength = 2000;
    public const double MinWeeklyHoursTarget = 0;
    public const double MaxWeeklyHoursTarget = 80;
    public const int MinPriority = 1;
    public const int MaxPriority = 5;

    private const string EventSource = "GoalService";

    private readonly IGoalRepository _goalRepository;
    private readonly IEventBus _eventBus;
    private readonly TimeProvider _timeProvider;

    public GoalService(
        IGoalRepository goalRepository,
        IEventBus eventBus,
        TimeProvider timeProvider)
    {
        _goalRepository = goalRepository;
        _eventBus = eventBus;
        _timeProvider = timeProvider;
    }

    public async Task<Goal> CreateAsync(Goal goal, CancellationToken ct = default)
    {
        var (name, why, description) = ValidateAndNormalize(goal);
        var now = _timeProvider.GetUtcNow();

        var created = new Goal
        {
            Id = goal.Id == Guid.Empty ? Guid.NewGuid() : goal.Id,
            Name = name,
            Description = description,
            Why = why,
            LifeArea = goal.LifeArea,
            Horizon = goal.Horizon,
            WeeklyHoursTarget = goal.WeeklyHoursTarget,
            Priority = goal.Priority,
            IsActive = goal.IsActive,
            CreatedAt = now,
            CompletedAt = goal.CompletedAt
        };

        await _goalRepository.AddAsync(created, ct);
        await PublishGoalEventAsync(EventType.GoalUpdated, created.Id, now, ct);

        return created;
    }

    public async Task<Goal> UpdateAsync(Goal goal, CancellationToken ct = default)
    {
        var (name, why, description) = ValidateAndNormalize(goal);

        var existing = await _goalRepository.GetByIdAsync(goal.Id, ct)
            ?? throw new KeyNotFoundException($"Goal '{goal.Id}' was not found.");

        var updated = new Goal
        {
            Id = existing.Id,
            Name = name,
            Description = description,
            Why = why,
            LifeArea = goal.LifeArea,
            Horizon = goal.Horizon,
            WeeklyHoursTarget = goal.WeeklyHoursTarget,
            Priority = goal.Priority,
            IsActive = goal.IsActive,
            CreatedAt = existing.CreatedAt,
            CompletedAt = goal.CompletedAt
        };

        await _goalRepository.UpdateAsync(updated, ct);
        await PublishGoalEventAsync(EventType.GoalUpdated, updated.Id, _timeProvider.GetUtcNow(), ct);

        return updated;
    }

    public async Task ArchiveAsync(Guid id, CancellationToken ct = default)
    {
        var existing = await _goalRepository.GetByIdAsync(id, ct)
            ?? throw new KeyNotFoundException($"Goal '{id}' was not found.");

        var archived = new Goal
        {
            Id = existing.Id,
            Name = existing.Name,
            Description = existing.Description,
            Why = existing.Why,
            LifeArea = existing.LifeArea,
            Horizon = existing.Horizon,
            WeeklyHoursTarget = existing.WeeklyHoursTarget,
            Priority = existing.Priority,
            IsActive = false,
            CreatedAt = existing.CreatedAt,
            CompletedAt = existing.CompletedAt
        };

        await _goalRepository.UpdateAsync(archived, ct);
        await PublishGoalEventAsync(EventType.GoalUpdated, archived.Id, _timeProvider.GetUtcNow(), ct);
    }

    public async Task CompleteAsync(Guid id, CancellationToken ct = default)
    {
        var existing = await _goalRepository.GetByIdAsync(id, ct)
            ?? throw new KeyNotFoundException($"Goal '{id}' was not found.");

        var now = _timeProvider.GetUtcNow();
        var completed = new Goal
        {
            Id = existing.Id,
            Name = existing.Name,
            Description = existing.Description,
            Why = existing.Why,
            LifeArea = existing.LifeArea,
            Horizon = existing.Horizon,
            WeeklyHoursTarget = existing.WeeklyHoursTarget,
            Priority = existing.Priority,
            IsActive = false,
            CreatedAt = existing.CreatedAt,
            CompletedAt = now
        };

        await _goalRepository.UpdateAsync(completed, ct);
        await PublishGoalEventAsync(EventType.GoalCompleted, completed.Id, now, ct);
    }

    public Task DeleteAsync(Guid id, CancellationToken ct = default) =>
        _goalRepository.DeleteAsync(id, ct);

    private Task PublishGoalEventAsync(
        EventType eventType,
        Guid goalId,
        DateTimeOffset timestamp,
        CancellationToken ct) =>
        _eventBus.PublishAsync(
            ActivityEvent.Create(
                eventType,
                EventSource,
                EventPayload.Empty.With("goalId", goalId.ToString()),
                timestamp: timestamp),
            ct);

    private static (string Name, string Why, string Description) ValidateAndNormalize(Goal goal)
    {
        ArgumentNullException.ThrowIfNull(goal);

        var trimmedName = (goal.Name ?? string.Empty).Trim();
        if (trimmedName.Length == 0 || trimmedName.Length > MaxNameLength)
        {
            throw new ArgumentException(
                $"Goal name must be between 1 and {MaxNameLength} characters.",
                nameof(goal));
        }

        var trimmedWhy = (goal.Why ?? string.Empty).Trim();
        if (trimmedWhy.Length > MaxWhyLength)
        {
            throw new ArgumentException(
                $"Goal why must be at most {MaxWhyLength} characters.",
                nameof(goal));
        }

        var trimmedDescription = (goal.Description ?? string.Empty).Trim();

        if (goal.WeeklyHoursTarget is double target &&
            (double.IsNaN(target) || double.IsInfinity(target) || target < MinWeeklyHoursTarget || target > MaxWeeklyHoursTarget))
        {
            throw new ArgumentOutOfRangeException(
                nameof(goal),
                goal.WeeklyHoursTarget,
                $"Weekly hours target must be between {MinWeeklyHoursTarget} and {MaxWeeklyHoursTarget}.");
        }

        if (goal.Priority < MinPriority || goal.Priority > MaxPriority)
        {
            throw new ArgumentOutOfRangeException(
                nameof(goal),
                goal.Priority,
                $"Priority must be between {MinPriority} and {MaxPriority}.");
        }

        if (!Enum.IsDefined(goal.LifeArea))
        {
            throw new ArgumentOutOfRangeException(nameof(goal), goal.LifeArea, "Life area is invalid.");
        }

        if (!Enum.IsDefined(goal.Horizon))
        {
            throw new ArgumentOutOfRangeException(nameof(goal), goal.Horizon, "Goal horizon is invalid.");
        }

        return (trimmedName, trimmedWhy, trimmedDescription);
    }
}
