using System.Globalization;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.CheckIns;

namespace Zoe.Application.Services.Reviews;

/// <summary>
/// Prompt kind, button ids, reference encoding, and copy for monthly/quarterly life reviews
/// (see CONTRIBUTING.md → Prompt kinds).
/// </summary>
public static class PeriodReviewPrompts
{
    public const string ReadyKind = "review.period.ready";
    public const string OpenButton = "open";
    public const string LaterButton = "later";

    public const string OpenLabel = "Open review";
    public const string LaterLabel = "Later";

    public static string FormatReference(PeriodKind kind, DateOnly periodStart)
    {
        var normalized = PeriodReviewService.NormalizePeriodStart(kind, periodStart);
        var prefix = kind == PeriodKind.Quarterly ? "quarterly" : "monthly";
        return $"{prefix}:{CheckInPrompts.FormatDate(normalized)}";
    }

    public static bool TryParseReference(string? referenceId, out PeriodKind kind, out DateOnly periodStart)
    {
        kind = PeriodKind.Monthly;
        periodStart = default;

        if (string.IsNullOrWhiteSpace(referenceId))
        {
            return false;
        }

        var trimmed = referenceId.Trim();
        var colonIndex = trimmed.IndexOf(':');
        if (colonIndex > 0)
        {
            var prefix = trimmed[..colonIndex];
            var datePart = trimmed[(colonIndex + 1)..];
            if (!CheckInPrompts.TryParseDate(datePart, out var parsed))
            {
                return false;
            }

            if (string.Equals(prefix, "monthly", StringComparison.OrdinalIgnoreCase))
            {
                kind = PeriodKind.Monthly;
                periodStart = PeriodReviewService.NormalizePeriodStart(kind, parsed);
                return true;
            }

            if (string.Equals(prefix, "quarterly", StringComparison.OrdinalIgnoreCase))
            {
                kind = PeriodKind.Quarterly;
                periodStart = PeriodReviewService.NormalizePeriodStart(kind, parsed);
                return true;
            }

            return false;
        }

        if (CheckInPrompts.TryParseDate(trimmed, out var bareDate))
        {
            kind = PeriodKind.Monthly;
            periodStart = PeriodReviewService.NormalizePeriodStart(kind, bareDate);
            return true;
        }

        return false;
    }

    public static string GetTitle(PeriodKind kind) =>
        kind == PeriodKind.Quarterly ? "Quarterly review" : "Monthly review";

    public static string GetPeriodLabel(PeriodKind kind, DateOnly periodStart)
    {
        var normalized = PeriodReviewService.NormalizePeriodStart(kind, periodStart);
        if (kind == PeriodKind.Quarterly)
        {
            var quarter = ((normalized.Month - 1) / 3) + 1;
            var end = normalized.AddMonths(2);
            return $"Q{quarter} {normalized.Year} ({normalized.ToString("MMM", CultureInfo.InvariantCulture)}–{end.ToString("MMM", CultureInfo.InvariantCulture)})";
        }

        return normalized.ToString("MMMM yyyy", CultureInfo.InvariantCulture);
    }

    public static PromptRequest BuildReadyPrompt(PeriodKind kind, DateOnly periodStart)
    {
        var label = GetPeriodLabel(kind, periodStart);
        return new PromptRequest(
            Kind: ReadyKind,
            ReferenceId: FormatReference(kind, periodStart),
            Title: GetTitle(kind),
            BodyLines: [$"Your {label} review is ready."],
            Buttons:
            [
                new PromptButton(OpenButton, OpenLabel),
                new PromptButton(LaterButton, LaterLabel)
            ]);
    }
}
