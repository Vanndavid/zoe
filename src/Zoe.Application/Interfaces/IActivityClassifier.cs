using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Interfaces;

public sealed record Classification(ActivityCategory Category, Guid? GoalId, Guid? RuleId);

public interface IActivityClassifier
{
    Classification Classify(string application, string? windowTitle);

    Task WarmUpAsync(CancellationToken ct = default);

    void Invalidate();
}

public interface IClassificationRuleRepository
{
    // Ordered by Order.
    Task<IReadOnlyList<ClassificationRule>> GetAllAsync(CancellationToken ct = default);

    Task AddAsync(ClassificationRule rule, CancellationToken ct = default);

    Task UpdateAsync(ClassificationRule rule, CancellationToken ct = default);

    Task DeleteAsync(Guid id, CancellationToken ct = default);

    Task ReorderAsync(IReadOnlyList<Guid> idsInOrder, CancellationToken ct = default);
}

/// <summary>
/// Edits classification rules for the Settings tab. After every change it drops the classifier's
/// cache and relabels the last 30 days of stored spans in the background.
/// </summary>
public interface IActivityRuleService
{
    Task<IReadOnlyList<ClassificationRule>> GetAllAsync(CancellationToken ct = default);

    Task<ClassificationRule> AddAsync(
        string? appPattern,
        string? titlePattern,
        ActivityCategory category,
        Guid? goalId,
        RuleSource source = RuleSource.User,
        CancellationToken ct = default);

    Task<ClassificationRule> UpdateAsync(
        Guid id,
        string? appPattern,
        string? titlePattern,
        ActivityCategory category,
        Guid? goalId,
        CancellationToken ct = default);

    Task DeleteAsync(Guid id, CancellationToken ct = default);

    // Moves a rule one place earlier (-1) or later (+1).
    Task MoveAsync(Guid id, int offset, CancellationToken ct = default);

    // Completes when the most recently started relabelling has finished.
    Task WhenRelabelledAsync();
}
