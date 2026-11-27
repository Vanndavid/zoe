using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services.ActivityRules;

/// <summary>
/// The one place that decides what category an activity is in and which goal it serves, from the
/// user's editable <see cref="ClassificationRule"/>s. It also labels spans.
/// </summary>
public sealed class ActivityClassifier : IActivityClassifier, ISpanLabeler
{
    public const string RegexPrefix = "re:";

    public static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(50);

    private static readonly Classification Unclassified = new(ActivityCategory.Unclassified, null, null);

    private readonly IClassificationRuleRepository _repository;
    private readonly TimeProvider _clock;
    private readonly ILogger<ActivityClassifier> _logger;
    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private volatile CompiledRule[]? _rules;
    private int _version;

    public ActivityClassifier(
        IClassificationRuleRepository repository,
        TimeProvider? clock = null,
        ILogger<ActivityClassifier>? logger = null)
    {
        _repository = repository;
        _clock = clock ?? TimeProvider.System;
        _logger = logger ?? NullLogger<ActivityClassifier>.Instance;
    }

    public Classification Classify(string application, string? windowTitle)
    {
        // Normally warmed up at startup; otherwise load on first use, off any UI thread.
        var rules = _rules ?? Task.Run(() => LoadAsync(CancellationToken.None)).GetAwaiter().GetResult();

        foreach (var rule in rules)
        {
            if (rule.Matches(application, windowTitle, _logger))
            {
                return new Classification(rule.Category, rule.GoalId, rule.Id);
            }
        }

        return Unclassified;
    }

    public SpanLabel Label(string application, string? windowTitle)
    {
        var classification = Classify(application, windowTitle);
        return new SpanLabel(classification.Category.ToString(), classification.GoalId);
    }

    public async Task WarmUpAsync(CancellationToken ct = default) => await LoadAsync(ct);

    public void Invalidate()
    {
        Interlocked.Increment(ref _version);
        _rules = null;
    }

    /// <summary>
    /// True when a pattern is usable: plain text, or a regex after "re:" that compiles.
    /// </summary>
    public static bool IsValidTitlePattern(string? titlePattern, out string? error)
    {
        error = null;
        if (titlePattern is null || !titlePattern.StartsWith(RegexPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var expression = titlePattern[RegexPrefix.Length..];
        if (expression.Length == 0)
        {
            error = "Write a regular expression after \"re:\".";
            return false;
        }

        try
        {
            _ = new Regex(expression, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
            return true;
        }
        catch (ArgumentException ex)
        {
            error = $"The regular expression isn't valid: {ex.Message}";
            return false;
        }
    }

    private async Task<CompiledRule[]> LoadAsync(CancellationToken ct)
    {
        await _loadLock.WaitAsync(ct);
        try
        {
            var current = _rules;
            if (current is not null)
            {
                return current;
            }

            var version = Volatile.Read(ref _version);
            var rules = await _repository.GetAllAsync(ct);
            if (rules.Count == 0)
            {
                foreach (var rule in DefaultClassificationRules.Create(_clock.GetUtcNow()))
                {
                    await _repository.AddAsync(rule, ct);
                }

                rules = await _repository.GetAllAsync(ct);
                _logger.LogInformation("Seeded {Count} activity classification rules", rules.Count);
            }

            var compiled = rules
                .OrderBy(rule => rule.Order)
                .Select(CompiledRule.From)
                .ToArray();

            // An Invalidate() during the load means these rules may be stale; return them but don't cache.
            if (Volatile.Read(ref _version) == version)
            {
                _rules = compiled;
            }

            return compiled;
        }
        finally
        {
            _loadLock.Release();
        }
    }

    private sealed class CompiledRule
    {
        private CompiledRule(ClassificationRule rule, string? app, string? title, Regex? regex, bool isBroken)
        {
            Id = rule.Id;
            Category = rule.Category;
            GoalId = rule.GoalId;
            App = app;
            Title = title;
            Regex = regex;
            IsBroken = isBroken;
        }

        public Guid Id { get; }
        public ActivityCategory Category { get; }
        public Guid? GoalId { get; }
        private string? App { get; }
        private string? Title { get; }
        private Regex? Regex { get; }
        private bool IsBroken { get; }

        public static CompiledRule From(ClassificationRule rule)
        {
            var app = string.IsNullOrWhiteSpace(rule.AppPattern) ? null : rule.AppPattern.Trim();
            var title = string.IsNullOrWhiteSpace(rule.TitlePattern) ? null : rule.TitlePattern.Trim();

            Regex? regex = null;
            var isBroken = app is null && title is null; // A rule needs at least one pattern.
            if (title is not null && title.StartsWith(RegexPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (IsValidTitlePattern(title, out _))
                {
                    regex = new Regex(
                        title[RegexPrefix.Length..],
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                        RegexTimeout);
                }
                else
                {
                    isBroken = true;
                }
            }

            return new CompiledRule(rule, app, title, regex, isBroken);
        }

        public bool Matches(string application, string? windowTitle, ILogger logger)
        {
            if (IsBroken)
            {
                return false;
            }

            if (App is not null && !string.Equals(App, application, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (Title is null)
            {
                return true;
            }

            if (string.IsNullOrEmpty(windowTitle))
            {
                return false;
            }

            if (Regex is null)
            {
                return windowTitle.Contains(Title, StringComparison.OrdinalIgnoreCase);
            }

            try
            {
                return Regex.IsMatch(windowTitle);
            }
            catch (RegexMatchTimeoutException)
            {
                // Titles are personal, so only the rule is logged.
                logger.LogDebug("Classification rule {RuleId} timed out; treating it as no match", Id);
                return false;
            }
        }
    }
}
