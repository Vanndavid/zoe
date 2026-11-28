using Zoe.Application.Interfaces;

namespace Zoe.Application.Services.CheckIns;

/// <summary>
/// Formats streak and kept-rate summaries for the tray tooltip and Check-ins tab header.
/// </summary>
public static class TrayStreakFormatter
{
    public static string? Format(StreakInfo streak)
    {
        ArgumentNullException.ThrowIfNull(streak);

        if (streak.Days <= 0)
        {
            return null;
        }

        var baseText = streak.Days == 1
            ? "Streak 1 day"
            : $"Streak {streak.Days} days";

        return streak.AtRisk
            ? $"{baseText} — check in today to keep it"
            : baseText;
    }

    public static string FormatHeader(StreakInfo streak, KeptRate last7Days, KeptRate last30Days)
    {
        ArgumentNullException.ThrowIfNull(streak);
        ArgumentNullException.ThrowIfNull(last7Days);
        ArgumentNullException.ThrowIfNull(last30Days);

        var streakText = streak.Days == 1
            ? "Streak: 1 day"
            : $"Streak: {streak.Days} days";

        if (streak.Days > 0 && streak.AtRisk)
        {
            streakText += " (at risk)";
        }

        return $"{streakText} · Kept (7 days): {FormatPercent(last7Days)} · (30 days): {FormatPercent(last30Days)}";
    }

    private static string FormatPercent(KeptRate rate) =>
        rate.Resolved == 0
            ? "—"
            : $"{Math.Round(rate.Rate * 100d, MidpointRounding.AwayFromZero):0}%";
}
