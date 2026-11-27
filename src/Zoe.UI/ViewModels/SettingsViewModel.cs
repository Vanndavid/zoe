using System.Globalization;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Domain.Entities;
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
        TimeProvider? timeProvider = null)
    {
        _settingsRepository = settingsRepository;
        _autoStartSync = autoStartSync;
        _timeProvider = timeProvider ?? TimeProvider.System;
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

    public async Task<UserSettings> LoadAsync(CancellationToken cancellationToken = default) =>
        await _settingsRepository.GetAsync(cancellationToken) ?? new UserSettings();

    public async Task<UserSettings> SaveAsync(SettingsEdits edits, CancellationToken cancellationToken = default)
    {
        var current = await _settingsRepository.GetAsync(cancellationToken) ?? new UserSettings();
        var updated = UserSettingsEditor.Apply(current, edits, _timeProvider);
        await _settingsRepository.SaveAsync(updated, cancellationToken);
        _autoStartSync.Sync(updated);
        return updated;
    }
}
