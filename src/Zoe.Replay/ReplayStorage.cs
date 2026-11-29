using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zoe.Replay;

/// <summary>
/// Writes and reads replay output folders (<c>day-YYYY-MM-DD.json</c> and <c>summary.md</c>)
/// with deterministic formatting and LF line endings.
/// </summary>
public static class ReplayStorage
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string DayFileName(DateOnly date) =>
        $"day-{date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.json";

    public static async Task WriteAsync(
        string outputDirectory,
        ReplayResult result,
        ReplayComparison? comparison = null,
        string? comparedAgainst = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        ArgumentNullException.ThrowIfNull(result);

        Directory.CreateDirectory(outputDirectory);

        foreach (var day in result.Days)
        {
            var dayPath = Path.Combine(outputDirectory, DayFileName(day.Date));
            var json = NormalizeNewlines(JsonSerializer.Serialize(day, JsonOptions)) + "\n";
            await File.WriteAllTextAsync(dayPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);
        }

        var summaryPath = Path.Combine(outputDirectory, "summary.md");
        var summary = FormatSummaryMarkdown(result, comparison, comparedAgainst);
        await File.WriteAllTextAsync(summaryPath, summary, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);
    }

    public static async Task<ReplayResult> ReadDirectoryAsync(string directory, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        if (!Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException($"Replay output directory not found: '{directory}'.");
        }

        var dayFiles = Directory.GetFiles(directory, "day-*.json")
            .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal)
            .ToList();

        if (dayFiles.Count == 0)
        {
            throw new InvalidDataException($"No 'day-YYYY-MM-DD.json' files found in '{directory}'.");
        }

        var days = new List<ReplayDayResult>(dayFiles.Count);
        foreach (var path in dayFiles)
        {
            var json = await File.ReadAllTextAsync(path, ct);
            var day = JsonSerializer.Deserialize<ReplayDayResult>(json, JsonOptions)
                ?? throw new InvalidDataException($"Could not deserialize replay day file '{path}'.");
            days.Add(day);
        }

        days.Sort((a, b) => a.Date.CompareTo(b.Date));

        var calledClaude = days.Any(day =>
            day.DailyReflectionPrompt.ResponseText is not null ||
            day.Nudges.Any(nudge => nudge.Prompt.ResponseText is not null));

        return new ReplayResult(
            From: days[0].Date,
            To: days[^1].Date,
            TimeZone: days[0].TimeZone,
            CalledClaude: calledClaude,
            Days: days);
    }

    public static string FormatSummaryMarkdown(
        ReplayResult result,
        ReplayComparison? comparison = null,
        string? comparedAgainst = null)
    {
        var sb = new StringBuilder();
        AppendLine(sb, "# Zoe Replay Summary");
        AppendLine(sb);
        AppendLine(sb, $"- **Period:** {result.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} to {result.To.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} ({result.Days.Count} day(s))");
        AppendLine(sb, $"- **Time zone:** `{result.TimeZone}`");
        AppendLine(sb, $"- **Claude calls:** {(result.CalledClaude ? "enabled" : "disabled (prompts only)")}");

        var totalActive = result.Days.Sum(d => d.ActiveMinutes);
        var totalIdle = result.Days.Sum(d => d.IdleMinutes);
        var totalNudges = result.Days.Sum(d => d.Nudges.Count);

        AppendLine(sb, $"- **Total active:** {FormatMinutes(totalActive)}");
        AppendLine(sb, $"- **Total idle:** {FormatMinutes(totalIdle)}");
        AppendLine(sb, $"- **Total nudges:** {totalNudges}");
        AppendLine(sb);

        var categoryTotals = result.Days
            .SelectMany(d => d.Categories)
            .GroupBy(c => c.Category, StringComparer.Ordinal)
            .Select(g => (Category: g.Key, Minutes: Math.Round(g.Sum(x => x.Minutes), 2, MidpointRounding.AwayFromZero)))
            .OrderByDescending(x => x.Minutes)
            .ThenBy(x => x.Category, StringComparer.Ordinal)
            .ToList();

        AppendLine(sb, "## Category Totals");
        AppendLine(sb);
        if (categoryTotals.Count == 0)
        {
            AppendLine(sb, "_No active spans recorded._");
        }
        else
        {
            AppendLine(sb, "| Category | Time |");
            AppendLine(sb, "|---|---:|");
            foreach (var (category, minutes) in categoryTotals)
            {
                AppendLine(sb, $"| {category} | {FormatMinutes(minutes)} |");
            }
        }

        AppendLine(sb);
        AppendLine(sb, "## Daily Breakdown");
        AppendLine(sb);
        AppendLine(sb, "| Date | Active | Idle | Nudges | Categories |");
        AppendLine(sb, "|---|---:|---:|---:|---|");
        foreach (var day in result.Days)
        {
            var catText = day.Categories.Count == 0
                ? "—"
                : string.Join(", ", day.Categories.Select(c => $"{c.Category} {FormatMinutes(c.Minutes)}"));
            AppendLine(
                sb,
                $"| {day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} | {FormatMinutes(day.ActiveMinutes)} | {FormatMinutes(day.IdleMinutes)} | {day.Nudges.Count} | {catText} |");
        }

        AppendLine(sb);
        AppendLine(sb, "## Nudges");
        AppendLine(sb);
        if (totalNudges == 0)
        {
            AppendLine(sb, "_No nudges fired during work hours._");
        }
        else
        {
            foreach (var day in result.Days.Where(d => d.Nudges.Count > 0))
            {
                AppendLine(sb, $"### {day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
                AppendLine(sb);
                foreach (var nudge in day.Nudges)
                {
                    var rules = nudge.TriggeredRules.Count == 0 ? "none" : string.Join(", ", nudge.TriggeredRules);
                    var app = nudge.ActiveApplication ?? "Unknown";
                    var cat = nudge.ActiveCategory ?? "Unclassified";
                    AppendLine(
                        sb,
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "- **{0}** — `{1}` (score {2:0.##}, app `{3}`, category `{4}`, rules: {5})",
                            nudge.Timestamp.ToString("HH:mm", CultureInfo.InvariantCulture),
                            nudge.Action,
                            nudge.DistractionScore,
                            app,
                            cat,
                            rules));
                }

                AppendLine(sb);
            }
        }

        if (comparison is not null)
        {
            var heading = string.IsNullOrWhiteSpace(comparedAgainst)
                ? "## Comparison"
                : $"## Comparison vs `{comparedAgainst}`";
            AppendLine(sb, heading);
            AppendLine(sb);
            AppendLine(sb, ReplayComparer.FormatReport(comparison).TrimEnd('\n'));
        }

        return sb.ToString();
    }

    internal static string FormatMinutes(double minutes)
    {
        if (minutes <= 0)
        {
            return "0m";
        }

        var rounded = (int)Math.Round(minutes, MidpointRounding.AwayFromZero);
        if (rounded <= 0)
        {
            return "<1m";
        }

        var hours = rounded / 60;
        var remainder = rounded % 60;
        if (hours == 0)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}m", remainder);
        }

        return remainder == 0
            ? string.Format(CultureInfo.InvariantCulture, "{0}h", hours)
            : string.Format(CultureInfo.InvariantCulture, "{0}h {1}m", hours, remainder);
    }

    private static void AppendLine(StringBuilder sb, string? line = null)
    {
        if (!string.IsNullOrEmpty(line))
        {
            sb.Append(line);
        }

        sb.Append('\n');
    }

    private static string NormalizeNewlines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
}
