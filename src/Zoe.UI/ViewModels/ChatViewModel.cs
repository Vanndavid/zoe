using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Domain.Entities;

namespace Zoe.UI.ViewModels;

public partial class ChatMessageItemViewModel : ObservableObject
{
    public ChatMessageItemViewModel(string role, string text, string timestamp)
    {
        Role = role;
        SpeakerLabel = string.Equals(role, ChatMessage.UserRole, StringComparison.OrdinalIgnoreCase)
            ? "You"
            : "Zoe";
        IsUser = string.Equals(role, ChatMessage.UserRole, StringComparison.OrdinalIgnoreCase);
        _text = text;
        Timestamp = timestamp;
    }

    public string Role { get; }

    public string SpeakerLabel { get; }

    public bool IsUser { get; }

    public string Timestamp { get; }

    [ObservableProperty]
    private string _text;
}

public partial class ChatProposalCardViewModel : ObservableObject
{
    public ChatProposalCardViewModel(ChatProposal proposal)
    {
        Proposal = proposal ?? throw new ArgumentNullException(nameof(proposal));
    }

    public ChatProposal Proposal { get; }

    public string Summary => Proposal.Summary;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPending))]
    private bool _isHandled;

    public bool IsPending => !IsHandled;

    [ObservableProperty]
    private string _outcomeText = string.Empty;
}

public partial class ChatViewModel : ObservableObject
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IChatRepository _chatRepository;
    private readonly TimeProvider _clock;
    private readonly ILogger<ChatViewModel> _logger;
    private readonly List<string> _pendingOutcomeNotes = [];

    private Guid _conversationId = Guid.NewGuid();

    public ChatViewModel(
        IServiceScopeFactory scopeFactory,
        IChatRepository chatRepository,
        TimeProvider clock,
        ILogger<ChatViewModel> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _chatRepository = chatRepository ?? throw new ArgumentNullException(nameof(chatRepository));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public event Action? DataChanged;

    public ObservableCollection<ChatMessageItemViewModel> Messages { get; } = [];

    public ObservableCollection<ChatProposalCardViewModel> PendingProposals { get; } = [];

    public bool HasPendingProposals => PendingProposals.Count > 0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    private string _inputText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    [NotifyCanExecuteChangedFor(nameof(NewConversationCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyProposalCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeclineProposalCommand))]
    private bool _isBusy;

    public bool IsNotBusy => !IsBusy;

    [ObservableProperty]
    private string _statusText = "Ask Zoe anything about your goals, time, commitments, or journal.";

    public async Task LoadAsync(CancellationToken ct = default)
    {
        try
        {
            var latest = await _chatRepository.GetLatestConversationAsync(ct);
            if (latest is null)
            {
                _conversationId = Guid.NewGuid();
                Messages.Clear();
                PendingProposals.Clear();
                OnPropertyChanged(nameof(HasPendingProposals));
                return;
            }

            _conversationId = latest.Id;
            var messages = await _chatRepository.GetMessagesAsync(latest.Id, ct);
            var zone = _clock.LocalTimeZone;

            Messages.Clear();
            foreach (var message in messages)
            {
                var localTime = TimeZoneInfo.ConvertTime(message.CreatedAt, zone);
                Messages.Add(new ChatMessageItemViewModel(
                    message.Role,
                    message.Text,
                    localTime.ToString("MMM d, HH:mm", CultureInfo.CurrentCulture)));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load chat conversation");
            StatusText = "Couldn't load chat history.";
        }
    }

    private bool CanSend() => IsNotBusy && !string.IsNullOrWhiteSpace(InputText);

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync()
    {
        var rawInput = InputText.Trim();
        if (rawInput.Length == 0)
        {
            return;
        }

        var messageToSend = _pendingOutcomeNotes.Count > 0
            ? $"{string.Join("\n", _pendingOutcomeNotes)}\n\n{rawInput}"
            : rawInput;
        _pendingOutcomeNotes.Clear();

        InputText = string.Empty;
        IsBusy = true;
        StatusText = "Zoe is thinking...";

        var zone = _clock.LocalTimeZone;
        var nowLabel = TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), zone)
            .ToString("MMM d, HH:mm", CultureInfo.CurrentCulture);

        Messages.Add(new ChatMessageItemViewModel(ChatMessage.UserRole, rawInput, nowLabel));
        var assistantItem = new ChatMessageItemViewModel(ChatMessage.AssistantRole, string.Empty, nowLabel);
        Messages.Add(assistantItem);

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var agent = scope.ServiceProvider.GetRequiredService<IChatAgent>();

            var result = await agent.SendAsync(
                _conversationId,
                messageToSend,
                onTextDelta: delta => AppendDeltaOnUiThread(assistantItem, delta));

            _conversationId = result.ConversationId;
            assistantItem.Text = result.AssistantText;

            foreach (var proposal in result.Proposals)
            {
                PendingProposals.Add(new ChatProposalCardViewModel(proposal));
            }
            OnPropertyChanged(nameof(HasPendingProposals));

            StatusText = result.BudgetReached
                ? "Monthly budget reached."
                : result.IsOffline
                    ? "Offline mode."
                    : "Ready";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send chat message");
            assistantItem.Text = "Something went wrong while talking to Zoe. Please try again.";
            StatusText = "Error sending message.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(IsNotBusy))]
    private void NewConversation()
    {
        _conversationId = Guid.NewGuid();
        _pendingOutcomeNotes.Clear();
        Messages.Clear();
        PendingProposals.Clear();
        OnPropertyChanged(nameof(HasPendingProposals));
        StatusText = "Started a new conversation.";
    }

    [RelayCommand(CanExecute = nameof(IsNotBusy))]
    private async Task ApplyProposalAsync(ChatProposalCardViewModel? card)
    {
        if (card is null || card.IsHandled)
        {
            return;
        }

        IsBusy = true;
        StatusText = "Applying proposed change...";
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var applier = scope.ServiceProvider.GetRequiredService<ChatProposalApplier>();
            var note = await applier.ApplyAsync(card.Proposal);

            card.IsHandled = true;
            card.OutcomeText = "Applied.";
            _pendingOutcomeNotes.Add(note);
            StatusText = "Change applied.";
            DataChanged?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to apply chat proposal {ProposalId}", card.Proposal.Id);
            StatusText = $"Couldn't apply change: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(IsNotBusy))]
    private void DeclineProposal(ChatProposalCardViewModel? card)
    {
        if (card is null || card.IsHandled)
        {
            return;
        }

        card.IsHandled = true;
        card.OutcomeText = "Declined.";
        _pendingOutcomeNotes.Add(ChatProposalApplier.FormatDeclinedNote(card.Proposal));
        StatusText = "Proposal declined.";
    }

    private static void AppendDeltaOnUiThread(ChatMessageItemViewModel item, string delta)
    {
        if (string.IsNullOrEmpty(delta))
        {
            return;
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            item.Text += delta;
        }
        else
        {
            dispatcher.BeginInvoke(() => item.Text += delta);
        }
    }
}
