using Zoe.Application.Interfaces;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;

namespace Zoe.Application.Services.ActivityRules;

/// <summary>
/// Applies a user's classification correction for a span, either as a one-off override or as a new
/// top-priority classification rule, rebuilds affected spans, and publishes
/// <see cref="EventType.ClassificationCorrected"/>.
/// </summary>
public sealed class ClassificationCorrectionService : IClassificationCorrectionService
{
    public const int RelabelDays = 30;
    public const int MaxTitleFragmentLength = 512;

    private readonly ISpanOverrideRepository _overrideRepository;
    private readonly IClassificationRuleRepository _ruleRepository;
    private readonly IActivityClassifier _classifier;
    private readonly ISpanService _spanService;
    private readonly IEventBus _eventBus;
    private readonly TimeProvider _clock;

    public ClassificationCorrectionService(
        ISpanOverrideRepository overrideRepository,
        IClassificationRuleRepository ruleRepository,
        IActivityClassifier classifier,
        ISpanService spanService,
        IEventBus eventBus,
        TimeProvider? clock = null)
    {
        _overrideRepository = overrideRepository ?? throw new ArgumentNullException(nameof(overrideRepository));
        _ruleRepository = ruleRepository ?? throw new ArgumentNullException(nameof(ruleRepository));
        _classifier = classifier ?? throw new ArgumentNullException(nameof(classifier));
        _spanService = spanService ?? throw new ArgumentNullException(nameof(spanService));
        _eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
        _clock = clock ?? TimeProvider.System;
    }

    public async Task CorrectAsync(
        ActivitySpan span,
        ActivityCategory category,
        Guid? goalId,
        CorrectionScope scope,
        string? titleFragment = null,
        string origin = "today-view",
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(span);

        if (span.Kind != SpanKind.Active)
        {
            throw new ArgumentException("Only active spans can be corrected.", nameof(span));
        }

        if (string.IsNullOrWhiteSpace(span.Application))
        {
            throw new ArgumentException("An active span must have an application name to be corrected.", nameof(span));
        }

        if (!Enum.IsDefined(category))
        {
            throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown category.");
        }

        if (!Enum.IsDefined(scope))
        {
            throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown correction scope.");
        }

        var application = span.Application.Trim();
        var effectiveOrigin = string.IsNullOrWhiteSpace(origin) ? "today-view" : origin.Trim();
        var now = _clock.GetUtcNow();

        switch (scope)
        {
            case CorrectionScope.ThisSpan:
                await _overrideRepository.UpsertAsync(
                    new SpanOverride
                    {
                        SpanStart = span.Start,
                        Application = application,
                        Category = category,
                        GoalId = goalId,
                        UpdatedAt = now
                    },
                    ct);
                await _spanService.RebuildAsync(span.LocalDate, span.LocalDate, ct);
                break;

            case CorrectionScope.App:
                await AddTopRuleAndRelabelAsync(application, titlePattern: null, category, goalId, now, ct);
                break;

            case CorrectionScope.TitleContains:
                var trimmedFragment = string.IsNullOrWhiteSpace(titleFragment) ? null : titleFragment.Trim();
                if (trimmedFragment is null)
                {
                    throw new ArgumentException(
                        "A title fragment is required when correcting by title.",
                        nameof(titleFragment));
                }

                if (trimmedFragment.Length > MaxTitleFragmentLength)
                {
                    throw new ArgumentException(
                        $"The title fragment can be at most {MaxTitleFragmentLength} characters.",
                        nameof(titleFragment));
                }

                if (!ActivityClassifier.IsValidTitlePattern(trimmedFragment, out var patternError))
                {
                    throw new ArgumentException(patternError, nameof(titleFragment));
                }

                await AddTopRuleAndRelabelAsync(application, trimmedFragment, category, goalId, now, ct);
                break;
        }

        var fromCategory = string.IsNullOrWhiteSpace(span.Category)
            ? ActivityCategory.Unclassified.ToString()
            : span.Category;

        var correctionEvent = ActivityEvent.Create(
            EventType.ClassificationCorrected,
            nameof(ClassificationCorrectionService),
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["scope"] = scope.ToString(),
                ["fromCategory"] = fromCategory,
                ["toCategory"] = category.ToString(),
                ["goalId"] = goalId?.ToString() ?? string.Empty,
                ["origin"] = effectiveOrigin
            }),
            timestamp: now);

        await _eventBus.PublishAsync(correctionEvent, ct);
    }

    private async Task AddTopRuleAndRelabelAsync(
        string application,
        string? titlePattern,
        ActivityCategory category,
        Guid? goalId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        // Ensure seeded rules exist before ordering so the correction rule stays ahead of them.
        await _classifier.WarmUpAsync(ct);
        var existing = await _ruleRepository.GetAllAsync(ct);

        var rule = new ClassificationRule
        {
            Order = 0,
            AppPattern = application,
            TitlePattern = titlePattern,
            Category = category,
            GoalId = goalId,
            Source = RuleSource.Correction,
            CreatedAt = now
        };

        await _ruleRepository.AddAsync(rule, ct);
        await _ruleRepository.ReorderAsync([rule.Id, .. existing.Select(existingRule => existingRule.Id)], ct);
        _classifier.Invalidate();

        var today = LocalDay.Today(_clock);
        await _spanService.RebuildAsync(today.AddDays(-(RelabelDays - 1)), today, ct);
    }
}
