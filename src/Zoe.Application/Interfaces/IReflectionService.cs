using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Interfaces;

public interface IReflectionService
{
    Task<Reflection> SaveAsync(
        DateOnly localDate,
        ReflectionKind kind,
        string text,
        string? prompt = null,
        string? draft = null,
        Guid? commitmentId = null,
        CancellationToken ct = default);

    Task<Reflection> EditAsync(
        Guid id,
        string newText,
        CancellationToken ct = default);

    Task DeleteAsync(Guid id, CancellationToken ct = default);
}
