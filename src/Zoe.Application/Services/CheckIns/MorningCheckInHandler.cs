using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services.CheckIns;

/// <summary>
/// Morning check-in: asks for the one thing that matters today, unless today already has one.
/// </summary>
public sealed class MorningCheckInHandler : ICheckInHandler
{
    private readonly ICommitmentRepository _commitments;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IPromptService _prompts;

    public MorningCheckInHandler(
        ICommitmentRepository commitments,
        ISettingsRepository settingsRepository,
        IPromptService prompts)
    {
        _commitments = commitments;
        _settingsRepository = settingsRepository;
        _prompts = prompts;
    }

    public CheckInKind Kind => CheckInKind.Morning;

    public async Task RunAsync(DateOnly localDate, CancellationToken ct = default)
    {
        var today = await _commitments.GetForDateAsync(localDate, ct);
        if (today.Any(commitment => CheckInPrompts.IsMorningCommitment(commitment, localDate)))
        {
            return;
        }

        await _prompts.ShowAsync(await BuildPromptAsync(localDate, ct), ct);
    }

    // Kept separate so #16 (yesterday's follow-up) and #27 (Claude-written text) can change it.
    public async Task<PromptRequest> BuildPromptAsync(DateOnly localDate, CancellationToken ct = default)
    {
        var settings = await _settingsRepository.GetAsync(ct) ?? new UserSettings();
        var body = new List<string>();

        var outcomeLine = await BuildPreviousOutcomeLineAsync(settings, localDate, ct);
        if (outcomeLine is not null)
        {
            body.Add(outcomeLine);
        }

        body.Add("What's the one thing today?");

        return new PromptRequest(
            Kind: CheckInPrompts.MorningKind,
            ReferenceId: CheckInPrompts.FormatDate(localDate),
            Title: "Good morning",
            BodyLines: body,
            Buttons:
            [
                new PromptButton(CheckInPrompts.CommitButton, "Commit"),
                new PromptButton(CheckInPrompts.SkipButton, "Skip today")
            ],
            TextBoxPlaceholder: "One thing, in a few words");
    }

    private async Task<string?> BuildPreviousOutcomeLineAsync(
        UserSettings settings,
        DateOnly localDate,
        CancellationToken ct)
    {
        if (CheckInSchedule.PreviousCheckInDay(settings, localDate) is not { } previousDay)
        {
            return null;
        }

        var resolved = (await _commitments.GetForDateAsync(previousDay, ct))
            .Where(commitment => commitment.Status != CommitmentStatus.Open)
            .OrderByDescending(commitment => CheckInPrompts.IsMorningCommitment(commitment, previousDay))
            .ThenBy(commitment => commitment.CreatedAt)
            .FirstOrDefault();

        if (resolved is null)
        {
            return null;
        }

        var label = previousDay == localDate.AddDays(-1) ? "Yesterday" : previousDay.DayOfWeek.ToString();
        return $"{label}: {CheckInPrompts.StatusWord(resolved.Status)} — {resolved.Text}";
    }
}
