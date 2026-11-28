using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services.Spans;

/// <summary>
/// A span prepared for display in the Today view after merging consecutive spans
/// that share the same kind, application and category.
/// </summary>
public sealed record DisplaySpan(
    DateTimeOffset Start,
    DateTimeOffset End,
    TimeSpan Duration,
    SpanKind Kind,
    string? Application,
    string? WindowTitle,
    ActivityCategory Category,
    Guid? GoalId,
    int MergedCount,
    IReadOnlyList<ActivitySpan>? SourceSpans = null);

/// <summary>
/// Merges consecutive spans with the same kind, application (case-insensitive) and category
/// for display only. Underlying stored spans are left untouched.
/// </summary>
public static class DisplaySpanMerger
{
    public static IReadOnlyList<DisplaySpan> Merge(IReadOnlyList<ActivitySpan> spans)
    {
        ArgumentNullException.ThrowIfNull(spans);

        if (spans.Count == 0)
        {
            return Array.Empty<DisplaySpan>();
        }

        var ordered = spans
            .Where(span => span.Duration > TimeSpan.Zero)
            .OrderBy(span => span.Start)
            .ToList();

        if (ordered.Count == 0)
        {
            return Array.Empty<DisplaySpan>();
        }

        var merged = new List<DisplaySpan>();
        var sourceGroups = new List<List<ActivitySpan>>();

        foreach (var span in ordered)
        {
            var isIdle = span.Kind == SpanKind.Idle;
            var category = isIdle ? ActivityCategory.Unclassified : ActivityCategories.Of(span);
            var title = isIdle ? null : NormalizeTitle(span.WindowTitle);

            if (merged.Count > 0 && CanMerge(merged[^1], span, category))
            {
                var current = merged[^1];
                var earliestStart = span.Start < current.Start ? span.Start : current.Start;
                var latestEnd = span.End > current.End ? span.End : current.End;
                sourceGroups[^1].Add(span);
                merged[^1] = current with
                {
                    Start = earliestStart,
                    End = latestEnd,
                    Duration = current.Duration + span.Duration,
                    WindowTitle = title ?? current.WindowTitle,
                    GoalId = isIdle ? null : (span.GoalId ?? current.GoalId),
                    MergedCount = current.MergedCount + 1
                };
            }
            else
            {
                var group = new List<ActivitySpan> { span };
                sourceGroups.Add(group);
                merged.Add(new DisplaySpan(
                    Start: span.Start,
                    End: span.End,
                    Duration: span.Duration,
                    Kind: span.Kind,
                    Application: isIdle ? null : span.Application,
                    WindowTitle: title,
                    Category: category,
                    GoalId: isIdle ? null : span.GoalId,
                    MergedCount: 1,
                    SourceSpans: group));
            }
        }

        return merged;
    }

    private static bool CanMerge(DisplaySpan current, ActivitySpan next, ActivityCategory nextCategory)
    {
        if (current.Kind != next.Kind)
        {
            return false;
        }

        if (current.Kind == SpanKind.Idle)
        {
            return true;
        }

        return current.Category == nextCategory &&
               string.Equals(current.Application, next.Application, StringComparison.OrdinalIgnoreCase);
    }

    private static string? NormalizeTitle(string? title) =>
        string.IsNullOrWhiteSpace(title) ? null : title.Trim();
}
