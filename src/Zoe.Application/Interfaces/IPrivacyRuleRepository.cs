using Zoe.Domain.Entities;

namespace Zoe.Application.Interfaces;

public interface IPrivacyRuleRepository
{
    IReadOnlyList<PrivacyRule> GetAll();

    Task<IReadOnlyList<PrivacyRule>> GetAllAsync(CancellationToken cancellationToken = default);

    Task AddAsync(PrivacyRule rule, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}
