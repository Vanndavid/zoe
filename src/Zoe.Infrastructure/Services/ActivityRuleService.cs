using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.ActivityRules;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Infrastructure.Services;

/// <summary>
/// Edits activity classification rules. After every change it drops the classifier's cache and
/// rebuilds the last <see cref="RelabelDays"/> days of stored spans in the background, so stats and
/// the timeline use the new rules for recent history too.
/// </summary>
public sealed class ActivityRuleService : IActivityRuleService
{
    public const int RelabelDays = 30;
    public const int MaxAppPatternLength = 256;
    public const int MaxTitlePatternLength = 512;

    private readonly IClassificationRuleRepository _repository;
    private readonly IActivityClassifier _classifier;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _clock;
    private readonly ILogger<ActivityRuleService> _logger;
    private readonly object _relabelLock = new();
    private Task _relabel = Task.CompletedTask;

    public ActivityRuleService(
        IClassificationRuleRepository repository,
        IActivityClassifier classifier,
        IServiceScopeFactory scopeFactory,
        TimeProvider clock,
        ILogger<ActivityRuleService> logger)
    {
        _repository = repository;
        _classifier = classifier;
        _scopeFactory = scopeFactory;
        _clock = clock;
        _logger = logger;
    }

    public async Task<IReadOnlyList<ClassificationRule>> GetAllAsync(CancellationToken ct = default)
    {
        // Loading the classifier seeds the default rules on first run.
        await _classifier.WarmUpAsync(ct);
        return await _repository.GetAllAsync(ct);
    }

    public async Task<ClassificationRule> AddAsync(
        string? appPattern,
        string? titlePattern,
        ActivityCategory category,
        Guid? goalId,
        RuleSource source = RuleSource.User,
        CancellationToken ct = default)
    {
        var (app, title) = Validate(appPattern, titlePattern, category);
        var existing = await GetAllAsync(ct);

        var rule = new ClassificationRule
        {
            // New rules go first, so what the user just said wins over older and seeded rules.
            Order = existing.Count == 0 ? 0 : existing.Min(r => r.Order) - 1,
            AppPattern = app,
            TitlePattern = title,
            Category = category,
            GoalId = goalId,
            Source = source,
            CreatedAt = _clock.GetUtcNow()
        };

        await _repository.AddAsync(rule, ct);
        await _repository.ReorderAsync([rule.Id, .. existing.Select(r => r.Id)], ct);
        RulesChanged();

        return (await _repository.GetAllAsync(ct)).First(r => r.Id == rule.Id);
    }

    public async Task<ClassificationRule> UpdateAsync(
        Guid id,
        string? appPattern,
        string? titlePattern,
        ActivityCategory category,
        Guid? goalId,
        CancellationToken ct = default)
    {
        var (app, title) = Validate(appPattern, titlePattern, category);
        var existing = (await _repository.GetAllAsync(ct)).FirstOrDefault(rule => rule.Id == id)
            ?? throw new KeyNotFoundException($"Classification rule {id} was not found.");

        var updated = new ClassificationRule
        {
            Id = existing.Id,
            Order = existing.Order,
            AppPattern = app,
            TitlePattern = title,
            Category = category,
            GoalId = goalId,
            // A seeded rule the user has edited is now theirs.
            Source = existing.Source == RuleSource.Seed ? RuleSource.User : existing.Source,
            CreatedAt = existing.CreatedAt
        };

        await _repository.UpdateAsync(updated, ct);
        RulesChanged();
        return updated;
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await _repository.DeleteAsync(id, ct);
        RulesChanged();
    }

    public async Task MoveAsync(Guid id, int offset, CancellationToken ct = default)
    {
        var ids = (await _repository.GetAllAsync(ct)).Select(rule => rule.Id).ToList();
        var index = ids.IndexOf(id);
        var target = index + Math.Sign(offset);
        if (index < 0 || offset == 0 || target < 0 || target >= ids.Count)
        {
            return;
        }

        (ids[index], ids[target]) = (ids[target], ids[index]);
        await _repository.ReorderAsync(ids, ct);
        RulesChanged();
    }

    public Task WhenRelabelledAsync()
    {
        lock (_relabelLock)
        {
            return _relabel;
        }
    }

    public static (string? App, string? Title) Validate(
        string? appPattern,
        string? titlePattern,
        ActivityCategory category)
    {
        var app = string.IsNullOrWhiteSpace(appPattern) ? null : appPattern.Trim();
        var title = string.IsNullOrWhiteSpace(titlePattern) ? null : titlePattern.Trim();

        if (app is null && title is null)
        {
            throw new ArgumentException("A rule needs an app, a title pattern, or both.");
        }

        if (app is { Length: > MaxAppPatternLength })
        {
            throw new ArgumentException($"The app name can be at most {MaxAppPatternLength} characters.");
        }

        if (title is { Length: > MaxTitlePatternLength })
        {
            throw new ArgumentException($"The title pattern can be at most {MaxTitlePatternLength} characters.");
        }

        if (!ActivityClassifier.IsValidTitlePattern(title, out var error))
        {
            throw new ArgumentException(error);
        }

        if (!Enum.IsDefined(category))
        {
            throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown category.");
        }

        return (app, title);
    }

    private void RulesChanged()
    {
        _classifier.Invalidate();

        lock (_relabelLock)
        {
            var previous = _relabel;
            _relabel = Task.Run(() => RelabelAfterAsync(previous));
        }
    }

    private async Task RelabelAfterAsync(Task previous)
    {
        await previous;

        try
        {
            var today = LocalDay.Today(_clock);
            await using var scope = _scopeFactory.CreateAsyncScope();
            var spanService = scope.ServiceProvider.GetRequiredService<ISpanService>();
            await spanService.RebuildAsync(today.AddDays(-RelabelDays), today);
            _logger.LogInformation("Relabelled spans for the last {Days} days after a rule change", RelabelDays);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Couldn't relabel spans after a rule change");
        }
    }
}
