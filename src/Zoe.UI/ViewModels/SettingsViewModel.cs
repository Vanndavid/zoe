using System.Globalization;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Windows.Services;

namespace Zoe.UI.ViewModels;

public sealed class SettingsViewModel
{
    private static readonly string[] AcceptedTimeFormats = ["HH:mm", "H:mm"];

    private readonly ISettingsRepository _settingsRepository;
    private readonly IAutoStartSync _autoStartSync;
    private readonly TimeProvider _timeProvider;

    public SettingsViewModel(
        ISettingsRepository settingsRepository,
        IAutoStartSync autoStartSync,
        TimeProvider timeProvider)
    {
        _settingsRepository = settingsRepository;
        _autoStartSync = autoStartSync;
        _timeProvider = timeProvider;
    }

    public static bool TryParseTime(string? value, out TimeOnly time)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            time = default;
            return false;
        }

        return TimeOnly.TryParseExact(
            value.Trim(),
            AcceptedTimeFormats,
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out time);
    }

    public async Task SaveAsync(
        bool monitoringEnabled,
        bool autoStart,
        string lifeProfile,
        bool checkInsEnabled,
        TimeOnly morningCheckInTime,
        TimeOnly eveningCheckInTime,
        CheckInDays checkInDays)
    {
        var current = await _settingsRepository.GetAsync() ?? new UserSettings();
        var updated = new UserSettings
        {
            Id = current.Id,
            MonitoringEnabled = monitoringEnabled,
            AutoStartWithWindows = autoStart,
            LifeProfile = lifeProfile,
            WorkDayStart = current.WorkDayStart,
            WorkDayEnd = current.WorkDayEnd,
            InterventionCooldownMinutes = current.InterventionCooldownMinutes,
            CheckInsEnabled = checkInsEnabled,
            MorningCheckInTime = morningCheckInTime,
            EveningCheckInTime = eveningCheckInTime,
            CheckInDays = checkInDays,
            UpdatedAt = _timeProvider.GetUtcNow()
        };

        await _settingsRepository.SaveAsync(updated);
        _autoStartSync.Sync(updated);
    }
}
