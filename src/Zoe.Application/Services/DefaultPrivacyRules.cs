using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services;

public static class DefaultPrivacyRules
{
    private static readonly DateTimeOffset SeedTimestamp = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static IReadOnlyList<PrivacyRule> Seed { get; } =
    [
        new PrivacyRule
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111101"),
            Kind = PrivacyRuleKind.App,
            Pattern = "1Password",
            CreatedAt = SeedTimestamp
        },
        new PrivacyRule
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111102"),
            Kind = PrivacyRuleKind.App,
            Pattern = "KeePass",
            CreatedAt = SeedTimestamp
        },
        new PrivacyRule
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111103"),
            Kind = PrivacyRuleKind.App,
            Pattern = "KeePassXC",
            CreatedAt = SeedTimestamp
        },
        new PrivacyRule
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111104"),
            Kind = PrivacyRuleKind.App,
            Pattern = "Bitwarden",
            CreatedAt = SeedTimestamp
        },
        new PrivacyRule
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111105"),
            Kind = PrivacyRuleKind.TitleContains,
            Pattern = "InPrivate",
            CreatedAt = SeedTimestamp
        },
        new PrivacyRule
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111106"),
            Kind = PrivacyRuleKind.TitleContains,
            Pattern = "Incognito",
            CreatedAt = SeedTimestamp
        },
        new PrivacyRule
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111107"),
            Kind = PrivacyRuleKind.TitleContains,
            Pattern = "Private Browsing",
            CreatedAt = SeedTimestamp
        }
    ];
}
