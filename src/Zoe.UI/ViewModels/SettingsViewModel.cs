using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Windows.Services;

namespace Zoe.UI.ViewModels;

public sealed class SettingsViewModel
{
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

    public async Task SaveAsync(bool monitoringEnabled, bool autoStart, string lifeProfile)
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
            UpdatedAt = _timeProvider.GetUtcNow()
        };

        await _settingsRepository.SaveAsync(updated);
        _autoStartSync.Sync(updated);
    }
}
