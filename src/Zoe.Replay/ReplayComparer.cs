using System.Globalization;
using System.Text;

namespace Zoe.Replay;

/// <summary>
/// Compares two replay outputs and reports category minute shifts (> 5 minutes by default),
/// nudge count differences, and changed prompt text.
/// </summary>
public static class ReplayComparer
{
    public const double DefaultCategoryDiffThresholdMinutes = 5.0;

    public static async Task<ReplayComparison> CompareDirectoriesAsync(
        string baselineDirectory,
        string currentDirectory,
        double categoryThresholdMinutes = DefaultCategoryDiffThresholdMinutes,
        CancellationToken ct = default)
    {
        var baseline = await ReplayStorage.ReadDirectoryAsync(baselineDirectory, ct);
        var current = await ReplayStorage.ReadDirectoryAsync(currentDirectory, ct);
        return Compare(baseline, current, categoryThresholdMinutes);
    }

    public static ReplayComparison Compare(
        ReplayResult baseline,
        ReplayResult current,
        double categoryThresholdMinutes = DefaultCategoryDiffThresholdMinutes)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(current);

        var baselineByDate = baseline.Days.ToDictionary(d => d.Date);
        var currentByDate = current.Days.ToDictionary(d => d.Date);
        var allDates = baselineByDate.Keys.Union(currentByDate.Keys).OrderBy(d => d).ToList();

        var categoryDiffs = new List<CategoryMinuteDiff>();
        var nudgeCountDiffs = new List<DayNudgeCountDiff>();
        var promptDiffs = new List<PromptTextDiff>();

        foreach (var date in allDates)
        {
            baselineByDate.TryGetValue(date, out var baseDay);
            currentByDate.TryGetValue(date, out var currDay);

            CompareCategories(date, baseDay, currDay, categoryThresholdMinutes, categoryDiffs);
            CompareNudgeCounts(date, baseDay, currDay, nudgeCountDiffs);
            ComparePrompts(date, baseDay, currDay, promptDiffs);
        }

        return new ReplayComparison(
            CategoryThresholdMinutes: categoryThresholdMinutes,
            CategoryDiffs: categoryDiffs,
            BaselineTotalNudges: baseline.Days.Sum(d => d.Nudges.Count),
            CurrentTotalNudges: current.Days.Sum(d => d.Nudges.Count),
            NudgeCountDiffs: nudgeCountDiffs,
            PromptDiffs: promptDiffs);
    }

    public static string FormatReport(ReplayComparison comparison)
    {
        ArgumentNullException.ThrowIfNull(comparison);

        var sb = new StringBuilder();
        if (!comparison.HasDifferences)
        {
            AppendLine(sb, "No differences detected.");
            return sb.ToString();
        }

        AppendLine(
            sb,
            string.Format(
                CultureInfo.InvariantCulture,
                "### Category minute differences (> {0:0.##}m)",
                comparison.CategoryThresholdMinutes));
        AppendLine(sb);
        if (comparison.CategoryDiffs.Count == 0)
        {
            AppendLine(sb, "- None.");
        }
        else
        {
            AppendLine(sb, "| Date | Category | Baseline | Current | Delta |");
            AppendLine(sb, "|---|---|---:|---:|---:|");
            foreach (var diff in comparison.CategoryDiffs)
            {
                var sign = diff.DeltaMinutes > 0 ? "+" : string.Empty;
                AppendLine(
                    sb,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "| {0} | {1} | {2:0.##}m | {3:0.##}m | {4}{5:0.##}m |",
                        diff.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        diff.Category,
                        diff.BaselineMinutes,
                        diff.CurrentMinutes,
                        sign,
                        diff.DeltaMinutes));
            }
        }

        AppendLine(sb);
        AppendLine(sb, "### Nudge count differences");
        AppendLine(sb);
        var totalSign = comparison.TotalNudgeDelta > 0 ? "+" : string.Empty;
        AppendLine(
            sb,
            string.Format(
                CultureInfo.InvariantCulture,
                "- Total nudges: {0} -> {1} ({2}{3})",
                comparison.BaselineTotalNudges,
                comparison.CurrentTotalNudges,
                totalSign,
                comparison.TotalNudgeDelta));

        foreach (var dayDiff in comparison.NudgeCountDiffs)
        {
            var daySign = dayDiff.Delta > 0 ? "+" : string.Empty;
            AppendLine(
                sb,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "- {0}: {1} -> {2} ({3}{4})",
                    dayDiff.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    dayDiff.BaselineCount,
                    dayDiff.CurrentCount,
                    daySign,
                    dayDiff.Delta));
        }

        AppendLine(sb);
        AppendLine(sb, "### Changed prompts");
        AppendLine(sb);
        if (comparison.PromptDiffs.Count == 0)
        {
            AppendLine(sb, "- None.");
        }
        else
        {
            foreach (var diff in comparison.PromptDiffs)
            {
                AppendLine(
                    sb,
                    $"- **{diff.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}** `{diff.Kind}` (`{diff.Label}`): {diff.ChangeKind}");

                if (!string.Equals(diff.BaselineStablePrefix, diff.CurrentStablePrefix, StringComparison.Ordinal))
                {
                    AppendLineDiffPreview(sb, "StablePrefix", diff.BaselineStablePrefix, diff.CurrentStablePrefix);
                }

                if (!string.Equals(diff.BaselinePrompt, diff.CurrentPrompt, StringComparison.Ordinal))
                {
                    AppendLineDiffPreview(sb, "Prompt", diff.BaselinePrompt, diff.CurrentPrompt);
                }
            }
        }

        return sb.ToString();
    }

    private static void CompareCategories(
        DateOnly date,
        ReplayDayResult? baseDay,
        ReplayDayResult? currDay,
        double thresholdMinutes,
        List<CategoryMinuteDiff> diffs)
    {
        var baseMap = baseDay?.Categories.ToDictionary(c => c.Category, c => c.Minutes, StringComparer.Ordinal)
            ?? new Dictionary<string, double>(StringComparer.Ordinal);
        var currMap = currDay?.Categories.ToDictionary(c => c.Category, c => c.Minutes, StringComparer.Ordinal)
            ?? new Dictionary<string, double>(StringComparer.Ordinal);

        var categories = baseMap.Keys.Union(currMap.Keys, StringComparer.Ordinal)
            .OrderBy(c => c, StringComparer.Ordinal);

        foreach (var category in categories)
        {
            var baseMinutes = baseMap.GetValueOrDefault(category);
            var currMinutes = currMap.GetValueOrDefault(category);
            var delta = Math.Round(currMinutes - baseMinutes, 2, MidpointRounding.AwayFromZero);

            if (Math.Abs(delta) > thresholdMinutes)
            {
                diffs.Add(new CategoryMinuteDiff(date, category, baseMinutes, currMinutes, delta));
            }
        }
    }

    private static void CompareNudgeCounts(
        DateOnly date,
        ReplayDayResult? baseDay,
        ReplayDayResult? currDay,
        List<DayNudgeCountDiff> diffs)
    {
        var baseCount = baseDay?.Nudges.Count ?? 0;
        var currCount = currDay?.Nudges.Count ?? 0;
        if (baseCount != currCount)
        {
            diffs.Add(new DayNudgeCountDiff(date, baseCount, currCount, currCount - baseCount));
        }
    }

    private static void ComparePrompts(
        DateOnly date,
        ReplayDayResult? baseDay,
        ReplayDayResult? currDay,
        List<PromptTextDiff> diffs)
    {
        var baseReflection = baseDay?.DailyReflectionPrompt;
        var currReflection = currDay?.DailyReflectionPrompt;

        if (!PromptsEqual(baseReflection, currReflection))
        {
            var changeKind = baseReflection is null
                ? "Added"
                : currReflection is null
                    ? "Removed"
                    : "Modified";

            diffs.Add(new PromptTextDiff(
                Date: date,
                Kind: "DailyReflection",
                Label: "daily-reflection",
                ChangeKind: changeKind,
                BaselineStablePrefix: baseReflection?.StablePrefix,
                CurrentStablePrefix: currReflection?.StablePrefix,
                BaselinePrompt: baseReflection?.Prompt,
                CurrentPrompt: currReflection?.Prompt));
        }

        var baseNudges = (baseDay?.Nudges ?? Array.Empty<ReplayNudge>())
            .ToDictionary(n => n.Timestamp);
        var currNudges = (currDay?.Nudges ?? Array.Empty<ReplayNudge>())
            .ToDictionary(n => n.Timestamp);

        var timestamps = baseNudges.Keys.Union(currNudges.Keys).OrderBy(t => t);
        foreach (var ts in timestamps)
        {
            baseNudges.TryGetValue(ts, out var baseNudge);
            currNudges.TryGetValue(ts, out var currNudge);

            var basePrompt = baseNudge?.Prompt;
            var currPrompt = currNudge?.Prompt;
            if (PromptsEqual(basePrompt, currPrompt))
            {
                continue;
            }

            var changeKind = basePrompt is null
                ? "Added"
                : currPrompt is null
                    ? "Removed"
                    : "Modified";

            diffs.Add(new PromptTextDiff(
                Date: date,
                Kind: "Nudge",
                Label: $"nudge@{ts.ToString("HH:mm", CultureInfo.InvariantCulture)}",
                ChangeKind: changeKind,
                BaselineStablePrefix: basePrompt?.StablePrefix,
                CurrentStablePrefix: currPrompt?.StablePrefix,
                BaselinePrompt: basePrompt?.Prompt,
                CurrentPrompt: currPrompt?.Prompt));
        }
    }

    private static bool PromptsEqual(ReplayPrompt? left, ReplayPrompt? right)
    {
        if (left is null && right is null)
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        return string.Equals(left.StablePrefix, right.StablePrefix, StringComparison.Ordinal) &&
               string.Equals(left.Prompt, right.Prompt, StringComparison.Ordinal);
    }

    private static void AppendLineDiffPreview(StringBuilder sb, string section, string? baseline, string? current)
    {
        var baseLines = SplitLines(baseline);
        var currLines = SplitLines(current);

        var removed = baseLines.Except(currLines, StringComparer.Ordinal).Take(4).ToList();
        var added = currLines.Except(baseLines, StringComparer.Ordinal).Take(4).ToList();

        if (removed.Count == 0 && added.Count == 0)
        {
            AppendLine(sb, $"  - {section} text changed.");
            return;
        }

        foreach (var line in removed)
        {
            AppendLine(sb, $"  - `-{section}:` {line}");
        }

        foreach (var line in added)
        {
            AppendLine(sb, $"  - `+{section}:` {line}");
        }
    }

    private static IReadOnlyList<string> SplitLines(string? text) =>
        string.IsNullOrEmpty(text)
            ? Array.Empty<string>()
            : text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

    private static void AppendLine(StringBuilder sb, string? line = null)
    {
        if (!string.IsNullOrEmpty(line))
        {
            sb.Append(line);
        }

        sb.Append('\n');
    }
}
