using Zoe.Domain.Entities;

namespace Zoe.UI.Services;

public sealed record CommitmentLinkResult(Guid? GoalId, bool ClearGoal, int? TargetMinutes);

public interface ICommitmentLinkDialogService
{
    CommitmentLinkResult? ShowLinkDialog(Commitment commitment, IReadOnlyList<Goal> goals);

    void ShowError(string message);
}
