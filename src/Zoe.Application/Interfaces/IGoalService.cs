using Zoe.Domain.Entities;

namespace Zoe.Application.Interfaces;

public interface IGoalService
{
    Task<Goal> CreateAsync(Goal goal, CancellationToken ct = default);

    Task<Goal> UpdateAsync(Goal goal, CancellationToken ct = default);

    Task ArchiveAsync(Guid id, CancellationToken ct = default);

    Task CompleteAsync(Guid id, CancellationToken ct = default);

    Task DeleteAsync(Guid id, CancellationToken ct = default);
}
