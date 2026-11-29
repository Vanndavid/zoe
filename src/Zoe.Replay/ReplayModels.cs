using Zoe.AI.Interfaces;
using Zoe.Domain.Entities;

namespace Zoe.Replay;

public sealed class ReplayOptions
{
    public required string EventsPath { get; init; }

    public required DateOnly From { get; init; }

    public required DateOnly To { get; init; }

    public string? OutputDirectory { get; init; }

    public string? CompareDirectory { get; init; }

    public bool CallClaude { get; init; }

    public TimeZoneInfo? TimeZone { get; init; }

    public string? Password { get; init; }

    /// <summary>
    /// Optional replacement classification rules applied after importing the export and before replaying.
    /// </summary>
    public IReadOnlyList<ClassificationRule>? ClassificationRulesOverride { get; init; }

    /// <summary>
    /// Optional hook to adjust the temporary replay database after import and before stepping through days.
    /// </summary>
    public Func<IServiceProvider, CancellationToken, Task>? ConfigureDatabaseAsync { get; init; }

    /// <summary>
    /// Optional LLM client used when <see cref="CallClaude"/> is true (primarily for testing).
    /// </summary>
    public ILlmClient? LlmClientOverride { get; init; }
}

public sealed record ReplayResult(
    DateOnly From,
    DateOnly To,
    string TimeZone,
    bool CalledClaude,
    IReadOnlyList<ReplayDayResult> Days);

public sealed record ReplayDayResult(
    DateOnly Date,
    string TimeZone,
    double ActiveMinutes,
    double IdleMinutes,
    IReadOnlyList<ReplayCategoryTotal> Categories,
    IReadOnlyList<ReplaySpan> Spans,
    IReadOnlyList<ReplayNudge> Nudges,
    ReplayPrompt DailyReflectionPrompt);

public sealed record ReplayCategoryTotal(
    string Category,
    double Minutes);

public sealed record ReplaySpan(
    DateTimeOffset Start,
    DateTimeOffset End,
    double DurationMinutes,
    string Kind,
    string? Application,
    string? WindowTitle,
    string? Category,
    Guid? GoalId);

public sealed record ReplayNudge(
    DateTimeOffset Timestamp,
    string Action,
    double Confidence,
    double DistractionScore,
    IReadOnlyList<string> TriggeredRules,
    IReadOnlyList<string> Evidence,
    string? ActiveApplication,
    string? ActiveCategory,
    ReplayPrompt Prompt);

public sealed record ReplayPrompt(
    string Job,
    string Effort,
    string StablePrefix,
    string Prompt,
    string? ResponseText = null,
    bool? UsedFallback = null);

public sealed record ReplayComparison(
    double CategoryThresholdMinutes,
    IReadOnlyList<CategoryMinuteDiff> CategoryDiffs,
    int BaselineTotalNudges,
    int CurrentTotalNudges,
    IReadOnlyList<DayNudgeCountDiff> NudgeCountDiffs,
    IReadOnlyList<PromptTextDiff> PromptDiffs)
{
    public int TotalNudgeDelta => CurrentTotalNudges - BaselineTotalNudges;

    public bool HasDifferences =>
        CategoryDiffs.Count > 0 ||
        TotalNudgeDelta != 0 ||
        NudgeCountDiffs.Count > 0 ||
        PromptDiffs.Count > 0;
}

public sealed record CategoryMinuteDiff(
    DateOnly Date,
    string Category,
    double BaselineMinutes,
    double CurrentMinutes,
    double DeltaMinutes);

public sealed record DayNudgeCountDiff(
    DateOnly Date,
    int BaselineCount,
    int CurrentCount,
    int Delta);

public sealed record PromptTextDiff(
    DateOnly Date,
    string Kind,
    string Label,
    string ChangeKind,
    string? BaselineStablePrefix,
    string? CurrentStablePrefix,
    string? BaselinePrompt,
    string? CurrentPrompt);
