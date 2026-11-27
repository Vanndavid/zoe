using Zoe.Domain.Enums;

namespace Zoe.Domain.Entities;

public sealed class PrivacyRule
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public PrivacyRuleKind Kind { get; init; }

    public string Pattern { get; init; } = string.Empty;

    public DateTimeOffset CreatedAt { get; init; }
}
