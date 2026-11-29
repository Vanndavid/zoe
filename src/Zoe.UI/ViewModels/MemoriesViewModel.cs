using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Application.Time;
using Zoe.Domain.Entities;

namespace Zoe.UI.ViewModels;

public sealed partial class MemoriesViewModel : ObservableObject
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _clock;

    public MemoriesViewModel(
        IServiceScopeFactory scopeFactory,
        TimeProvider clock)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public ObservableCollection<MemoryItemViewModel> Items { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveEditCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteMemoryCommand))]
    private MemoryItemViewModel? _selectedMemory;

    [ObservableProperty]
    private string _editStatement = string.Empty;

    [ObservableProperty]
    private string _editCategory = string.Empty;

    [ObservableProperty]
    private string _statusText = string.Empty;

    partial void OnSelectedMemoryChanged(MemoryItemViewModel? value)
    {
        if (value is null)
        {
            EditStatement = string.Empty;
            EditCategory = string.Empty;
            return;
        }

        EditStatement = value.Statement;
        EditCategory = value.Category;
    }

    public async Task LoadAsync(Guid? selectId = null)
    {
        var targetId = selectId ?? SelectedMemory?.Id;

        await using var scope = _scopeFactory.CreateAsyncScope();
        var memoryService = scope.ServiceProvider.GetRequiredService<IMemoryService>();
        var memories = await memoryService.GetAllMemoriesAsync();

        var now = _clock.GetUtcNow();
        var zone = _clock.LocalTimeZone;

        Items.Clear();
        foreach (var memory in memories)
        {
            Items.Add(MemoryItemViewModel.From(memory, now, zone));
        }

        SelectedMemory = targetId.HasValue
            ? Items.FirstOrDefault(item => item.Id == targetId.Value)
            : null;
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        await LoadAsync();
        StatusText = Items.Count == 1
            ? "1 memory loaded."
            : $"{Items.Count} memories loaded.";
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task SaveEditAsync()
    {
        if (SelectedMemory is null)
        {
            return;
        }

        var id = SelectedMemory.Id;
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var memoryService = scope.ServiceProvider.GetRequiredService<IMemoryService>();
            await memoryService.EditMemoryAsync(id, EditStatement, EditCategory);

            await LoadAsync(id);
            StatusText = "Memory saved (marked as user-edited).";
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException)
        {
            StatusText = ex.Message;
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task DeleteMemoryAsync()
    {
        if (SelectedMemory is null)
        {
            return;
        }

        var id = SelectedMemory.Id;
        await using var scope = _scopeFactory.CreateAsyncScope();
        var memoryService = scope.ServiceProvider.GetRequiredService<IMemoryService>();
        await memoryService.DeleteMemoryAsync(id);

        SelectedMemory = null;
        await LoadAsync();
        StatusText = "Memory deleted and tombstoned.";
    }

    private bool HasSelection() => SelectedMemory is not null;
}

public sealed record MemoryItemViewModel(
    Memory Memory,
    Guid Id,
    string Statement,
    string Category,
    string ConfidenceText,
    string EffectiveRelevanceText,
    string SourceLabel,
    string LastConfirmedText,
    int ReferenceCount,
    IReadOnlyList<string> Evidence,
    string EvidenceSummary)
{
    public static MemoryItemViewModel From(Memory memory, DateTimeOffset now, TimeZoneInfo zone)
    {
        var effective = MemoryRelevance.EffectiveRelevance(memory, now);
        var confirmedDate = LocalDay.Of(memory.LastConfirmedAt, zone)
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        return new MemoryItemViewModel(
            Memory: memory,
            Id: memory.Id,
            Statement: memory.Statement,
            Category: memory.Category,
            ConfidenceText: memory.Confidence.ToString("P0", CultureInfo.InvariantCulture),
            EffectiveRelevanceText: effective.ToString("P0", CultureInfo.InvariantCulture),
            SourceLabel: memory.IsUserEdited ? "Edited" : "Distilled",
            LastConfirmedText: confirmedDate,
            ReferenceCount: memory.ReferenceCount,
            Evidence: memory.Evidence,
            EvidenceSummary: memory.Evidence.Count == 0 ? "-" : string.Join(", ", memory.Evidence));
    }
}
