using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.Input;
using Zoe.AI.Interfaces;
using Zoe.AI.Services;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Infrastructure.Services;
using Zoe.Windows.Services;

namespace Zoe.UI.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private static readonly string[] AcceptedTimeFormats = ["HH:mm", "H:mm"];

    private readonly ISettingsRepository _settingsRepository;
    private readonly IAutoStartSync _autoStartSync;
    private readonly IPrivacyRuleRepository _privacyRuleRepository;
    private readonly IOutboundLogRepository _outboundLogRepository;
    private readonly ISecretStore _secretStore;
    private readonly ILlmClient _llmClient;
    private readonly ClaudeLlmClient _claudeClient;
    private readonly IUsageLedger _usageLedger;
    private readonly ICalendarFeedTester? _calendarFeedTester;
    private readonly TimeProvider _timeProvider;

    public SettingsViewModel(
        ISettingsRepository settingsRepository,
        IAutoStartSync autoStartSync,
        IPrivacyRuleRepository privacyRuleRepository,
        IOutboundLogRepository outboundLogRepository,
        ISecretStore secretStore,
        ILlmClient llmClient,
        ClaudeLlmClient claudeClient,
        IUsageLedger usageLedger,
        ICalendarFeedTester? calendarFeedTester = null,
        TimeProvider? timeProvider = null)
    {
        _settingsRepository = settingsRepository;
        _autoStartSync = autoStartSync;
        _privacyRuleRepository = privacyRuleRepository;
        _outboundLogRepository = outboundLogRepository;
        _secretStore = secretStore;
        _llmClient = llmClient;
        _claudeClient = claudeClient;
        _usageLedger = usageLedger;
        _calendarFeedTester = calendarFeedTester;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public event Action? CalendarChanged;

    public IReadOnlyList<PrivacyRuleKind> PrivacyRuleKinds { get; } =
    [
        PrivacyRuleKind.App,
        PrivacyRuleKind.TitleContains
    ];

    public ObservableCollection<PrivacyRule> PrivacyRules { get; } = [];

    public ObservableCollection<OutboundLogItemViewModel> OutboundLogEntries { get; } = [];

    public ObservableCollection<UsageBreakdownItemViewModel> MonthlyUsageBreakdown { get; } = [];

    [ObservableProperty]
    private PrivacyRuleKind _newRuleKind = PrivacyRuleKind.App;

    [ObservableProperty]
    private string _newRulePattern = string.Empty;

    [ObservableProperty]
    private PrivacyRule? _selectedPrivacyRule;

    [ObservableProperty]
    private OutboundLogItemViewModel? _selectedOutboundLogEntry;

    [ObservableProperty]
    private string _apiKeyStatus = string.Empty;

    [ObservableProperty]
    private string _connectionTestResult = string.Empty;

    [ObservableProperty]
    private string _monthlySpendSummary = "$0.00 / $15.00 this month";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestConnectionCommand))]
    private bool _isTestingConnection;

    [ObservableProperty]
    private string _calendarUrlStatus = string.Empty;

    [ObservableProperty]
    private string _calendarTestResult = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestCalendarCommand))]
    private bool _isTestingCalendar;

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
        await RefreshUsageAsync(settings.MonthlyBudgetUsd, cancellationToken);
        RefreshApiKeyStatus();
        RefreshCalendarUrlStatus();
        return settings;
    }

    public async Task<UserSettings> SaveAsync(SettingsEdits edits, CancellationToken cancellationToken = default)
    {
        var current = await _settingsRepository.GetAsync(cancellationToken) ?? new UserSettings();
        var updated = UserSettingsEditor.Apply(current, edits, _timeProvider);
        await _settingsRepository.SaveAsync(updated, cancellationToken);
        _autoStartSync.Sync(updated);
        await RefreshUsageAsync(updated.MonthlyBudgetUsd, cancellationToken);
        return updated;
    }

    public async Task RefreshUsageAsync(decimal? monthlyBudgetUsd = null, CancellationToken cancellationToken = default)
    {
        var budget = monthlyBudgetUsd ?? (await _settingsRepository.GetAsync(cancellationToken))?.MonthlyBudgetUsd ?? 15m;
        var spent = await _usageLedger.GetMonthToDateAsync(cancellationToken);
        var breakdown = await _usageLedger.GetMonthBreakdownAsync(cancellationToken);

        var reachedSuffix = spent >= budget ? " (budget reached)" : string.Empty;
        MonthlySpendSummary = string.Format(
            CultureInfo.InvariantCulture,
            "${0:F2} / ${1:F2} this month{2}",
            spent,
            budget,
            reachedSuffix);

        MonthlyUsageBreakdown.Clear();
        foreach (var (job, calls, cost) in breakdown)
        {
            MonthlyUsageBreakdown.Add(UsageBreakdownItemViewModel.Create(job, calls, cost));
        }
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

        await RefreshUsageAsync();
    }

    [RelayCommand]
    private async Task ClearOutboundLogAsync()
    {
        await _outboundLogRepository.ClearAsync();
        OutboundLogEntries.Clear();
        SelectedOutboundLogEntry = null;
        await RefreshUsageAsync();
    }

    // The key comes from a PasswordBox passed as the command parameter, since its Password can't be bound.
    [RelayCommand]
    private void SaveApiKey(object? parameter)
    {
        if (parameter is not PasswordBox box || string.IsNullOrWhiteSpace(box.Password))
        {
            ApiKeyStatus = "Paste a key first.";
            return;
        }

        try
        {
            _secretStore.Set(SecretNames.AnthropicApiKey, box.Password.Trim());
            ConnectionTestResult = string.Empty;
            RefreshApiKeyStatus("Key saved.");
        }
        catch (Exception ex)
        {
            ApiKeyStatus = $"Couldn't save the key: {ex.Message}";
        }
        finally
        {
            box.Clear();
        }
    }

    [RelayCommand]
    private void RemoveApiKey()
    {
        try
        {
            _secretStore.Delete(SecretNames.AnthropicApiKey);
            ConnectionTestResult = string.Empty;
            RefreshApiKeyStatus("Key removed.");
        }
        catch (Exception ex)
        {
            ApiKeyStatus = $"Couldn't remove the key: {ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(CanTestConnection))]
    private async Task TestConnectionAsync()
    {
        IsTestingConnection = true;
        ConnectionTestResult = "Testing…";
        try
        {
            var response = await _llmClient.CompleteAsync(new LlmRequest(
                LlmJob.ConnectionTest,
                LlmEffort.Low,
                "You are checking that Zoe, a desktop app, can reach Claude.",
                "Reply with the single word OK."));

            if (response.IsFallback || response.Usage is null)
            {
                var settings = await _settingsRepository.GetAsync() ?? new UserSettings();
                var spent = await _usageLedger.GetMonthToDateAsync();
                ConnectionTestResult = spent >= settings.MonthlyBudgetUsd
                    ? "Monthly budget reached — Zoe is using offline text."
                    : $"Not connected: {_claudeClient.LastError ?? "Zoe used its offline text."}";
            }
            else
            {
                ConnectionTestResult =
                    $"OK — {response.Usage.Model} answered ({response.Usage.InputTokens} tokens in, {response.Usage.OutputTokens} out).";
            }
        }
        catch (Exception ex)
        {
            ConnectionTestResult = $"Not connected: {ex.Message}";
        }
        finally
        {
            IsTestingConnection = false;
            await RefreshOutboundLogAsync();
        }
    }

    private bool CanTestConnection() => !IsTestingConnection;

    // The feed URL contains a secret token, so it uses a PasswordBox just like the API key.
    [RelayCommand]
    private void SaveCalendarUrl(object? parameter)
    {
        if (parameter is not PasswordBox box || string.IsNullOrWhiteSpace(box.Password))
        {
            CalendarUrlStatus = "Paste a calendar .ics URL first.";
            return;
        }

        if (!IcsCalendarService.TryNormalizeFeedUrl(box.Password, out var normalizedUrl, out var error))
        {
            CalendarUrlStatus = error ?? "Invalid calendar URL.";
            return;
        }

        try
        {
            _secretStore.Set(SecretNames.CalendarIcsUrl, normalizedUrl);
            CalendarTestResult = string.Empty;
            RefreshCalendarUrlStatus("Calendar URL saved.");
            CalendarChanged?.Invoke();
        }
        catch (Exception ex)
        {
            CalendarUrlStatus = $"Couldn't save the calendar URL: {ex.Message}";
        }
        finally
        {
            box.Clear();
        }
    }

    [RelayCommand]
    private void RemoveCalendarUrl()
    {
        try
        {
            _secretStore.Delete(SecretNames.CalendarIcsUrl);
            CalendarTestResult = string.Empty;
            RefreshCalendarUrlStatus("Calendar URL removed.");
            CalendarChanged?.Invoke();
        }
        catch (Exception ex)
        {
            CalendarUrlStatus = $"Couldn't remove the calendar URL: {ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(CanTestCalendar))]
    private async Task TestCalendarAsync(object? parameter)
    {
        if (_calendarFeedTester is null)
        {
            CalendarTestResult = "Calendar service is not available.";
            return;
        }

        var candidateUrl = parameter is PasswordBox box && !string.IsNullOrWhiteSpace(box.Password)
            ? box.Password.Trim()
            : null;

        IsTestingCalendar = true;
        CalendarTestResult = "Testing…";
        try
        {
            var result = await _calendarFeedTester.TestFeedAsync(candidateUrl);
            if (result.Succeeded)
            {
                var label = result.EventsThisWeek == 1 ? "event" : "events";
                CalendarTestResult = $"OK — {result.EventsThisWeek} {label} this week.";
            }
            else
            {
                CalendarTestResult = $"Couldn't read calendar: {result.ErrorMessage ?? "Unknown error."}";
            }
        }
        catch (Exception)
        {
            CalendarTestResult = "Couldn't read calendar feed.";
        }
        finally
        {
            IsTestingCalendar = false;
        }
    }

    private bool CanTestCalendar() => !IsTestingCalendar;

    private void RefreshCalendarUrlStatus(string? prefix = null)
    {
        string status;
        try
        {
            status = string.IsNullOrWhiteSpace(_secretStore.Get(SecretNames.CalendarIcsUrl))
                ? "No calendar URL saved. Today view and capacity check won't include meetings."
                : "A calendar feed URL is saved in Credential Manager.";
        }
        catch (Exception ex)
        {
            status = $"Couldn't read the saved calendar URL: {ex.Message}";
        }

        CalendarUrlStatus = prefix is null ? status : $"{prefix} {status}";
    }

    private void RefreshApiKeyStatus(string? prefix = null)
    {
        string status;
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ClaudeLlmClient.ApiKeyEnvironmentVariable)))
        {
            status = $"Using the {ClaudeLlmClient.ApiKeyEnvironmentVariable} environment variable, which overrides a saved key.";
        }
        else
        {
            try
            {
                status = _secretStore.Get(SecretNames.AnthropicApiKey) is null
                    ? "No key saved. Zoe uses offline text."
                    : $"A key is saved in Credential Manager. Model: {_claudeClient.Model}.";
            }
            catch (Exception ex)
            {
                status = $"Couldn't read the saved key: {ex.Message}";
            }
        }

        ApiKeyStatus = prefix is null ? status : $"{prefix} {status}";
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

public sealed record UsageBreakdownItemViewModel(
    string Job,
    int Calls,
    string Cost)
{
    public static UsageBreakdownItemViewModel Create(LlmJob job, int calls, decimal cost)
    {
        var formattedCost = cost > 0m && cost < 0.01m
            ? string.Format(CultureInfo.InvariantCulture, "${0:F4}", cost)
            : string.Format(CultureInfo.InvariantCulture, "${0:F2}", cost);

        return new UsageBreakdownItemViewModel(job.ToString(), calls, formattedCost);
    }
}
