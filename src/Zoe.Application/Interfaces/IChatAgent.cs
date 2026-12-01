using Zoe.Domain.Enums;

namespace Zoe.Application.Interfaces;

public enum ChatProposalKind
{
    GoalUpdate,
    Commitment,
    Renegotiation
}

public sealed record ChatProposal(
    Guid Id,
    ChatProposalKind Kind,
    string Summary,
    Guid? GoalId = null,
    string? Why = null,
    double? WeeklyHoursTarget = null,
    GoalHorizon? Horizon = null,
    bool? Archive = null,
    string? CommitmentText = null,
    DateOnly? CommitmentDate = null,
    string? GoalName = null,
    Guid? CommitmentId = null,
    DateOnly? NewDate = null,
    string? Reason = null);

public sealed record ChatTurnResult(
    Guid ConversationId,
    string AssistantText,
    IReadOnlyList<ChatProposal> Proposals,
    bool BudgetReached = false,
    bool IsOffline = false);

public interface IChatAgent
{
    Task<ChatTurnResult> SendAsync(
        Guid conversationId,
        string userMessage,
        Action<string>? onTextDelta = null,
        CancellationToken ct = default);
}
