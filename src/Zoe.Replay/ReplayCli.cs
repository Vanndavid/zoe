using System.Globalization;

namespace Zoe.Replay;

/// <summary>
/// Command-line entry point for <c>zoe replay</c>.
/// </summary>
public static class ReplayCli
{
    public const string Usage =
        "Usage: dotnet run --project src/Zoe.Host -- replay " +
        "--events <export.json> --from <YYYY-MM-DD> --to <YYYY-MM-DD> --out <dir> " +
        "[--compare <dir>] [--call-claude] [--tz <timezone-id>] [--password <password>]";

    public static bool TryParseArgs(string[] args, out ReplayOptions? options, out string? error, out bool showHelp)
    {
        options = null;
        error = null;
        showHelp = false;

        string? eventsPath = null;
        string? fromRaw = null;
        string? toRaw = null;
        string? outDir = null;
        string? compareDir = null;
        string? tzRaw = null;
        string? password = null;
        var callClaude = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "--help":
                case "-h":
                    showHelp = true;
                    return true;

                case "--call-claude":
                    callClaude = true;
                    break;

                case "--events":
                    if (!TryReadValue(args, ref i, arg, out eventsPath, out error)) return false;
                    break;

                case "--from":
                    if (!TryReadValue(args, ref i, arg, out fromRaw, out error)) return false;
                    break;

                case "--to":
                    if (!TryReadValue(args, ref i, arg, out toRaw, out error)) return false;
                    break;

                case "--out":
                    if (!TryReadValue(args, ref i, arg, out outDir, out error)) return false;
                    break;

                case "--compare":
                    if (!TryReadValue(args, ref i, arg, out compareDir, out error)) return false;
                    break;

                case "--tz":
                    if (!TryReadValue(args, ref i, arg, out tzRaw, out error)) return false;
                    break;

                case "--password":
                    if (!TryReadValue(args, ref i, arg, out password, out error)) return false;
                    break;

                default:
                    error = $"Unknown option: '{arg}'.";
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(eventsPath))
        {
            error = "Missing required option --events <export.json>.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(fromRaw) ||
            !DateOnly.TryParseExact(fromRaw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from))
        {
            error = "Missing or invalid --from <YYYY-MM-DD>.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(toRaw) ||
            !DateOnly.TryParseExact(toRaw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to))
        {
            error = "Missing or invalid --to <YYYY-MM-DD>.";
            return false;
        }

        if (to < from)
        {
            error = $"--to ({to:yyyy-MM-dd}) cannot be earlier than --from ({from:yyyy-MM-dd}).";
            return false;
        }

        if (string.IsNullOrWhiteSpace(outDir))
        {
            error = "Missing required option --out <dir>.";
            return false;
        }

        TimeZoneInfo? timeZone = null;
        if (!string.IsNullOrWhiteSpace(tzRaw))
        {
            try
            {
                timeZone = ReplayExportLoader.ResolveTimeZone(tzRaw);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                error = $"Unknown time zone '{tzRaw}'.";
                return false;
            }
        }

        options = new ReplayOptions
        {
            EventsPath = eventsPath,
            From = from,
            To = to,
            OutputDirectory = outDir,
            CompareDirectory = compareDir,
            CallClaude = callClaude,
            TimeZone = timeZone,
            Password = password
        };

        return true;
    }

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        CancellationToken ct = default)
    {
        var output = stdout ?? Console.Out;
        var err = stderr ?? Console.Error;

        if (!TryParseArgs(args, out var options, out var error, out var showHelp))
        {
            await err.WriteLineAsync(error);
            await err.WriteLineAsync(Usage);
            return 1;
        }

        if (showHelp || options is null)
        {
            await output.WriteLineAsync(Usage);
            return 0;
        }

        try
        {
            var engine = new ReplayEngine();
            var result = await engine.RunAsync(options, ct);

            ReplayComparison? comparison = null;
            if (!string.IsNullOrWhiteSpace(options.CompareDirectory))
            {
                var baseline = await ReplayStorage.ReadDirectoryAsync(options.CompareDirectory, ct);
                comparison = ReplayComparer.Compare(baseline, result);
            }

            await ReplayStorage.WriteAsync(
                options.OutputDirectory!,
                result,
                comparison,
                options.CompareDirectory,
                ct);

            var totalNudges = result.Days.Sum(d => d.Nudges.Count);
            await output.WriteLineAsync(
                $"Replayed {result.Days.Count} day(s) ({result.From:yyyy-MM-dd} to {result.To:yyyy-MM-dd}, tz {result.TimeZone}): " +
                $"{totalNudges} nudge(s). Output written to {options.OutputDirectory}.");

            if (comparison is not null)
            {
                await output.WriteLineAsync();
                await output.WriteLineAsync($"Comparison vs {options.CompareDirectory}:");
                await output.WriteLineAsync(ReplayComparer.FormatReport(comparison).TrimEnd('\n'));
            }

            return 0;
        }
        catch (Exception ex)
        {
            await err.WriteLineAsync($"Replay failed: {ex.Message}");
            return 1;
        }
    }

    private static bool TryReadValue(string[] args, ref int index, string option, out string? value, out string? error)
    {
        if (index + 1 >= args.Length)
        {
            value = null;
            error = $"Option '{option}' requires a value.";
            return false;
        }

        index++;
        value = args[index];
        error = null;
        return true;
    }
}
