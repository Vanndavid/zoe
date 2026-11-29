using System.Globalization;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services.CheckIns;

/// <summary>
/// Prompt kinds and button ids for the daily check-in (see CONTRIBUTING.md → Prompt kinds).
/// </summary>
public static class CheckInPrompts
{
    public const string MorningKind = "checkin.morning";
    public const string MorningSuggestKind = "checkin.morning.suggest";
    public const string EveningKind = "checkin.evening";
    public const string EveningNoneKind = "checkin.evening.none";
    public const string OneLineKind = "checkin.oneline";

    public const string CommitButton = "commit";
    public const string SkipButton = "skip";
    public const string UseButton = "use";
    public const string KeepButton = "keep";
    public const string KeptButton = "kept";
    public const string PartialButton = "partial";
    public const string MissedButton = "missed";
    public const string MovedButton = "moved";
    public const string WrongButton = "wrong";
    public const string NotNowButton = "notnow";
    public const string SendButton = "send";

    public const string OneLinePromptText = "Just one line about yesterday?";

    public static bool IsCheckInPromptKind(string? kind) =>
        kind is MorningKind or EveningKind or EveningNoneKind or OneLineKind;

    private const string DateFormat = "yyyy-MM-dd";

    public static string FormatDate(DateOnly date) => date.ToString(DateFormat, CultureInfo.InvariantCulture);

    public static bool TryParseDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(value, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    // Today's morning commitment is the one for that date set by the morning check-in or by hand.
    public static bool IsMorningCommitment(Commitment commitment, DateOnly date) =>
        commitment.LocalDate == date &&
        commitment.Source is CommitmentSource.MorningCheckIn or CommitmentSource.Manual;

    public static string StatusWord(CommitmentStatus status) => status switch
    {
        CommitmentStatus.Open => "open",
        CommitmentStatus.Kept => "kept",
        CommitmentStatus.Partial => "partly",
        CommitmentStatus.Missed => "missed",
        CommitmentStatus.Renegotiated => "moved",
        CommitmentStatus.NoAnswer => "no answer",
        _ => status.ToString().ToLowerInvariant()
    };
}
