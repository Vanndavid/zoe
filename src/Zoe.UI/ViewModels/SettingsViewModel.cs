using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Windows.Services;

namespace Zoe.UI.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private static readonly string[] AcceptedTimeFormats = ["HH:mm", "H:mm"];

    private readonly ISettingsRepository _settingsRepository;
    private readonly IAutoStartSync _autoStartSync;
    private readonly IPrivacyRuleRepository _privacyRuleRepository;
    private readonly IOutboundLogRepository _outboundLogRepository;
    private readonly TimeProvider _timeProvider;

    public SettingsViewModel(
        ISettingsRepository settingsRepository,
        IAutoStartSync autoStartSync,
        IPrivacyRuleRepository privacyRuleRepository,
        IOutboundLogRepository outboundLogRepository,
        TimeProvider? timeProvider = null)
    {
        _settingsRepository = settingsRepository;
        _autoStartSync = autoStartSync;
        _privacyRuleRepository = privacyRuleRepository;
        _outboundLogRepository = outboundLogRepository;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public IReadOnlyList<PrivacyRuleKind> PrivacyRuleKinds { get; } =
    [
        PrivacyRuleKind.App,
        PrivacyRuleKind.TitleContains
    ];

    public ObservableCollection<PrivacyRule> PrivacyRules { get; } = [];

    public ObservableCollection<OutboundLogItemViewModel> OutboundLogEntries { get; } = [];

    [ObservableProperty]
    private PrivacyRuleKind _newRuleKind = PrivacyRuleKind.App;

    [ObservableProperty]
    private string _newRulePattern = string.Empty;

    [ObservableProperty]
    private PrivacyRule? _selectedPrivacyRule;

    [ObservableProperty]
    private OutboundLogItemViewModel? _selectedOutboundLogEntry;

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

    public async Task<UserSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        var settings = await _settingsRepository.GetAsync(cancellationToken) ?? new UserSettings();
        await LoadPrivacyRulesAsync();
        await RefreshOutboundLogAsync();
        return settings;
    }

    public async Task<UserSettings> SaveAsync(SettingsEdits edits, CancellationToken cancellationToken = default)
    {
        var current = await _settingsRepository.GetAsync(cancellationToken) ?? new UserSettings();
        var updated = UserSettingsEditor.Apply(current, edits, _timeProvider);
        await _settingsRepository.SaveAsync(updated, cancellationToken);
        _autoStartSync.Sync(updated);
        return updated;
    }

    [RelayCommand]
    private async Task AddPrivacyRuleAsync()
    {
        var pattern = NewRulePattern.Trim();
        if (pattern.Length == 0)
        {
            return;
        }

        await _privacyRuleRepository.AddAsync(new PrivacyRule
        {
            Kind = NewRuleKind,
            Pattern = pattern,
            CreatedAt = _timeProvider.GetUtcNow()
        });

        NewRulePattern = string.Empty;
        await LoadPrivacyRulesAsync();
    }

    [RelayCommand]
    private async Task RemovePrivacyRuleAsync(PrivacyRule? rule)
    {
        var target = rule ?? SelectedPrivacyRule;
        if (target is null)
        {
            return;
        }

        await _privacyRuleRepository.DeleteAsync(target.Id);
        if (SelectedPrivacyRule?.Id == target.Id)
        {
            SelectedPrivacyRule = null;
        }

        await LoadPrivacyRulesAsync();
    }

    [RelayCommand]
    private async Task RefreshOutboundLogAsync()
    {
        var entries = await _outboundLogRepository.GetRecentAsync();
        var selectedId = SelectedOutboundLogEntry?.Id;

        OutboundLogEntries.Clear();
        foreach (var entry in entries)
        {
            OutboundLogEntries.Add(OutboundLogItemViewModel.FromEntity(entry, _timeProvider.LocalTimeZone));
        }

        SelectedOutboundLogEntry = selectedId.HasValue
            ? OutboundLogEntries.FirstOrDefault(item => item.Id == selectedId.Value)
            : OutboundLogEntries.FirstOrDefault();
    }

    [RelayCommand]
    private async Task ClearOutboundLogAsync()
    {
        await _outboundLogRepository.ClearAsync();
        OutboundLogEntries.Clear();
        SelectedOutboundLogEntry = null;
    }

    private async Task LoadPrivacyRulesAsync()
    {
        var rules = await _privacyRuleRepository.GetAllAsync();
        PrivacyRules.Clear();
        foreach (var rule in rules)
        {
            PrivacyRules.Add(rule);
        }
    }
}

public sealed record OutboundLogItemViewModel(
    Guid Id,
    string Time,
    string Job,
    string FallbackLabel,
    string PromptPreview,
    string ResponsePreview,
    string StablePrefix,
    string Prompt,
    string ResponseText)
{
    public static OutboundLogItemViewModel FromEntity(OutboundLogEntry entry, TimeZoneInfo localTimeZone)
    {
        var localTime = TimeZoneInfo.ConvertTime(entry.At, localTimeZone);
        var response = entry.ResponseText ?? string.Empty;

        return new OutboundLogItemViewModel(
            Id: entry.Id,
            Time: localTime.ToString("yyyy-MM-dd HH:mm:ss"),
            Job: entry.Job,
            FallbackLabel: entry.IsFallback ? "Offline" : entry.Model ?? "Live",
            PromptPreview: CollapsePreview(entry.Prompt),
            ResponsePreview: CollapsePreview(response),
            StablePrefix: entry.StablePrefix,
            Prompt: entry.Prompt,
            ResponseText: response);
    }

    private static string CollapsePreview(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var singleLine = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return singleLine.Length <= 80 ? singleLine : $"{singleLine[..77]}...";
    }
}
