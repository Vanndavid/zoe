using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Interfaces;

public interface IClassificationCorrectionService
{
    Task CorrectAsync(
        ActivitySpan span,
        ActivityCategory category,
        Guid? goalId,
        CorrectionScope scope,
        string? titleFragment = null,
        string origin = "today-view",
        CancellationToken ct = default);
}
