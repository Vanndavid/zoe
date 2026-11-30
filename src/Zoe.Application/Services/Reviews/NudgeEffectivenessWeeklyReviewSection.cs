using System.Globalization;
using Zoe.Application.Interfaces;

namespace Zoe.Application.Services.Reviews;

/// <summary>
/// Weekly review section reporting nudge count, return-to-goal rate against the recorded baseline,
/// and "This is work" reclassification presses.
/// </summary>
public sealed class NudgeEffectivenessWeeklyReviewSection : IWeeklyReviewSection
{
    public const string SectionName = "Nudges";

    private readonly NudgeEffectivenessService _effectivenessService;
    private readonly ISettingsRepository _settingsRepository;

    public NudgeEffectivenessWeeklyReviewSection(
        NudgeEffectivenessService effectivenessService,
        ISettingsRepository settingsRepository)
    {
        _effectivenessService = effectivenessService ?? throw new ArgumentNullException(nameof(effectivenessService));
        _settingsRepository = settingsRepository ?? throw new ArgumentNullException(nameof(settingsRepository));
    }

    public string Name => SectionName;

    public async Task<string?> BuildAsync(DateOnly weekStart, CancellationToken ct = default)
    {
        var week = await _effectivenessService.GetWeekAsync(weekStart, ct);
        if (week.Nudges == 0 && week.ThisIsWorkCorrections == 0 && week.ButtonPresses.Count == 0)
        {
            return null;
        }

        var settings = await _effectivenessService.EnsureBaselineAsync(week, ct);
        return Format(week, settings.NudgeBaselineRate);
    }

    public static string Format(NudgeWeek week, double? baselineRate)
    {
        var ratePercent = Math.Round(week.Rate * 100.0, MidpointRounding.AwayFromZero)
            .ToString("0", CultureInfo.InvariantCulture);

        var baselineText = baselineRate.HasValue
            ? $" (baseline {Math.Round(baselineRate.Value * 100.0, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture)}%)"
            : string.Empty;

        return $"{week.Nudges} nudges · back on track {ratePercent}%{baselineText} · 'This is work' pressed {week.ThisIsWorkCorrections} times";
    }
}
