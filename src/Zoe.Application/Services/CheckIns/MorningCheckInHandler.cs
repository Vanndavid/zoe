using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services.CheckIns;

/// <summary>
/// Morning check-in: after two silent check-in days lowers the ask to one line; otherwise follows up
/// on open commitments from the previous check-in day (within 3 days) before asking for today's one thing.
/// </summary>
public sealed class MorningCheckInHandler : ICheckInHandler
{
    private const int MaxFollowUpAgeDays = 3;

    private readonly ICommitmentRepository _commitments;
    private readonly ISettingsRepository _settingsRepository;
    private readonly ICheckInDayService _checkInDays;
    private readonly IPromptService _prompts;
    private readonly IMorningCheckInSummaryService? _summaryService;

    public MorningCheckInHandler(
        ICommitmentRepository commitments,
        ISettingsRepository settingsRepository,
        ICheckInDayService checkInDays,
        IPromptService prompts,
        IMorningCheckInSummaryService? summaryService = null)
    {
        _commitments = commitments;
        _settingsRepository = settingsRepository;
        _checkInDays = checkInDays;
        _prompts = prompts;
        _summaryService = summaryService;
    }

    public CheckInKind Kind => CheckInKind.Morning;

    public async Task RunAsync(DateOnly localDate, CancellationToken ct = default)
    {
        var settings = await _settingsRepository.GetAsync(ct) ?? new UserSettings();

        if (await HasTwoSilentPreviousDaysAsync(settings, localDate, ct))
        {
            await _prompts.ShowAsync(BuildOneLinePrompt(localDate), ct);
            return;
        }

        await ShowPreviousDayFollowUpsAsync(settings, localDate, ct);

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
        IReadOnlyList<string>? claudeBody = null;

        if (_summaryService is not null &&
            CheckInSchedule.PreviousCheckInDay(settings, localDate) is { } previousDay)
        {
            claudeBody = await _summaryService.BuildYesterdaySummaryAsync(previousDay, ct);
        }

        IReadOnlyList<string> body;
        if (claudeBody is { Count: > 0 })
        {
            body = claudeBody;
        }
        else
        {
            var fixedBody = new List<string>();
            var outcomeLine = await BuildPreviousOutcomeLineAsync(settings, localDate, ct);
            if (outcomeLine is not null)
            {
                fixedBody.Add(outcomeLine);
            }

            fixedBody.Add("What's the one thing today?");
            body = fixedBody;
        }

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

    public static PromptRequest BuildOneLinePrompt(DateOnly localDate) =>
        new(
            Kind: CheckInPrompts.OneLineKind,
            ReferenceId: CheckInPrompts.FormatDate(localDate),
            Title: "Just one line?",
            BodyLines: [CheckInPrompts.OneLinePromptText],
            Buttons:
            [
                new PromptButton(CheckInPrompts.SendButton, "Send")
            ],
            TextBoxPlaceholder: "One line about yesterday...");

    private async Task<bool> HasTwoSilentPreviousDaysAsync(
        UserSettings settings,
        DateOnly localDate,
        CancellationToken ct)
    {
        if (CheckInSchedule.PreviousCheckInDay(settings, localDate) is not { } previousDay ||
            CheckInSchedule.PreviousCheckInDay(settings, previousDay) is not { } twoBack)
        {
            return false;
        }

        return await _checkInDays.GetStatusAsync(previousDay, ct) == CheckInDayStatus.Silent &&
               await _checkInDays.GetStatusAsync(twoBack, ct) == CheckInDayStatus.Silent;
    }

    private async Task ShowPreviousDayFollowUpsAsync(
        UserSettings settings,
        DateOnly localDate,
        CancellationToken ct)
    {
        if (CheckInSchedule.PreviousCheckInDay(settings, localDate) is not { } previousDay)
        {
            return;
        }

        if (localDate.DayNumber - previousDay.DayNumber > MaxFollowUpAgeDays)
        {
            return;
        }

        var previousCommitments = await _commitments.GetForDateAsync(previousDay, ct);
        foreach (var commitment in previousCommitments.Where(c => c.Status == CommitmentStatus.Open))
        {
            await _prompts.ShowAsync(
                EveningCheckInHandler.BuildOutcomePrompt(
                    commitment,
                    title: "Good morning",
                    question: "Yesterday's one thing — did it happen?"),
                ct);
        }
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
