using Microsoft.EntityFrameworkCore;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Infrastructure.Persistence;

namespace Zoe.Infrastructure.Persistence;

public sealed class EventStoreRepository : IEventStore
{
    private static readonly Func<ZoeDbContext, EventType, IAsyncEnumerable<ActivityEventRecord>> QueryByType =
        EF.CompileAsyncQuery<ZoeDbContext, EventType, ActivityEventRecord>((db, type) =>
            db.ActivityEvents
                .AsNoTracking()
                .Where(record => record.Type == type)
                .OrderBy(record => record.Timestamp));

    private static readonly Func<ZoeDbContext, DateTimeOffset, DateTimeOffset, IAsyncEnumerable<ActivityEventRecord>> QueryByTimeRange =
        EF.CompileAsyncQuery<ZoeDbContext, DateTimeOffset, DateTimeOffset, ActivityEventRecord>((db, from, to) =>
            db.ActivityEvents
                .AsNoTracking()
                .Where(record => record.Timestamp >= from && record.Timestamp <= to)
                .OrderBy(record => record.Timestamp));

    private readonly ZoeDbContext _dbContext;

    public EventStoreRepository(ZoeDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task AppendAsync(ActivityEvent activityEvent, CancellationToken cancellationToken = default)
    {
        _dbContext.ActivityEvents.Add(ActivityEventRecord.FromDomain(activityEvent));
        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ActivityEvent>> GetByTimeRangeAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        var result = new List<ActivityEvent>();
        await foreach (var record in QueryByTimeRange(_dbContext, from, to).WithCancellation(cancellationToken))
        {
            result.Add(record.ToDomain());
        }

        return result;
    }

    public async Task<IReadOnlyList<ActivityEvent>> GetByTypeAsync(
        EventType type,
        DateTimeOffset? from = null,
        DateTimeOffset? to = null,
        CancellationToken cancellationToken = default)
    {
        if (!from.HasValue && !to.HasValue)
        {
            var result = new List<ActivityEvent>();
            await foreach (var record in QueryByType(_dbContext, type).WithCancellation(cancellationToken))
            {
                result.Add(record.ToDomain());
            }

            return result;
        }

        var query = _dbContext.ActivityEvents
            .AsNoTracking()
            .Where(record => record.Type == type);

        if (from.HasValue)
        {
            query = query.Where(record => record.Timestamp >= from.Value);
        }

        if (to.HasValue)
        {
            query = query.Where(record => record.Timestamp <= to.Value);
        }

        var records = await query
            .OrderBy(record => record.Timestamp)
            .ToListAsync(cancellationToken);

        return records.Select(record => record.ToDomain()).ToList();
    }
}
