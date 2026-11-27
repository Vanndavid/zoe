using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Toolkit.Uwp.Notifications;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;

namespace Zoe.UI.Services;

public sealed class ToastPromptService : IPromptService
{
    public const string KindArgument = "kind";
    public const string ReferenceArgument = "ref";
    public const string ButtonArgument = "button";
    public const string TextInputId = "text";
    public const int MaxButtons = 5;
    private const int MaxToastIdentifierLength = 64;

    private readonly IEventBus _eventBus;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ToastPromptService> _logger;

    public ToastPromptService(
        IEventBus eventBus,
        TimeProvider timeProvider,
        ILogger<ToastPromptService> logger)
    {
        _eventBus = eventBus;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task ShowAsync(PromptRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Buttons.Count > MaxButtons)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                request.Buttons.Count,
                $"Windows toasts support at most {MaxButtons} buttons.");
        }

        var builder = new ToastContentBuilder()
            .AddArgument(KindArgument, request.Kind)
            .AddArgument(ReferenceArgument, request.ReferenceId)
            .AddText(request.Title);

        foreach (var line in request.BodyLines)
        {
            builder.AddText(line);
        }

        if (request.TextBoxPlaceholder is not null)
        {
            builder.AddInputTextBox(TextInputId, placeHolderContent: request.TextBoxPlaceholder);
        }

        foreach (var button in request.Buttons)
        {
            builder.AddButton(new ToastButton()
                .SetContent(button.Label)
                .AddArgument(KindArgument, request.Kind)
                .AddArgument(ReferenceArgument, request.ReferenceId)
                .AddArgument(ButtonArgument, button.Id));
        }

        var tag = ComputeTag(request.Kind, request.ReferenceId);
        var group = ComputeGroup(request.Kind);

        builder.Show(toast =>
        {
            toast.Tag = tag;
            toast.Group = group;
        });

        _logger.LogDebug(
            "Shown toast prompt {Kind} ({ReferenceId}) with tag {Tag} and group {Group}",
            request.Kind,
            request.ReferenceId,
            tag,
            group);

        await _eventBus.PublishAsync(
            ActivityEvent.Create(
                EventType.PromptShown,
                "ToastPromptService",
                EventPayload.FromDictionary(new Dictionary<string, string>
                {
                    ["kind"] = request.Kind,
                    ["referenceId"] = request.ReferenceId
                }),
                timestamp: _timeProvider.GetUtcNow()),
            ct);
    }

    internal static string ComputeTag(string kind, string referenceId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{kind}\0{referenceId}"));
        return Convert.ToHexString(hash).ToLowerInvariant()[..32];
    }

    internal static string ComputeGroup(string kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
        {
            return "zoe";
        }

        return kind.Length <= MaxToastIdentifierLength
            ? kind
            : kind[..MaxToastIdentifierLength];
    }

    internal static bool TryParseActivation(
        string argument,
        IDictionary<string, object>? userInput,
        DateTimeOffset answeredAt,
        out PromptResponse? response)
    {
        response = null;

        if (string.IsNullOrWhiteSpace(argument))
        {
            return false;
        }

        var parsed = ToastArguments.Parse(argument);
        if (!parsed.TryGetValue(KindArgument, out var kind) || string.IsNullOrWhiteSpace(kind))
        {
            return false;
        }

        parsed.TryGetValue(ReferenceArgument, out var referenceId);
        var buttonId = parsed.TryGetValue(ButtonArgument, out var parsedButton) && !string.IsNullOrEmpty(parsedButton)
            ? parsedButton
            : null;

        string? text = null;
        if (userInput is not null &&
            userInput.TryGetValue(TextInputId, out var rawText) &&
            rawText is not null)
        {
            var textValue = rawText.ToString();
            if (!string.IsNullOrEmpty(textValue))
            {
                text = textValue;
            }
        }

        response = new PromptResponse(
            kind,
            referenceId ?? string.Empty,
            buttonId,
            text,
            answeredAt);
        return true;
    }
}
