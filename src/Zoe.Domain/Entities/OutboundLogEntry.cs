namespace Zoe.Domain.Entities;

public sealed class OutboundLogEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public DateTimeOffset At { get; init; }

    public string Job { get; init; } = string.Empty;

    public string? Model { get; init; }

    public string StablePrefix { get; init; } = string.Empty;

    public string Prompt { get; init; } = string.Empty;

    public string? ResponseText { get; init; }

    public int? InputTokens { get; init; }

    public int? OutputTokens { get; init; }

    public int? CacheReadTokens { get; init; }

    public int? CacheWriteTokens { get; init; }

    public decimal? CostUsd { get; init; }

    public bool IsFallback { get; init; }
}
