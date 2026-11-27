using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services;

public sealed class PrivacyFilter : IPrivacyFilter
{
    public const string PrivatePlaceholder = "[private]";

    private readonly IPrivacyRuleRepository? _ruleRepository;
    private readonly IReadOnlyList<PrivacyRule>? _fixedRules;

    public PrivacyFilter(IPrivacyRuleRepository ruleRepository)
    {
        _ruleRepository = ruleRepository;
    }

    public PrivacyFilter(IReadOnlyList<PrivacyRule> rules)
    {
        _fixedRules = rules;
    }

    public static PrivacyFilter CreateDefault() => new(DefaultPrivacyRules.Seed);

    public bool IsExcluded(string application, string? windowTitle)
    {
        var rules = GetRules();
        var normalizedApp = NormalizeAppName(application);

        foreach (var rule in rules)
        {
            var pattern = rule.Pattern.Trim();
            if (pattern.Length == 0)
            {
                continue;
            }

            switch (rule.Kind)
            {
                case PrivacyRuleKind.App:
                    if (normalizedApp.Length > 0 &&
                        string.Equals(normalizedApp, NormalizeAppName(pattern), StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    break;

                case PrivacyRuleKind.TitleContains:
                    if (!string.IsNullOrEmpty(windowTitle) &&
                        windowTitle.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    break;
            }
        }

        return false;
    }

    public string Describe(string application, string? windowTitle)
    {
        if (IsExcluded(application, windowTitle))
        {
            return PrivatePlaceholder;
        }

        var hasApp = !string.IsNullOrWhiteSpace(application);
        var hasTitle = !string.IsNullOrWhiteSpace(windowTitle);

        return (hasApp, hasTitle) switch
        {
            (true, true) => $"{application} — {windowTitle}",
            (true, false) => application,
            (false, true) => windowTitle!,
            _ => string.Empty
        };
    }

    private IReadOnlyList<PrivacyRule> GetRules() =>
        _fixedRules ?? _ruleRepository?.GetAll() ?? DefaultPrivacyRules.Seed;

    private static string NormalizeAppName(string value)
    {
        var trimmed = value.Trim();
        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^4]
            : trimmed;
    }
}
