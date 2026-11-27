namespace Zoe.Application.Interfaces;

public sealed record PromptButton(string Id, string Label);

public sealed record PromptRequest(
    string Kind,
    string ReferenceId,
    string Title,
    IReadOnlyList<string> BodyLines,
    IReadOnlyList<PromptButton> Buttons,
    string? TextBoxPlaceholder = null);

public sealed record PromptResponse(
    string Kind,
    string ReferenceId,
    string? ButtonId,
    string? Text,
    DateTimeOffset AnsweredAt);

public interface IPromptService
{
    Task ShowAsync(PromptRequest request, CancellationToken ct = default);
}

public interface IPromptResponseHandler
{
    string Kind { get; }

    Task HandleAsync(PromptResponse response, CancellationToken ct = default);
}

public interface IPromptDispatcher
{
    Task DispatchAsync(PromptResponse response, CancellationToken ct = default);
}
