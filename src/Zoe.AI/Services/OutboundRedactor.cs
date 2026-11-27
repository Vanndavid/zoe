using System.Text.RegularExpressions;
using Zoe.AI.Interfaces;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.AI.Services;

public sealed partial class OutboundRedactor : IOutboundRedactor
{
    private const string EmailPlaceholder = "[email]";
    private const string NumberPlaceholder = "[number]";
    private const string PrivatePlaceholder = PrivacyFilter.PrivatePlaceholder;

    private readonly IPrivacyRuleRepository? _ruleRepository;
    private readonly IReadOnlyList<PrivacyRule>? _fixedRules;

    public OutboundRedactor(IPrivacyRuleRepository ruleRepository)
    {
        _ruleRepository = ruleRepository;
    }

    public OutboundRedactor(IReadOnlyList<PrivacyRule> rules)
    {
        _fixedRules = rules;
    }

    public static OutboundRedactor CreateDefault() => new(DefaultPrivacyRules.Seed);

    public LlmRequest Redact(LlmRequest request) =>
        request with
        {
            StablePrefix = RedactText(request.StablePrefix),
            Prompt = RedactText(request.Prompt)
        };

    public string RedactText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var result = EmailRegex().Replace(text, EmailPlaceholder);
        result = DigitRunOrProtectedTokenRegex().Replace(result, static match =>
            match.Groups["protected"].Success ? match.Value : NumberPlaceholder);
        result = RedactPrivacyRules(result);

        return result;
    }

    private string RedactPrivacyRules(string text)
    {
        var rules = GetRules();
        if (rules.Count == 0)
        {
            return text;
        }

        var result = text;

        foreach (var rule in rules.OrderByDescending(r => r.Pattern.Length))
        {
            var pattern = rule.Pattern.Trim();
            if (pattern.Length == 0)
            {
                continue;
            }

            switch (rule.Kind)
            {
                case PrivacyRuleKind.TitleContains:
                    result = Regex.Replace(
                        result,
                        Regex.Escape(pattern),
                        PrivatePlaceholder,
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    break;

                case PrivacyRuleKind.App:
                    var basePattern = pattern.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        ? pattern[..^4]
                        : pattern;
                    if (basePattern.Length == 0)
                    {
                        continue;
                    }

                    var appPattern = $@"(?<![\p{{L}}\p{{N}}_]){Regex.Escape(basePattern)}(?:\.exe)?(?![\p{{L}}\p{{N}}_])";
                    result = Regex.Replace(
                        result,
                        appPattern,
                        PrivatePlaceholder,
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    break;
            }
        }

        return result;
    }

    private IReadOnlyList<PrivacyRule> GetRules() =>
        _fixedRules ?? _ruleRepository?.GetAll() ?? DefaultPrivacyRules.Seed;

    [GeneratedRegex(
        @"(?<![A-Za-z0-9._%+\-])[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}(?![A-Za-z0-9._%+\-])",
        RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();

    // Matches ISO dates (yyyy-MM-dd) and clock times (HH:mm or HH:mm:ss) first so they survive untouched;
    // any other run of 7 or more digits allowing single spaces or dashes between them becomes [number].
    [GeneratedRegex(
        @"(?<protected>(?<!\d)(?:19|20)\d{2}-(?:0[1-9]|1[0-2])-(?:0[1-9]|[12]\d|3[01])(?![\d\-])|(?<!\d)(?:[01]?\d|2[0-3]):[0-5]\d(?::[0-5]\d)?(?!\d))|(?<!\d)\d(?:[ \-]?\d){6,}(?!\d)",
        RegexOptions.CultureInvariant)]
    private static partial Regex DigitRunOrProtectedTokenRegex();
}
