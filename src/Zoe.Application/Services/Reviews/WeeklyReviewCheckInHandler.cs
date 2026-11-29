using Zoe.Application.Interfaces;
using Zoe.Application.Time;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services.Reviews;

/// <summary>
/// Fires the <c>review.weekly.ready</c> prompt when the weekly review schedule triggers, unless a
/// weekly reflection for that Monday-to-Sunday week already exists.
/// </summary>
public sealed class WeeklyReviewCheckInHandler : ICheckInHandler
{
    private readonly IReflectionRepository _reflections;
    private readonly IPromptService _prompts;

    public WeeklyReviewCheckInHandler(
        IReflectionRepository reflections,
        IPromptService prompts)
    {
        _reflections = reflections ?? throw new ArgumentNullException(nameof(reflections));
        _prompts = prompts ?? throw new ArgumentNullException(nameof(prompts));
    }

    public CheckInKind Kind => CheckInKind.Weekly;

    public async Task RunAsync(DateOnly localDate, CancellationToken ct = default)
    {
        var weekStart = LocalDay.WeekStart(localDate);
        var existing = await _reflections.GetRangeAsync(weekStart, weekStart, ReflectionKind.Weekly, ct);
        if (existing.Count > 0)
        {
            return;
        }

        await _prompts.ShowAsync(WeeklyReviewPrompts.BuildReadyPrompt(weekStart), ct);
    }
}
