using System.Globalization;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;

namespace Zoe.Application.Services;

public sealed class ReflectionService : IReflectionService
{
    public const int MaxTextLength = 8000;

    private readonly IReflectionRepository _repository;
    private readonly IEventBus _eventBus;
    private readonly TimeProvider _timeProvider;

    public ReflectionService(
        IReflectionRepository repository,
        IEventBus eventBus,
        TimeProvider timeProvider)
    {
        _repository = repository;
        _eventBus = eventBus;
        _timeProvider = timeProvider;
    }

    public async Task<Reflection> SaveAsync(
        DateOnly localDate,
        ReflectionKind kind,
        string text,
        string? prompt = null,
        string? draft = null,
        Guid? commitmentId = null,
        CancellationToken ct = default)
    {
        var trimmed = ValidateText(text, nameof(text));
        var now = _timeProvider.GetUtcNow();

        var reflection = new Reflection
        {
            LocalDate = localDate,
            Kind = kind,
            Prompt = prompt,
            Text = trimmed,
            Draft = draft,
            CommitmentId = commitmentId,
            CreatedAt = now,
            UpdatedAt = now
        };

        await _repository.AddAsync(reflection, ct);
        await PublishEventAsync(reflection, deleted: false, now, ct);

        return reflection;
    }

    public async Task<Reflection> EditAsync(
        Guid id,
        string newText,
        CancellationToken ct = default)
    {
        var trimmed = ValidateText(newText, nameof(newText));
        var existing = await _repository.GetByIdAsync(id, ct)
            ?? throw new KeyNotFoundException($"Reflection '{id}' was not found.");

        var now = _timeProvider.GetUtcNow();
        var updated = new Reflection
        {
            Id = existing.Id,
            LocalDate = existing.LocalDate,
            Kind = existing.Kind,
            Prompt = existing.Prompt,
            Text = trimmed,
            Draft = existing.Draft,
            CommitmentId = existing.CommitmentId,
            CreatedAt = existing.CreatedAt,
            UpdatedAt = now
        };

        await _repository.UpdateAsync(updated, ct);
        await PublishEventAsync(updated, deleted: false, now, ct);

        return updated;
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var existing = await _repository.GetByIdAsync(id, ct);
        if (existing is null)
        {
            return;
        }

        await _repository.DeleteAsync(id, ct);
        await PublishEventAsync(existing, deleted: true, _timeProvider.GetUtcNow(), ct);
    }

    private static string ValidateText(string text, string paramName)
    {
        var trimmed = text?.Trim() ?? string.Empty;
        if (trimmed.Length is < 1 or > MaxTextLength)
        {
            throw new ArgumentException(
                $"Reflection text must be between 1 and {MaxTextLength} characters after trimming.",
                paramName);
        }

        return trimmed;
    }

    private Task PublishEventAsync(
        Reflection reflection,
        bool deleted,
        DateTimeOffset timestamp,
        CancellationToken ct)
    {
        var payload = new Dictionary<string, string>
        {
            ["reflectionId"] = reflection.Id.ToString(),
            ["kind"] = reflection.Kind.ToString(),
            ["localDate"] = reflection.LocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        };

        if (deleted)
        {
            payload["deleted"] = "true";
        }

        return _eventBus.PublishAsync(
            ActivityEvent.Create(
                EventType.UserReflection,
                nameof(ReflectionService),
                EventPayload.FromDictionary(payload),
                timestamp: timestamp),
            ct);
    }
}
