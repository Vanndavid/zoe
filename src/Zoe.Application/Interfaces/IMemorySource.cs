namespace Zoe.Application.Interfaces;

public interface IMemorySource
{
    string Name { get; }

    Task<string?> DescribeWeekAsync(DateOnly weekStart, CancellationToken ct = default); // null = nothing this week
}
