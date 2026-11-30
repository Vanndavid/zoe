using Zoe.Application.Interfaces;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services.Reviews;

/// <summary>
/// Fires the <c>review.period.ready</c> prompt for the previous month on the 1st of each month
/// (or during its 3-day catch-up window), unless a monthly reflection for that period already exists.
/// </summary>
public sealed class MonthlyReviewCheckInHandler : ICheckInHandler
{
    private readonly IReflectionRepository _reflections;
    private readonly IPromptService _prompts;

    public MonthlyReviewCheckInHandler(
        IReflectionRepository reflections,
        IPromptService prompts)
    {
        _reflections = reflections ?? throw new ArgumentNullException(nameof(reflections));
        _prompts = prompts ?? throw new ArgumentNullException(nameof(prompts));
    }

    public CheckInKind Kind => CheckInKind.Monthly;

    public async Task RunAsync(DateOnly localDate, CancellationToken ct = default)
    {
        var periodStart = PeriodReviewService.PreviousPeriodStart(PeriodKind.Monthly, localDate);
        var existing = await _reflections.GetRangeAsync(periodStart, periodStart, ReflectionKind.Monthly, ct);
        if (existing.Count > 0)
        {
            return;
        }

        await _prompts.ShowAsync(PeriodReviewPrompts.BuildReadyPrompt(PeriodKind.Monthly, periodStart), ct);
    }
}

/// <summary>
/// Fires the <c>review.period.ready</c> prompt for the previous quarter on 1 Jan, Apr, Jul, or Oct
/// (or during its 3-day catch-up window), unless a quarterly reflection for that period already exists.
/// </summary>
public sealed class QuarterlyReviewCheckInHandler : ICheckInHandler
{
    private readonly IReflectionRepository _reflections;
    private readonly IPromptService _prompts;

    public QuarterlyReviewCheckInHandler(
        IReflectionRepository reflections,
        IPromptService prompts)
    {
        _reflections = reflections ?? throw new ArgumentNullException(nameof(reflections));
        _prompts = prompts ?? throw new ArgumentNullException(nameof(prompts));
    }

    public CheckInKind Kind => CheckInKind.Quarterly;

    public async Task RunAsync(DateOnly localDate, CancellationToken ct = default)
    {
        var periodStart = PeriodReviewService.PreviousPeriodStart(PeriodKind.Quarterly, localDate);
        var existing = await _reflections.GetRangeAsync(periodStart, periodStart, ReflectionKind.Quarterly, ct);
        if (existing.Count > 0)
        {
            return;
        }

        await _prompts.ShowAsync(PeriodReviewPrompts.BuildReadyPrompt(PeriodKind.Quarterly, periodStart), ct);
    }
}
